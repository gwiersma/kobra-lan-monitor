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

  // --- Layer viewer (#60) ---
  // The server splits the G-code into simplified layers; the browser fetches only the layers it
  // draws and keeps at most CACHE_BYTES of them. The isometric view draws every layer up to the
  // current one when they fit in DRAW_BYTES, otherwise every n-th lower layer.
  const viewer = (() => {
    const CACHE_BYTES = 48 * 1024 * 1024;
    const DRAW_BYTES = 16 * 1024 * 1024;
    const dialog = field('layerViewer');
    const canvas = field('layerCanvas');
    const canvas3d = field('layerCanvas3d');
    // The rotatable 3D view (#78); null without WebGL, then the fixed isometric view is drawn instead.
    let model3d = null;
    try { model3d = window.modelView?.create(canvas3d, () => schedule()); } catch { model3d = null; }
    let modelKey = '';
    const slider = field('layerSlider');
    const label = field('layerLabel');
    const topView = field('layerTopView');
    let jobId = null;
    let index = null;          // { bounds, layers: [{ z, segments }] }
    let cache = new Map();     // layer number -> Float32Array [x0, y0, x1, y1, ...]
    let cacheBytes = 0;
    let colour = '#5b9bff';
    let frame = 0;
    let fetching = false;
    let session = 0;

    // The layers to draw for the current view, current layer last.
    function wanted() {
      const current = Number(slider.value);
      if (topView.checked) return current > 0 ? [current - 1, current] : [current];
      let total = 0;
      for (let i = 0; i <= current; i++) total += index.layers[i].segments * 16;
      const step = Math.max(1, Math.ceil(total / DRAW_BYTES));
      const result = [];
      for (let i = current % step; i <= current; i += step) result.push(i);
      return result;
    }

    // "0-10,12": the layer list as ranges, for the query string.
    function ranges(numbers) {
      const parts = [];
      for (let i = 0; i < numbers.length;) {
        let j = i;
        while (j + 1 < numbers.length && numbers[j + 1] === numbers[j] + 1) j++;
        parts.push(i === j ? `${numbers[i]}` : `${numbers[i]}-${numbers[j]}`);
        i = j + 1;
      }
      return parts.join(',');
    }

    function evict(keep) {
      const current = Number(slider.value);
      const candidates = [...cache.keys()].filter(number => !keep.has(number))
        .sort((a, b) => Math.abs(b - current) - Math.abs(a - current));
      for (const number of candidates) {
        if (cacheBytes <= CACHE_BYTES) break;
        cacheBytes -= cache.get(number).byteLength;
        cache.delete(number);
      }
    }

    async function load() {
      if (fetching) return;
      fetching = true;
      const mine = session;
      try {
        while (mine === session) {
          const need = wanted();
          const missing = need.filter(number => !cache.has(number)).slice(0, 800);
          if (!missing.length) break;
          const response = await fetch(`/api/queue/${encodeURIComponent(jobId)}/layers/data?layers=${ranges(missing)}`);
          if (!response.ok) throw new Error('Could not load the layers.');
          const buffer = await response.arrayBuffer();
          if (mine !== session) return;
          const view = new DataView(buffer);
          let offset = 0, received = 0;
          while (offset + 8 <= buffer.byteLength) {
            const number = view.getUint32(offset, true);
            const floats = view.getUint32(offset + 4, true) * 4;
            offset += 8;
            const moves = new Float32Array(floats);
            for (let f = 0; f < floats; f++) moves[f] = view.getFloat32(offset + f * 4, true);
            offset += floats * 4;
            if (!cache.has(number)) { cache.set(number, moves); cacheBytes += moves.byteLength; }
            received++;
          }
          evict(new Set(need));
          schedule();
          if (!received) break;
        }
      } catch (error) {
        if (mine === session) label.textContent = error.message;
      } finally {
        fetching = false;
        // A newer view (reopened, or moved on) may be waiting for this loop to finish.
        if (mine !== session && dialog.open && index) schedule();
      }
    }

    function shade(hex, factor) {
      const value = parseInt(hex.slice(1, 7), 16);
      const channel = shift => Math.min(255, Math.round(((value >> shift) & 255) * factor));
      return `rgb(${channel(16)},${channel(8)},${channel(0)})`;
    }

    // 3D: the loaded layers of the current view as one vertex list; rebuilt only when they change.
    function draw3d(size, ratio) {
      const current = Number(slider.value);
      const need = wanted();
      const loaded = need.filter(number => cache.has(number));
      const key = `${jobId}:${loaded.join(',')}`;
      if (key !== modelKey) {
        let segments = 0;
        for (const number of loaded) segments += cache.get(number).length / 4;
        const vertices = new Float32Array(segments * 6);
        let v = 0;
        for (const number of loaded) {
          const moves = cache.get(number), z = index.layers[number].z;
          for (let m = 0; m < moves.length; m += 4) {
            vertices[v++] = moves[m]; vertices[v++] = moves[m + 1]; vertices[v++] = z;
            vertices[v++] = moves[m + 2]; vertices[v++] = moves[m + 3]; vertices[v++] = z;
          }
        }
        model3d.setModel(vertices, index.bounds);
        modelKey = key;
      }
      model3d.draw(size, ratio, colour, index.layers[current].z);
      const missing = need.length - loaded.length;
      label.textContent = `Layer ${current + 1} of ${index.layers.length} · ${index.layers[current].z.toFixed(2)} mm`
        + (missing ? ' · loading…' : '');
      if (missing) load();
    }

    function draw() {
      frame = 0;
      const size = Math.min(canvas.parentElement.clientWidth, 640);
      const ratio = window.devicePixelRatio || 1;
      const in3d = Boolean(model3d && index?.layers.length && !topView.checked);
      canvas.hidden = in3d;
      canvas3d.hidden = !in3d;
      field('layerHint').hidden = !in3d;
      if (in3d) { draw3d(size, ratio); return; }
      canvas.width = canvas.height = Math.round(size * ratio);
      canvas.style.width = canvas.style.height = `${size}px`;
      const context = canvas.getContext('2d');
      context.setTransform(ratio, 0, 0, ratio, 0, 0);
      context.clearRect(0, 0, size, size);
      if (!index?.layers.length) return;
      const current = Number(slider.value);
      const { minX, maxX, minY, maxY, minZ, maxZ } = index.bounds;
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
      const need = wanted();
      let missing = 0;
      for (const number of need) {
        const moves = cache.get(number);
        if (!moves) { missing++; continue; }
        const z = index.layers[number].z;
        const isCurrent = number === current;
        context.strokeStyle = isCurrent ? shade(colour, 1.15) : top ? 'rgba(128,128,128,0.35)'
          : shade(colour, 0.35 + 0.5 * (z - minZ) / Math.max(maxZ - minZ, 0.001));
        context.lineWidth = isCurrent ? 1.6 : 1;
        context.beginPath();
        for (let m = 0; m < moves.length; m += 4) {
          const [x0, y0] = project(moves[m], moves[m + 1], z);
          const [x1, y1] = project(moves[m + 2], moves[m + 3], z);
          context.moveTo(x0 * scale + ox, y0 * scale + oy);
          context.lineTo(x1 * scale + ox, y1 * scale + oy);
        }
        context.stroke();
      }
      label.textContent = `Layer ${current + 1} of ${index.layers.length} · ${index.layers[current].z.toFixed(2)} mm`
        + (missing ? ' · loading…' : '');
      if (missing) load();
    }

    const schedule = () => { frame ||= requestAnimationFrame(draw); };
    slider.addEventListener('input', schedule);
    topView.addEventListener('change', schedule);
    field('layerDown').addEventListener('click', () => { slider.value = Number(slider.value) - 1; schedule(); });
    field('layerUp').addEventListener('click', () => { slider.value = Number(slider.value) + 1; schedule(); });
    field('closeLayerViewer').addEventListener('click', () => dialog.close());
    dialog.addEventListener('close', () => { session++; cache = new Map(); cacheBytes = 0; index = null; });
    window.addEventListener('resize', () => { if (dialog.open) schedule(); });

    async function open(id, name, filamentColour) {
      colour = /^#[0-9a-f]{6}/i.test(filamentColour || '') ? filamentColour.slice(0, 7) : '#5b9bff';
      field('layerViewerTitle').textContent = name;
      const mine = ++session;
      jobId = id;
      modelKey = '';
      model3d?.reset();
      index = null;
      cache = new Map();
      cacheBytes = 0;
      label.textContent = 'Reading layers…';
      slider.disabled = true;
      dialog.showModal();
      schedule();
      try {
        const response = await fetch(`/api/queue/${encodeURIComponent(id)}/layers`);
        if (!response.ok) throw new Error('Could not load the G-code.');
        const loaded = await response.json();
        if (mine !== session) return;
        if (!loaded.layers.length) throw new Error('This G-code has no extrusion moves.');
        index = loaded;
        slider.max = index.layers.length - 1;
        slider.value = index.layers.length - 1;
        slider.disabled = false;
        schedule();
      } catch (error) {
        if (mine === session) label.textContent = error.message;
      }
    }
    return { open };
  })();
  // The queue list opens the viewer too (#78).
  window.layerViewer = viewer;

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
