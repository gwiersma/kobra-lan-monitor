// Queue page script (moved out of queue.html, #62). Classic script: its top-level functions stay
// global, for the inline onclick handlers and for slicer.js, slice-preview.js and ace-mapping.js (window.refresh).
const icon = shape => `<svg viewBox="0 0 24 24" aria-hidden="true">${shape}</svg>`;
const ICONS = {
  up: icon('<path d="M12 19V5M6 11l6-6 6 6"/>'),
  down: icon('<path d="M12 5v14M6 13l6 6 6-6"/>'),
  plus: icon('<path d="M12 5v14M5 12h14"/>'),
  minus: icon('<path d="M5 12h14"/>'),
  model: icon('<path d="M12 3 4 7.5v9L12 21l8-4.5v-9z"/><path d="m4 7.5 8 4.5 8-4.5M12 12v9"/>'),
};

const STATUS_LABELS = {
  Held: 'Needs your OK', Queued: 'Queued', Uploading: 'Uploading', Starting: 'Starting', Printing: 'Printing',
  Completed: 'Done', Failed: 'Failed',
};

function esc(s) {
  return String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}
function fmtSize(b) {
  if (!b) return '';
  return b > 1048576 ? (b / 1048576).toFixed(1) + ' MB' : Math.max(1, Math.round(b / 1024)) + ' KB';
}
function fmtTime(t) { return t ? new Date(t).toLocaleString([], { dateStyle: 'short', timeStyle: 'short' }) : ''; }

let lastView = null;

let startDefaults = null;
function render(view) {
  lastView = view;
  startDefaults = view.startDefaults;
  const busy = ['Uploading', 'Starting', 'Printing'];
  document.getElementById('printerLine').textContent = view.printerId
    ? `${view.printerName}, ${view.printerConnected ? (view.printerStateLabel || 'connected') : 'not connected'}`
    : 'No printer configured.';

  const waiting = view.jobs.filter(j => j.status === 'Queued').length;
  const active = view.jobs.some(j => busy.includes(j.status));
  // Any step of a print counts: leveling, heating, purging the nozzle.
  const printerBusy = view.printerConnected && view.printerStateKnown && !view.printerIdle;
  const card = document.getElementById('plateCard');
  const btn = document.getElementById('plateBtn');
  const title = document.getElementById('plateTitle');
  const hint = document.getElementById('plateHint');
  const connected = Boolean(view.printerConnected);
  card.classList.toggle('clear', view.plateClear);
  // The question takes the full width only while it holds up a waiting job.
  card.classList.toggle('blocking', connected && !view.plateClear && !active && !printerBusy && !view.paused && waiting > 0);
  card.classList.toggle('offline', Boolean(view.printerId) && !connected && !view.plateClear);
  if (view.plateClear) {
    title.textContent = 'Plate confirmed clear';
    hint.textContent = waiting ? 'The next job starts as soon as the printer is idle.' : 'Add a job and it will start right away.';
  } else if (!view.printerConnected) {
    title.textContent = 'Printer not connected';
    hint.textContent = 'The queue waits until the printer is back.';
  } else if (active || printerBusy) {
    title.textContent = 'Printing';
    hint.textContent = 'Once this print is done, clear the plate and confirm here.';
  } else if (waiting && view.plateBlockReason === 'object_on_build_plate') {
    title.textContent = 'Build plate issue';
    const jobsQueued = waiting === 1 ? 'Job queued' : `${waiting} jobs queued`;
    hint.textContent = `${jobsQueued} due to an object on the build plate. Please remove the object, then select “Plate is clear”.`;
  } else {
    title.textContent = 'Is the build plate clear?';
    hint.textContent = waiting
      ? `${waiting} job${waiting === 1 ? '' : 's'} waiting. The next print only starts after you confirm the plate is empty.`
      : 'The next print only starts after you confirm the plate is empty.';
  }
  if (view.printerConnected && !view.printerStateKnown && view.printerState) {
    hint.textContent += ` (Unrecognised printer state "${view.printerState}": the queue won't start jobs from it.)`;
  }
  if (view.stuckTask && !active) {
    hint.textContent += ` The printer still holds an old print task (${view.stuckTask}) and may refuse new prints. Turn the printer off and on first.`;
  }
  btn.disabled = view.plateClear || !view.printerConnected || active || printerBusy;

  document.getElementById('pausedCard').hidden = !view.paused;
  document.getElementById('pauseBtn').hidden = view.paused;
  document.getElementById('pauseBtn').textContent = active || printerBusy ? 'Pause after this print' : 'Pause new prints';
  const failed = view.jobs.find(j => j.status === 'Failed' && view.paused);
  const refused = view.jobs.find(j => j.status === 'Queued' && j.error);
  document.getElementById('pausedHint').textContent = refused
    ? `"${refused.fileName}" is still in line. ${refused.error}, then press Continue queue and confirm the plate.`
    : failed
    ? `"${failed.fileName}" failed: ${failed.error || 'unknown error'}. Check the printer, then retry it or press Continue queue.`
    : active || printerBusy ? 'The print that is running goes on. After that nothing starts until you press Continue queue.'
    : 'Nothing starts until you press Continue queue.';
  if (view.paused) btn.disabled = true;

  const upcoming = view.jobs.filter(j => !['Completed', 'Failed'].includes(j.status));
  pendingCount = view.jobs.filter(j => ['Queued', 'Held'].includes(j.status)).length;
  document.getElementById('clearBtn').hidden = pendingCount === 0;
  const pending = upcoming.filter(j => ['Queued', 'Held'].includes(j.status));
  refreshStorage(view);
  const showCompleted = document.getElementById('showCompleted').checked;
  const history = view.jobs.filter(j => j.status === 'Failed' || (showCompleted && j.status === 'Completed'))
    .sort((a, b) => new Date(b.finishedAt || 0) - new Date(a.finishedAt || 0));

  renderTotals(upcoming.filter(j => j.status !== 'Held'), upcoming.filter(j => j.status === 'Held').length);
  renderOutsidePrint(printerBusy && !active);

  let pos = 0;
  setList('jobs', upcoming.length ? upcoming.map(j => {
    const isPending = ['Queued', 'Held'].includes(j.status);
    const idx = pending.indexOf(j);
    if (j.status === 'Queued') pos++;
    const drying = j.status === 'Queued' && j.prePrintDrying && !j.prePrintDrying.complete;
    const status = drying ? 'Drying before print' : STATUS_LABELS[j.status] || j.status;
    const meta = [j.copies > 1 ? `copy ${Math.min(j.copiesDone + 1, j.copies)} of ${j.copies}` : '', fmtSize(j.sizeBytes),
      j.startedAt && !isPending ? 'started ' + fmtTime(j.startedAt) : 'added ' + fmtTime(j.addedAt)].filter(Boolean).join(', ');
    const id = esc(j.id);
    const name = esc(j.fileName);
    return `<li class="job${isPending ? '' : ' now'}${j.status === 'Held' ? ' held' : ''}" data-id="${id}">
      <div class="job-pos">${j.status === 'Queued' ? pos : ''}</div>
      ${jobThumb(j)}
      <div class="job-main">
        <h3 class="job-name">${name}</h3>
        ${jobFacts(j)}
        <div class="job-meta">${j.status === 'Queued' && !drying ? '' : `<span class="badge ${drying ? 'Drying' : esc(j.status)}">${esc(status)}</span>`}${esc(meta)}</div>
        ${j.status === 'Held' ? '<p class="held-note">Does not print until you press <b>OK to print</b>.</p>' : ''}
        ${isPending ? '' : progressLine()}
      </div>
      ${jobSize(j)}
      <div class="job-controls">
        ${j.status === 'Held' ? `<button class="primary" onclick="releaseJob('${id}')">OK to print</button>` : ''}
        <span class="copies" role="group" aria-label="Copies">
          <button class="icon-btn" aria-label="Fewer copies" title="Fewer copies" ${j.copies <= Math.max(1, j.copiesDone + 1) ? 'disabled' : ''} onclick="setCopies('${id}', ${j.copies - 1})">${ICONS.minus}</button>
          <span>${j.copies === 1 ? '1 copy' : j.copies + ' copies'}</span>
          <button class="icon-btn" aria-label="More copies" title="More copies" onclick="setCopies('${id}', ${j.copies + 1})">${ICONS.plus}</button>
        </span>
        ${isPending ? `<span class="order" role="group" aria-label="Order">
          <button class="icon-btn" title="Move up" aria-label="Move up" ${idx === 0 ? 'disabled' : ''} onclick="moveJob('${id}','up')">${ICONS.up}</button>
          <button class="icon-btn" title="Move down" aria-label="Move down" ${idx === pending.length - 1 ? 'disabled' : ''} onclick="moveJob('${id}','down')">${ICONS.down}</button>
        </span>` : ''}
        <span class="job-more">
          ${isPending && hasFilaments(j) ? aceButton(j, id) : ''}
          ${isPending ? `<button class="quiet" onclick="startOptions.open('${id}')">${j.startOptions ? 'Start options (set)' : 'Start options'}</button>` : ''}
          <button class="quiet" onclick="view3d('${id}')">View in 3D</button>
          ${isPending ? `<button class="quiet danger" aria-label="Remove ${name}" onclick="removeJob('${id}')">Remove</button>` : ''}
        </span>
      </div>
    </li>`;
  }).join('') : '<li class="empty"><strong>Nothing waiting</strong>Add G-code here or send it from your slicer.</li>');

  setList('history', history.length ? history.map(j => {
    const id = esc(j.id);
    const name = esc(j.fileName);
    const meta = [j.copies > 1 ? `${j.copiesDone} of ${j.copies} copies` : '', fmtTime(j.finishedAt),
      fmtDuration(j.startedAt, j.finishedAt)].filter(Boolean).join(', ');
    return `<li class="job history" data-id="${id}">
      ${jobThumb(j)}
      <div class="job-main">
        <h3 class="job-name">${name}</h3>
        <div class="job-meta"><span class="badge ${esc(j.status)}">${esc(STATUS_LABELS[j.status] || j.status)}</span>${esc(meta)}</div>
        ${j.error ? `<div class="job-error">${esc(j.error)}</div>` : ''}
        ${jobFacts(j, true)}
      </div>
      <div class="job-controls">
        <button class="secondary" onclick="requeueJob('${id}')">${j.status === 'Failed' ? 'Retry' : 'Print again'}</button>
        <button class="quiet" onclick="view3d('${id}')">View in 3D</button>
        <button class="quiet danger" aria-label="Delete ${name}" onclick="removeJob('${id}', true)">Delete</button>
      </div>
    </li>`;
  }).join('') : `<li class="empty">${!showCompleted && view.jobs.some(j => j.status === 'Completed')
    ? 'Completed prints are hidden.' : 'No finished jobs yet.'}</li>`);
}

// Leaves an unchanged list alone, and keeps the keyboard focus when it does change.
const shownLists = {};
function setList(id, html) {
  if (shownLists[id] === html) return;
  shownLists[id] = html;
  const list = document.getElementById(id);
  const focused = list.contains(document.activeElement) ? document.activeElement : null;
  const row = focused?.closest('[data-id]');
  const label = focused && (focused.getAttribute('aria-label') || focused.textContent);
  list.innerHTML = html;
  if (!row) return;
  const again = [...list.querySelectorAll('[data-id]')].find(item => item.dataset.id === row.dataset.id);
  [...again?.querySelectorAll('button') ?? []]
    .find(button => (button.getAttribute('aria-label') || button.textContent) === label)?.focus();
}

function renderTotals(jobs, held) {
  const left = j => Math.max(1, j.copies - j.copiesDone);
  const prints = jobs.reduce((sum, j) => sum + left(j), 0);
  // A sum over jobs without slicer data would be too low, so it says "at least".
  const sum = key => {
    const known = jobs.filter(j => j.metadata?.[key] != null);
    return known.length && [known.reduce((total, j) => total + j.metadata[key] * left(j), 0), known.length < jobs.length ? 'at least ' : ''];
  };
  const time = sum('estimatedSeconds');
  // The running copy only counts for what is left of it.
  const running = jobs.find(j => j.status === 'Printing');
  if (time && running?.metadata?.estimatedSeconds != null && printerStatus?.remainTimeSeconds > 0)
    time[0] += printerStatus.remainTimeSeconds - running.metadata.estimatedSeconds;
  const weight = sum('filamentGrams');
  document.getElementById('queueTotals').hidden = !prints && !held;
  document.getElementById('totalTime').textContent = time ? time[1] + fmtSeconds(time[0]) : '–';
  document.getElementById('totalWeight').textContent = weight ? `${weight[1]}${Math.round(weight[0])} g` : '–';
  document.getElementById('totalPrints').textContent = prints;
  document.getElementById('heldTotal').hidden = !held;
  document.getElementById('totalHeld').textContent = held;
}

// The live progress of the running print, from the same status the Print page uses.
let printerStatus = null;
function progressLine() {
  const s = printerStatus;
  if (s?.connectionStatus !== 'connected' || !(s.progress > 0)) return '';
  const percent = Math.min(100, Math.round(s.progress));
  const text = [`${percent}%`, s.remainTimeSeconds ? `${fmtSeconds(s.remainTimeSeconds)} left` : ''].filter(Boolean).join(', ');
  return `<div class="job-progress"><progress max="100" value="${percent}" aria-label="Print progress"></progress><span>${text}</span></div>`;
}

// A print that was started outside the queue also holds it up.
function renderOutsidePrint(show) {
  const box = document.getElementById('nowOutside');
  box.hidden = !show;
  const html = show ? `<strong>${esc(printerStatus?.filename || 'The printer is busy')}</strong>
    <span>${esc(lastView.printerStateLabel || 'Printing')}. This print was not started from the queue.</span>${progressLine()}` : '';
  if (box.dataset.html !== html) { box.dataset.html = html; box.innerHTML = html; }
}

function fmtSeconds(sec) {
  if (sec == null) return '';
  const h = Math.floor(sec / 3600), m = Math.round((sec % 3600) / 60);
  return h ? `${h}h ${m}m` : `${Math.max(1, m)} min`;
}

// Time and weight, at the right of a job.
function jobSize(j) {
  const m = j.metadata || {};
  return `<div class="job-size">
    ${m.estimatedSeconds != null ? `<strong>${esc(fmtSeconds(m.estimatedSeconds))}</strong>` : ''}
    ${m.filamentGrams != null ? `<span>${esc(m.filamentGrams.toFixed(1))} g</span>` : ''}
    ${edgeWarning(m)}
    ${j.copies > 1 && (m.estimatedSeconds != null || m.filamentGrams != null) ? '<span>per copy</span>' : ''}
  </div>`;
}

// What else the slicer said: filaments, layers and the start options.
function jobFacts(j, withSize = false) {
  const m = j.metadata;
  const parts = [];
  for (const [i, type] of (m?.filamentTypes ?? []).entries()) {
    const c = m.filamentColours?.[i];
    const swatch = c && /^#[0-9a-f]{3,8}$/i.test(c) ? `<span class="swatch" style="background:${c}"></span>` : '';
    parts.push(swatch + esc(type));
  }
  if (withSize && m?.estimatedSeconds != null) parts.push(esc(fmtSeconds(m.estimatedSeconds)));
  if (withSize && m?.filamentGrams != null) parts.push(esc(m.filamentGrams.toFixed(1)) + ' g');
  if (m?.layerCount != null) parts.push(esc(m.layerCount) + ' layers');
  const start = m && window.startOptions?.describe(j, startDefaults);
  if (start) parts.push('Start: ' + esc(start));
  return parts.length ? `<div class="job-facts">${parts.map(part => `<span>${part}</span>`).join('')}</div>` : '';
}

// The ACE slots button; a warning (wrong material, empty slot, too little filament left) shows on it (#58).
function aceButton(j, id) {
  // The shortage also covers a single-colour print without chosen slots, from the loaded spool.
  const known = lastView?.aceWarnings?.[j.id] || [];
  const short = lastView?.filamentShortages?.[j.id];
  const warnings = known.length || !short ? known : [short];
  const label = warnings.length ? 'Check slots' : j.slotMapping ? 'Slots (set)' : 'Slots';
  const title = warnings.length ? warnings.join('\n') : 'ACE slots';
  return `<button class="quiet${warnings.length ? ' warn' : ''}" title="${esc(title)}" onclick="aceMapping.open('${id}')">${esc(label)}</button>`;
}

// The slicer allows a print right up to the edge, but plate clips and adhesion are worst there.
function edgeWarning(m) {
  if (m.edgeMm == null || m.edgeMm >= 2) return '';
  return `<span class="edge-warning">${m.edgeMm < 0 ? 'Outside the bed' : 'At the edge of the bed'}</span>`;
}

// G-code that names its filaments can be mapped to ACE slots (#25).
function hasFilaments(j) {
  const m = j.metadata || {};
  return (m.filamentColours?.length || m.filamentTypes?.length || m.filamentMmPerFilament?.length) > 0;
}

// The print in 3D (#78), in the layer viewer.
function view3d(id) {
  const job = lastView?.jobs.find(item => item.id === id);
  if (job) window.layerViewer?.open(id, job.fileName, job.metadata?.filamentColours?.[0]);
}

// The G-code's own thumbnail, or one the server renders from the toolpath (#26); a placeholder if neither works.
function jobThumb(j) {
  return `<button class="job-thumb" aria-label="View ${esc(j.fileName)} in 3D" title="View in 3D" onclick="view3d('${esc(j.id)}')">${ICONS.model}
    <img loading="lazy" alt="" src="/api/queue/${encodeURIComponent(j.id)}/thumbnail" onload="this.classList.remove('waiting')" onerror="retryThumb(this)"><span class="thumb-3d" aria-hidden="true">3D</span></button>`;
}

// The server renders missing thumbnails in the background (#59), so ask again for a while.
function retryThumb(img) {
  img.classList.add('waiting');
  const tries = Number(img.dataset.tries || 0) + 1;
  img.dataset.tries = tries;
  if (tries > 40) return;
  setTimeout(() => { if (img.isConnected) img.src = img.src.split('?')[0] + '?try=' + tries; }, 3000);
}

function fmtDuration(from, to) {
  if (!from || !to) return '';
  const mins = Math.round((new Date(to) - new Date(from)) / 60000);
  if (mins < 1) return '<1 min';
  const h = Math.floor(mins / 60), m = mins % 60;
  return h ? `${h}h ${m}m` : `${m} min`;
}

async function postJson(url, body) {
  const res = await fetch(url, {
    method: 'POST',
    headers: body ? { 'Content-Type': 'application/json' } : undefined,
    body: body ? JSON.stringify(body) : undefined,
  });
  if (!res.ok) {
    const data = await res.json().catch(() => null);
    setMsg(data?.error || `Request failed (${res.status}).`, 'err');
  }
  refresh();
  return res.ok;
}

const moveJob = (id, direction) => postJson(`/api/queue/${encodeURIComponent(id)}/move`, { direction });
const setCopies = (id, copies) => postJson(`/api/queue/${encodeURIComponent(id)}/copies`, { copies });
const requeueJob = id => postJson(`/api/queue/${encodeURIComponent(id)}/requeue`);
const setPaused = paused => postJson(paused ? '/api/queue/pause' : '/api/queue/resume');

async function refresh() {
  try {
    const [res, status] = await Promise.all([fetch('/api/queue'),
      fetch('/api/status', { cache: 'no-store' }).then(r => r.ok ? r.json() : null).catch(() => null)]);
    printerStatus = status;
    if (res.redirected || res.status === 401) { location.href = '/login'; return; }
    if (res.ok) render(await res.json());
  } catch (e) { /* keep last view; next poll retries */ }
}

let pendingCount = 0;
async function clearQueue() {
  const n = pendingCount;
  if (!n || !confirm(`Remove ${n} waiting job${n === 1 ? '' : 's'} (including jobs that need your OK) from the queue? A print that is already running is not affected.`)) return;
  const res = await fetch('/api/queue/clear', { method: 'POST' });
  if (!res.ok) { setMsg('Could not clear the queue.', 'err'); return; }
  const { removed } = await res.json();
  setMsg(`Removed ${removed} job${removed === 1 ? '' : 's'} from the queue.`, 'ok');
  refresh();
}

let msgTimer;
function setMsg(text, kind) {
  const el = document.getElementById('uploadMsg');
  el.textContent = text;
  el.className = 'msg toast' + (kind ? ' ' + kind : '');
  clearTimeout(msgTimer);
  msgTimer = setTimeout(() => { el.textContent = ''; }, kind === 'err' ? 20000 : 6000);
}

async function uploadFiles(files) {
  const label = document.getElementById('uploadLabel');
  const added = [], failed = [];
  for (const file of files) {
    if (!/\.gcode(?:\.3mf)?$/i.test(file.name)) { failed.push(`${file.name}: only .gcode and .gcode.3mf files can be queued.`); continue; }
    label.textContent = `Uploading ${file.name}…`;
    const form = new FormData();
    form.append('file', file);
    try {
      const res = await fetch('/api/queue', { method: 'POST', body: form });
      const body = await res.json().catch(() => null);
      if (res.ok) added.push(file.name);
      else failed.push(`${file.name}: ${body?.error || 'upload failed (' + res.status + ')'}`);
    } catch (e) {
      failed.push(`${file.name}: could not reach the server.`);
    }
  }
  if (added.length || failed.length)
    setMsg([...failed, added.length ? `Added ${added.join(', ')}.` : ''].filter(Boolean).join('\n'), failed.length ? 'err' : 'ok');
  label.textContent = 'Add G-code to queue';
  document.getElementById('fileInput').value = '';
  refresh();
}

// Files can be dropped anywhere on the page: G-code goes to the queue, a model to the built-in slicer.
function dropFiles(files) {
  const models = files.filter(file => /\.(stl|step|stp|3mf)$/i.test(file.name) && !/\.gcode\.3mf$/i.test(file.name));
  const slicing = !document.getElementById('builtInSlicer').hidden && !document.getElementById('sliceControls').hidden
    && !document.getElementById('chooseSliceFile').disabled;
  const model = slicing && models[0];
  const rest = files.filter(file => file !== model);
  if (rest.length) uploadFiles(rest);
  if (!model) return;
  const transfer = new DataTransfer();
  transfer.items.add(model);
  const input = document.getElementById('sliceFile');
  input.files = transfer.files;
  input.dispatchEvent(new Event('change'));
}

let dragDepth = 0;
const dropZone = document.getElementById('dropZone');
const dragsFiles = event => event.dataTransfer?.types.includes('Files') && !document.querySelector('dialog[open]');
document.addEventListener('dragenter', event => { if (dragsFiles(event)) { dragDepth++; dropZone.classList.add('over'); } });
document.addEventListener('dragleave', event => { if (dragsFiles(event) && --dragDepth <= 0) { dragDepth = 0; dropZone.classList.remove('over'); } });
document.addEventListener('dragover', event => { if (event.dataTransfer?.types.includes('Files')) event.preventDefault(); });
document.addEventListener('drop', event => {
  if (!event.dataTransfer?.types.includes('Files')) return;
  event.preventDefault();
  dragDepth = 0;
  dropZone.classList.remove('over');
  if (dragsFiles(event)) dropFiles([...event.dataTransfer.files]);
});

// --- The space the stored G-code takes (all printers together) ---
let storage = null;
let storageKey = '';
async function refreshStorage(view, force) {
  const key = view.jobs.map(j => j.id + j.status).join();
  if (!force && key === storageKey) return;
  storageKey = key;
  try {
    const res = await fetch('/api/queue/storage', { cache: 'no-store' });
    if (!res.ok) throw new Error();
    storage = await res.json();
  } catch {
    storageKey = '';   // try again at the next refresh
    return;
  }
  const { usedBytes, freeBytes, totalBytes } = storage;
  const size = cleanup.formatBytes;
  const low = freeBytes != null && freeBytes < Math.min(500 * 1024 ** 2, totalBytes / 10);
  const box = document.getElementById('queueStorage');
  box.hidden = !usedBytes && !low;
  box.classList.toggle('low', low);
  document.getElementById('queueStorageText').textContent = `${size(usedBytes)} used`
    + (freeBytes == null ? '' : `, ${size(freeBytes)} free of ${size(totalBytes)}`) + (low ? '. Almost full: clean up, or new prints may not fit.' : '');
  const bar = document.getElementById('queueStorageBar');
  bar.hidden = box.hidden || freeBytes == null;
  bar.classList.toggle('low', low);
  if (!bar.hidden) {
    const finished = view.jobs.filter(j => ['Completed', 'Failed'].includes(j.status)).reduce((sum, j) => sum + (storage.jobs[j.id] ?? 0), 0);
    cleanup.storageBar(bar, [
      { label: 'Finished prints', size: finished, tone: 1 },
      { label: 'Other jobs', size: usedBytes - finished, tone: 2 },
      { label: 'Other data on this disk', size: Math.max(0, totalBytes - freeBytes - usedBytes), tone: 'other' },
      { label: 'Free', size: freeBytes, tone: 'free' },
    ]);
  }
  document.getElementById('queueCleanup').hidden = !view.jobs.some(j => ['Completed', 'Failed'].includes(j.status));
}

async function cleanUpQueue() {
  await refreshStorage(lastView, true);
  const result = await cleanup.open({
    title: 'Clean up finished prints',
    place: 'Deletes them from the history with their G-code, so you can no longer view them in 3D or print them again from here. Waiting jobs, statistics and the files on the printer stay.',
    question: count => `Delete ${count} from the history? This cannot be undone.`,
    items: lastView.jobs.filter(j => ['Completed', 'Failed'].includes(j.status))
      .map(j => ({ id: j.id, name: j.fileName, size: storage?.jobs[j.id] ?? j.sizeBytes, date: j.finishedAt || j.addedAt })),
    async remove(item) {
      try {
        const res = await fetch('/api/queue/' + encodeURIComponent(item.id), { method: 'DELETE' });
        if (res.ok || res.status === 404) return null;
        return (await res.json().catch(() => null))?.error || `Could not delete ${item.name}.`;
      } catch {
        return 'Could not reach server.';
      }
    },
  });
  if (!result) return;
  setMsg([`Deleted ${cleanup.count(result.deleted.length)}.`, result.error ?? ''].filter(Boolean).join(' '), result.error ? 'err' : 'ok');
  refresh();
}

async function removeJob(id, fromHistory) {
  const job = lastView?.jobs.find(j => j.id === id);
  const name = job?.fileName ?? 'this job';
  if (!confirm(fromHistory ? `Delete "${name}" from the history? Its G-code file is deleted too.`
                           : `Remove "${name}" from the queue?`)) return;
  const res = await fetch('/api/queue/' + encodeURIComponent(id), { method: 'DELETE' });
  if (!res.ok) {
    const body = await res.json().catch(() => null);
    setMsg(body?.error || 'Could not remove the job.', 'err');
  }
  refresh();
}

async function releaseJob(id) {
  const res = await fetch('/api/queue/' + encodeURIComponent(id) + '/release', { method: 'POST' });
  if (!res.ok) {
    const body = await res.json().catch(() => null);
    setMsg(body?.error || 'Could not put the job in line.', 'err');
  }
  refresh();
}

document.getElementById('slicerHost').textContent = location.host;

function renderKeyState(configured, freshKey) {
  const keyEl = document.getElementById('slicerKey');
  if (freshKey) {
    keyEl.textContent = freshKey + '  (copy it now: it is only shown once)';
  } else {
    keyEl.textContent = configured ? 'Set (hidden). Generate a new one if you lost it.' : 'Not set: slicer access is off.';
  }
  document.getElementById('keyBtn').textContent = configured ? 'Generate new API key' : 'Generate API key';
  document.getElementById('keyBtn').dataset.replace = configured ? '1' : '';
  document.getElementById('revokeBtn').hidden = !configured;
}

async function loadKeyState() {
  try {
    const res = await fetch('/api/settings/slicer-api-key');
    if (res.ok) renderKeyState((await res.json()).configured);
  } catch (e) {}
}

async function generateKey() {
  const btn = document.getElementById('keyBtn');
  if (btn.dataset.replace && !confirm('Replace the API key? Slicers using the old key stop working.')) return;
  const res = await fetch('/api/settings/slicer-api-key', { method: 'POST' });
  if (!res.ok) { setMsg('Could not generate a key.', 'err'); return; }
  const { key } = await res.json();
  renderKeyState(true, key);
  try { await navigator.clipboard.writeText(key); setMsg('API key copied to the clipboard.', 'ok'); } catch (e) {}
}

async function revokeKey() {
  if (!confirm('Disable slicer access? Slicers using the current key stop working.')) return;
  await fetch('/api/settings/slicer-api-key', { method: 'DELETE' });
  renderKeyState(false);
}

loadKeyState();

async function loadOrcaBrand() {
  const res = await fetch('/api/settings/orca-filament-brand').catch(() => null);
  if (res?.ok) document.getElementById('orcaBrand').value = (await res.json()).brand;
}

async function saveOrcaBrand(brand) {
  const res = await fetch('/api/settings/orca-filament-brand', {
    method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ brand }),
  });
  setMsg(res.ok ? 'Saved. Sync the filaments in OrcaSlicer again.' : 'Could not save.', res.ok ? 'ok' : 'err');
}

loadOrcaBrand();

document.getElementById('apiBase').textContent = location.origin + '/api/v1';

function renderTokenState(configured, fresh) {
  document.getElementById('apiToken').textContent = fresh
    ? fresh + '  (copy it now: it is only shown once)'
    : configured ? 'Set (hidden). Generate a new one if you lost it.' : 'Not set: API access is off.';
  document.getElementById('tokenBtn').textContent = configured ? 'Generate new API token' : 'Generate API token';
  document.getElementById('tokenBtn').dataset.replace = configured ? '1' : '';
  document.getElementById('revokeTokenBtn').hidden = !configured;
}

async function loadTokenState() {
  try {
    const res = await fetch('/api/settings/api-token');
    if (res.ok) renderTokenState((await res.json()).configured);
  } catch (e) {}
}

async function generateToken() {
  const btn = document.getElementById('tokenBtn');
  if (btn.dataset.replace && !confirm('Replace the API token? Home Assistant stops working until you update it.')) return;
  const res = await fetch('/api/settings/api-token', { method: 'POST' });
  if (!res.ok) { setMsg('Could not generate a token.', 'err'); return; }
  const { token } = await res.json();
  renderTokenState(true, token);
  try { await navigator.clipboard.writeText(token); setMsg('API token copied to the clipboard.', 'ok'); } catch (e) {}
}

async function revokeToken() {
  if (!confirm('Disable API access? Home Assistant stops working.')) return;
  await fetch('/api/settings/api-token', { method: 'DELETE' });
  renderTokenState(false);
}

loadTokenState();

async function confirmPlate() {
  if (!confirm(await plateCheck.confirmText())) return;
  const res = await fetch('/api/queue/plate-cleared', { method: 'POST' });
  if (!res.ok) {
    const body = await res.json().catch(() => null);
    setMsg(body?.error || 'Could not confirm the plate.', 'err');
  }
  refresh();
}

refresh();
setInterval(refresh, 3000);
