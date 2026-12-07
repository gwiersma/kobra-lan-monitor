// Preview of sliced models before they're queued (#26), and a G-code layer viewer.
// Sliced jobs wait in the queue as "Held"; Add to queue releases them, Discard removes them.
// slicer.js calls window.slicePreview.render(job) for each finished slice job.
(() => {
  const field = id => document.getElementById(id);
  let queueJobs = new Map();
  let startDefaults = null;
  let loadedAt = 0;

  async function request(url, options) {
    const response = await fetch(url, { cache: 'no-store', ...options });
    if (response.status === 204) return null;
    const body = await response.json().catch(() => null);
    if (!response.ok) throw new Error(body?.error || `Request failed (${response.status}).`);
    return body;
  }

  // The queue, at most once a second (slicer.js polls more often when several jobs show).
  async function refreshQueue(force = false) {
    if (!force && Date.now() - loadedAt < 1000) return;
    loadedAt = Date.now();
    try {
      const { jobs, startDefaults: defaults } = await request('/api/queue');
      queueJobs = new Map(jobs.map(job => [job.id, job]));
      startDefaults = defaults;
    } catch { /* keep the last known state */ }
  }

  function duration(seconds) {
    if (!seconds) return null;
    const h = Math.floor(seconds / 3600), m = Math.round((seconds % 3600) / 60);
    return h ? `${h} h ${m} min` : `${m} min`;
  }

  // "PLA · 4.2 m · 12.5 g" per filament, falling back to the totals.
  function filaments(meta) {
    const count = Math.max(meta.filamentMmPerFilament?.length ?? 0, meta.filamentGramsPerFilament?.length ?? 0);
    const rows = [];
    for (let i = 0; i < count; i++) {
      const mm = meta.filamentMmPerFilament?.[i], grams = meta.filamentGramsPerFilament?.[i];
      if (!mm && !grams) continue;
      rows.push({
        colour: meta.filamentColours?.[i], type: meta.filamentTypes?.[i] || `Filament ${i + 1}`,
        text: [mm ? `${(mm / 1000).toFixed(2)} m` : null, grams ? `${grams.toFixed(1)} g` : null].filter(Boolean).join(' · '),
      });
    }
    if (!rows.length && (meta.filamentMm || meta.filamentGrams)) {
      rows.push({
        colour: meta.filamentColours?.[0], type: meta.filamentTypes?.[0] || 'Filament',
        text: [meta.filamentMm ? `${(meta.filamentMm / 1000).toFixed(2)} m` : null,
          meta.filamentGrams ? `${meta.filamentGrams.toFixed(1)} g` : null].filter(Boolean).join(' · '),
      });
    }
    return rows;
  }

  function card(id) {
    const job = queueJobs.get(id);
    const element = document.createElement('div');
    element.className = 'slice-preview';
    if (!job) {
      element.textContent = 'Discarded.';
      return element;
    }
    const image = document.createElement('img');
    image.alt = `Preview of ${job.fileName}`;
    image.loading = 'lazy';
    // The server renders thumbnails in the background (#59) and answers 202 until one is ready, so
    // retry for a while before giving up on the image.
    const source = `/api/queue/${encodeURIComponent(id)}/thumbnail`;
    let attempts = 0;
    image.hidden = true;
    image.addEventListener('load', () => { image.hidden = false; });
    image.addEventListener('error', () => {
      if (++attempts > 60 || !image.isConnected && attempts > 1) { image.remove(); return; }
      setTimeout(() => { image.src = `${source}?try=${attempts}`; }, 2000);
    });
    image.src = source;

    const details = document.createElement('div');
    details.className = 'slice-preview-details';
    const name = document.createElement('strong');
    name.textContent = job.fileName;
    const facts = document.createElement('dl');
    const meta = job.metadata || {};
    const add = (term, value) => {
      if (!value) return;
      const dt = document.createElement('dt'); dt.textContent = term;
      const dd = document.createElement('dd'); dd.textContent = value;
      facts.append(dt, dd);
    };
    add('Time', duration(meta.estimatedSeconds));
    add('Layers', meta.layerCount ? String(meta.layerCount) : null);
    add('Start', window.startOptions?.describe(job, startDefaults) || null);
    for (const row of filaments(meta)) {
      const dd = document.createElement('dd');
      if (row.colour) {
        const swatch = document.createElement('span');
        swatch.className = 'swatch';
        swatch.style.background = row.colour;
        dd.append(swatch);
      }
      dd.append(row.text);
      const dt = document.createElement('dt'); dt.textContent = row.type;
      facts.append(dt, dd);
    }

    const actions = document.createElement('div');
    actions.className = 'slice-preview-actions';
    const button = (text, className, onClick) => {
      const element = document.createElement('button');
      element.type = 'button';
      element.className = className;
      element.textContent = text;
      element.addEventListener('click', onClick);
      actions.append(element);
      return element;
    };
    if (job.status === 'Held') {
      button('Add to queue', 'primary', async event => {
        event.target.disabled = true;
        try { await request(`/api/queue/${encodeURIComponent(id)}/release`, { method: 'POST' }); }
        catch (error) { alert(error.message); }
        await refreshQueue(true);
        window.slicePreview.changed?.();
      });
      button('Discard', 'secondary', async event => {
        event.target.disabled = true;
        try { await request(`/api/queue/${encodeURIComponent(id)}`, { method: 'DELETE' }); }
        catch (error) { alert(error.message); }
        await refreshQueue(true);
        window.slicePreview.changed?.();
      });
    } else {
      const state = document.createElement('span');
      state.className = 'muted';
      state.textContent = job.status === 'Queued' ? 'In the print queue.' : `Queue status: ${job.status}.`;
      actions.append(state);
    }
    if (job.status === 'Held' && window.aceMapping && (meta.filamentColours?.length || meta.filamentTypes?.length))
      button('Slots', 'secondary', () => window.aceMapping.open(id));
    if (job.status === 'Held' && window.startOptions)
      button('Options', 'secondary', () => window.startOptions.open(id));
    button('Layers', 'secondary', () => viewer.open(id, job.fileName, meta.filamentColours?.[0]));

    details.append(name, facts, actions);
    element.append(image, details);
    return element;
  }

  // --- Layer viewer ---
  const viewer = (() => {
    const dialog = field('layerViewer');
    const canvas = field('layerCanvas');
    const slider = field('layerSlider');
    const label = field('layerLabel');
    const topView = field('layerTopView');
    let layers = [];
    let bounds = null;
    let colour = '#5b9bff';
    let frame = 0;
    let loading = null;

    // Extrusion moves per layer as flat [x0, y0, x1, y1, ...]; a layer starts at a layer marker or a new Z.
    function parse(text) {
      const result = [];
      let current = null, x = 0, y = 0, z = 0, e = 0, absolute = true, absoluteE = true, z0 = null;
      const markers = /^;\s*(LAYER_CHANGE|CHANGE_LAYER|LAYER:)/i;
      const hasMarkers = /^;\s*(LAYER_CHANGE|CHANGE_LAYER|LAYER:)/im.test(text);
      let printing = !hasMarkers;
      const box = { minX: Infinity, maxX: -Infinity, minY: Infinity, maxY: -Infinity, minZ: Infinity, maxZ: -Infinity };
      for (const raw of text.split('\n')) {
        const line = raw.trim();
        if (!line) continue;
        if (line[0] === ';') {
          if (markers.test(line)) { printing = true; current = null; }
          continue;
        }
        const code = line.split(';', 1)[0].trim().split(/\s+/);
        const command = code[0].toUpperCase();
        if (command === 'G90') { absolute = absoluteE = true; continue; }
        if (command === 'G91') { absolute = absoluteE = false; continue; }
        if (command === 'M82') { absoluteE = true; continue; }
        if (command === 'M83') { absoluteE = false; continue; }
        if (command === 'G92') { for (const word of code.slice(1)) if (/^e/i.test(word)) e = Number(word.slice(1)) || 0; continue; }
        if (!/^G0?[0-3]$/.test(command)) continue;
        let nx = x, ny = y, nz = z, extruded = 0, moved = false;
        for (const word of code.slice(1)) {
          const value = Number(word.slice(1));
          if (!Number.isFinite(value)) continue;
          switch (word[0].toUpperCase()) {
            case 'X': nx = absolute ? value : x + value; moved = true; break;
            case 'Y': ny = absolute ? value : y + value; moved = true; break;
            case 'Z': nz = absolute ? value : z + value; break;
            case 'E': extruded = absoluteE ? value - e : value; e = absoluteE ? value : e + value; break;
          }
        }
        if (printing && moved && extruded > 0 && !/^G0?0$/.test(command)) {
          if (!current || (!hasMarkers && Math.abs(nz - z0) > 1e-4)) {
            current = { z: nz, moves: [] };
            z0 = nz;
            result.push(current);
          }
          current.z = Math.max(current.z, nz);
          current.moves.push(x, y, nx, ny);
          box.minX = Math.min(box.minX, x, nx); box.maxX = Math.max(box.maxX, x, nx);
          box.minY = Math.min(box.minY, y, ny); box.maxY = Math.max(box.maxY, y, ny);
          box.minZ = Math.min(box.minZ, nz); box.maxZ = Math.max(box.maxZ, nz);
        }
        x = nx; y = ny; z = nz;
      }
      return { layers: result.filter(layer => layer.moves.length).map(layer => ({ z: layer.z, moves: Float32Array.from(layer.moves) })), box };
    }

    function shade(hex, factor) {
      const value = parseInt(hex.slice(1, 7), 16);
      const channel = shift => Math.min(255, Math.round(((value >> shift) & 255) * factor));
      return `rgb(${channel(16)},${channel(8)},${channel(0)})`;
    }

    function draw() {
      frame = 0;
      const size = Math.min(canvas.parentElement.clientWidth, 640);
      const ratio = window.devicePixelRatio || 1;
      canvas.width = canvas.height = Math.round(size * ratio);
      canvas.style.width = canvas.style.height = `${size}px`;
      const context = canvas.getContext('2d');
      context.setTransform(ratio, 0, 0, ratio, 0, 0);
      context.clearRect(0, 0, size, size);
      if (!layers.length) return;
      const index = Number(slider.value);
      const { minX, maxX, minY, maxY, minZ, maxZ } = bounds;
      const top = topView.checked;
      // Isometric from the front left, or straight down for the top view.
      const project = top
        ? (px, py) => [px, -py]
        : (px, py, pz) => [(px - py) * 0.7071, -(px + py) * 0.4082 - pz * 0.8165];
      const corners = top ? [[minX, minY, 0], [maxX, maxY, 0]]
        : [[minX, minY, minZ], [maxX, minY, minZ], [minX, maxY, minZ], [maxX, maxY, minZ],
          [minX, minY, maxZ], [maxX, minY, maxZ], [minX, maxY, maxZ], [maxX, maxY, maxZ]];
      const points = corners.map(([px, py, pz]) => project(px, py, pz));
      const sx = points.map(p => p[0]), sy = points.map(p => p[1]);
      const scale = (size - 24) / Math.max(Math.max(...sx) - Math.min(...sx), Math.max(...sy) - Math.min(...sy), 1);
      const ox = (size - (Math.max(...sx) - Math.min(...sx)) * scale) / 2 - Math.min(...sx) * scale;
      const oy = (size - (Math.max(...sy) - Math.min(...sy)) * scale) / 2 - Math.min(...sy) * scale;
      context.lineCap = 'round';
      const from = top ? Math.max(0, index - 1) : 0;
      for (let i = from; i <= index; i++) {
        const layer = layers[i];
        const current = i === index;
        context.strokeStyle = current ? shade(colour, 1.15) : top ? 'rgba(128,128,128,0.35)'
          : shade(colour, 0.35 + 0.5 * (layer.z - minZ) / Math.max(maxZ - minZ, 0.001));
        context.lineWidth = current ? 1.6 : 1;
        context.beginPath();
        const moves = layer.moves;
        for (let m = 0; m < moves.length; m += 4) {
          const [x0, y0] = project(moves[m], moves[m + 1], layer.z);
          const [x1, y1] = project(moves[m + 2], moves[m + 3], layer.z);
          context.moveTo(x0 * scale + ox, y0 * scale + oy);
          context.lineTo(x1 * scale + ox, y1 * scale + oy);
        }
        context.stroke();
      }
      label.textContent = `Layer ${index + 1} of ${layers.length} · ${layers[index].z.toFixed(2)} mm`;
    }

    const schedule = () => { frame ||= requestAnimationFrame(draw); };
    slider.addEventListener('input', schedule);
    topView.addEventListener('change', schedule);
    field('layerDown').addEventListener('click', () => { slider.value = Number(slider.value) - 1; schedule(); });
    field('layerUp').addEventListener('click', () => { slider.value = Number(slider.value) + 1; schedule(); });
    field('closeLayerViewer').addEventListener('click', () => dialog.close());
    window.addEventListener('resize', () => { if (dialog.open) schedule(); });

    async function open(id, name, filamentColour) {
      colour = /^#[0-9a-f]{6}/i.test(filamentColour || '') ? filamentColour.slice(0, 7) : '#5b9bff';
      field('layerViewerTitle').textContent = name;
      layers = [];
      label.textContent = 'Loading G-code…';
      slider.disabled = true;
      dialog.showModal();
      const request = loading = fetch(`/api/queue/${encodeURIComponent(id)}/gcode`).then(async response => {
        if (!response.ok) throw new Error('Could not load the G-code.');
        if (Number(response.headers.get('Content-Length')) > 150 * 1024 * 1024) throw new Error('This G-code is too large to show here.');
        return parse(await response.text());
      });
      try {
        const parsed = await request;
        if (loading !== request) return;
        layers = parsed.layers;
        bounds = parsed.box;
        if (!layers.length) throw new Error('This G-code has no extrusion moves.');
        slider.max = layers.length - 1;
        slider.value = layers.length - 1;
        slider.disabled = false;
        schedule();
      } catch (error) {
        if (loading === request) label.textContent = error.message;
      }
    }
    return { open };
  })();

  window.slicePreview = {
    // Preview cards for a finished slice job's queue jobs.
    async render(job) {
      await refreshQueue();
      const container = document.createElement('div');
      container.className = 'slice-previews';
      container.append(...job.queueJobIds.map(card));
      return container;
    },
    // A key that changes when anything shown in the previews changes.
    async key(jobs) {
      if (!jobs.some(job => job.queueJobIds?.length)) return '';
      await refreshQueue();
      return JSON.stringify(jobs.flatMap(job => job.queueJobIds ?? []).map(id => queueJobs.get(id)?.status ?? 'gone'));
    },
    changed: null,
  };
})();
