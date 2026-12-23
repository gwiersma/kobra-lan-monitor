// Preview of sliced models before they're queued (#26).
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

  // "PLA, 4.2 m, 12.5 g" per filament, falling back to the totals.
  function filaments(meta) {
    const count = Math.max(meta.filamentMmPerFilament?.length ?? 0, meta.filamentGramsPerFilament?.length ?? 0);
    const rows = [];
    for (let i = 0; i < count; i++) {
      const mm = meta.filamentMmPerFilament?.[i], grams = meta.filamentGramsPerFilament?.[i];
      if (!mm && !grams) continue;
      rows.push({
        colour: meta.filamentColours?.[i], type: meta.filamentTypes?.[i] || `Filament ${i + 1}`,
        text: [mm ? `${(mm / 1000).toFixed(2)} m` : null, grams ? `${grams.toFixed(1)} g` : null].filter(Boolean).join(', '),
      });
    }
    if (!rows.length && (meta.filamentMm || meta.filamentGrams)) {
      rows.push({
        colour: meta.filamentColours?.[0], type: meta.filamentTypes?.[0] || 'Filament',
        text: [meta.filamentMm ? `${(meta.filamentMm / 1000).toFixed(2)} m` : null,
          meta.filamentGrams ? `${meta.filamentGrams.toFixed(1)} g` : null].filter(Boolean).join(', '),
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
    button('Layers', 'secondary', () => window.layerViewer.open(id, job.fileName, meta.filamentColours?.[0]));

    details.append(name, facts, actions);
    element.append(image, details);
    return element;
  }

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
