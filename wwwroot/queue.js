// Queue page script (moved out of queue.html, #62). Classic script: its top-level functions stay
// global, for the inline onclick handlers and for slicer.js, slice-preview.js and ace-mapping.js (window.refresh).
const themeIcon = shape => `<svg viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${shape}</svg>`;
const THEME_ICONS = {
  auto: themeIcon('<circle cx="12" cy="12" r="8"/><path d="M12 4a8 8 0 0 1 0 16z" fill="currentColor"/>'),
  light: themeIcon('<circle cx="12" cy="12" r="4"/><path d="M12 3v2M12 19v2M3 12h2M19 12h2M5.6 5.6l1.4 1.4M17 17l1.4 1.4M5.6 18.4 7 17M17 7l1.4-1.4"/>'),
  dark: themeIcon('<path d="M20 14.5A8 8 0 0 1 9.5 4 8 8 0 1 0 20 14.5z"/>'),
};
function currentTheme() {
  try { const s = localStorage.getItem('theme'); return (s === 'light' || s === 'dark') ? s : 'auto'; }
  catch (e) { return 'auto'; }
}
function renderThemeToggle() { document.getElementById('themeToggle').innerHTML = THEME_ICONS[currentTheme()]; }
function cycleTheme() {
  const next = { auto: 'light', light: 'dark', dark: 'auto' }[currentTheme()];
  try { next === 'auto' ? localStorage.removeItem('theme') : localStorage.setItem('theme', next); } catch (e) {}
  if (next === 'auto') document.documentElement.removeAttribute('data-theme');
  else document.documentElement.setAttribute('data-theme', next);
  renderThemeToggle();
}
renderThemeToggle();

const STATUS_LABELS = {
  Held: 'On hold', Queued: 'Queued', Uploading: 'Uploading', Starting: 'Starting', Printing: 'Printing',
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
    ? `${view.printerName} · ${view.printerConnected ? (view.printerStateLabel || 'connected') : 'not connected'}`
    : 'No printer configured.';

  const waiting = view.jobs.filter(j => j.status === 'Queued').length;
  const active = view.jobs.some(j => busy.includes(j.status));
  // Any step of a print counts: leveling, heating, purging the nozzle.
  const printerBusy = view.printerConnected && view.printerStateKnown && !view.printerIdle;
  const card = document.getElementById('plateCard');
  const btn = document.getElementById('plateBtn');
  const title = document.getElementById('plateTitle');
  const hint = document.getElementById('plateHint');
  card.classList.toggle('clear', view.plateClear);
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
  const failed = view.jobs.find(j => j.status === 'Failed' && view.paused);
  const refused = view.jobs.find(j => j.status === 'Queued' && j.error);
  document.getElementById('pausedHint').textContent = refused
    ? `"${refused.fileName}" is still in line. ${refused.error}, then resume the queue and confirm the plate.`
    : failed
    ? `"${failed.fileName}" failed: ${failed.error || 'unknown error'}. Check the printer, then retry it or resume the queue.`
    : 'No new jobs start until you resume.';
  if (view.paused) btn.disabled = true;

  const upcoming = view.jobs.filter(j => !['Completed', 'Failed'].includes(j.status));
  pendingCount = view.jobs.filter(j => ['Queued', 'Held'].includes(j.status)).length;
  document.getElementById('clearBtn').hidden = pendingCount === 0;
  const pending = upcoming.filter(j => ['Queued', 'Held'].includes(j.status));
  const showCompleted = document.getElementById('showCompleted').checked;
  const history = view.jobs.filter(j => j.status === 'Failed' || (showCompleted && j.status === 'Completed'))
    .sort((a, b) => new Date(b.finishedAt || 0) - new Date(a.finishedAt || 0));

  const list = document.getElementById('jobs');
  let pos = 0;
  list.innerHTML = upcoming.length ? upcoming.map(j => {
    const isPending = ['Queued', 'Held'].includes(j.status);
    const idx = pending.indexOf(j);
    if (j.status === 'Queued') pos++;
    const copyInfo = j.copies > 1 ? `copy ${Math.min(j.copiesDone + 1, j.copies)}/${j.copies}` : '';
    const status = j.status === 'Queued' && j.prePrintDrying && !j.prePrintDrying.complete
      ? 'Drying before print' : STATUS_LABELS[j.status] || j.status;
    const meta = [copyInfo, fmtSize(j.sizeBytes),
      j.startedAt && !isPending ? 'started ' + fmtTime(j.startedAt) : 'added ' + fmtTime(j.addedAt)].filter(Boolean).join(' · ');
    const id = esc(j.id);
    const controls = isPending ? `
        <button class="icon-btn" title="Move up" aria-label="Move up" ${idx === 0 ? 'disabled' : ''} onclick="moveJob('${id}','up')">↑</button>
        <button class="icon-btn" title="Move down" aria-label="Move down" ${idx === pending.length - 1 ? 'disabled' : ''} onclick="moveJob('${id}','down')">↓</button>` : '';
    const copies = j.status === 'Printing' || j.status === 'Starting' || j.status === 'Uploading' || isPending ? `
        <span class="copies" title="Copies">
          <button class="icon-btn" aria-label="Fewer copies" ${j.copies <= Math.max(1, j.copiesDone + 1) ? 'disabled' : ''} onclick="setCopies('${id}', ${j.copies - 1})">−</button>
          <span>${j.copies}×</span>
          <button class="icon-btn" aria-label="More copies" onclick="setCopies('${id}', ${j.copies + 1})">+</button>
        </span>` : '';
    return `<li class="job">
      <div class="job-pos">${j.status === 'Queued' ? pos : ''}</div>
      ${jobThumb(j)}
      <div class="job-main">
        <div class="job-name">${esc(j.fileName)}</div>
        <div class="job-meta"><span class="badge ${esc(j.status)}">${esc(status)}</span>${esc(meta)}</div>
        ${jobFacts(j)}
      </div>
      <div class="job-controls">
        ${j.status === 'Held' ? `<button class="release-btn" onclick="releaseJob('${id}')">Release</button>` : ''}
        ${isPending && hasFilaments(j) ? aceButton(j, id) : ''}
        ${isPending ? `<button class="release-btn" title="Start options" onclick="startOptions.open('${id}')">${j.startOptions ? 'Options ✓' : 'Options'}</button>` : ''}
        <button class="release-btn" title="View in 3D" onclick="view3d('${id}')">3D</button>
        ${controls}${copies}
        ${isPending ? `<button class="remove-btn" title="Remove" aria-label="Remove ${esc(j.fileName)}" onclick="removeJob('${id}')">✕</button>` : ''}
      </div>
    </li>`;
  }).join('') : '<li class="empty">Nothing waiting. Add G-code above or send it from your slicer.</li>';

  const hist = document.getElementById('history');
  hist.innerHTML = history.length ? history.map(j => {
    const id = esc(j.id);
    const meta = [j.copies > 1 ? `${j.copiesDone}/${j.copies} copies` : '', fmtTime(j.finishedAt),
      fmtDuration(j.startedAt, j.finishedAt)].filter(Boolean).join(' · ');
    return `<li class="job history">
      ${jobThumb(j)}
      <div class="job-main">
        <div class="job-name">${esc(j.fileName)}</div>
        <div class="job-meta"><span class="badge ${esc(j.status)}">${esc(STATUS_LABELS[j.status] || j.status)}</span>${esc(meta)}</div>
        ${jobFacts(j)}
        ${j.error ? `<div class="job-error">${esc(j.error)}</div>` : ''}
      </div>
      <div class="job-controls">
        <button class="release-btn" onclick="requeueJob('${id}')">${j.status === 'Failed' ? 'Retry' : 'Print again'}</button>
        <button class="release-btn" title="View in 3D" onclick="view3d('${id}')">3D</button>
        <button class="remove-btn" title="Delete" aria-label="Delete ${esc(j.fileName)}" onclick="removeJob('${id}', true)">✕</button>
      </div>
    </li>`;
  }).join('') : `<li class="empty">${!showCompleted && view.jobs.some(j => j.status === 'Completed')
    ? 'Completed prints are hidden.' : 'No finished jobs yet.'}</li>`;
}

function fmtSeconds(sec) {
  if (sec == null) return '';
  const h = Math.floor(sec / 3600), m = Math.round((sec % 3600) / 60);
  return h ? `${h}h ${m}m` : `${Math.max(1, m)} min`;
}

// What the slicer said: "16 min · 3.1 g · ● PLA · 100 layers"
function jobFacts(j) {
  const m = j.metadata;
  if (!m) return '';
  const parts = [];
  if (m.estimatedSeconds != null) parts.push(esc(fmtSeconds(m.estimatedSeconds)));
  if (m.filamentGrams != null) parts.push(esc(m.filamentGrams.toFixed(1)) + ' g');
  if (m.filamentTypes?.length) {
    parts.push(m.filamentTypes.map((t, i) => {
      const c = m.filamentColours?.[i];
      const sw = c && /^#[0-9a-f]{3,8}$/i.test(c) ? `<span class="swatch" style="background:${c}"></span>` : '';
      return sw + esc(t);
    }).join(' '));
  }
  if (m.layerCount != null) parts.push(esc(m.layerCount) + ' layers');
  const start = window.startOptions?.describe(j, startDefaults);
  if (start) parts.push('Start: ' + esc(start));
  return parts.length ? `<div class="job-facts">${parts.join(' · ')}</div>` : '';
}

// The ACE slots button; a warning (wrong material, empty slot, too little filament left) shows on it (#58).
function aceButton(j, id) {
  const warnings = lastView?.aceWarnings?.[j.id] || [];
  const label = (j.slotMapping ? 'Slots ✓' : 'Slots') + (warnings.length ? ' ⚠' : '');
  const title = warnings.length ? warnings.join('\n') : 'ACE slots';
  return `<button class="release-btn${warnings.length ? ' warn' : ''}" title="${esc(title)}" onclick="aceMapping.open('${id}')">${esc(label)}</button>`;
}

// G-code that names its filaments can be mapped to ACE slots (#25).
function hasFilaments(j) {
  const m = j.metadata || {};
  return (m.filamentColours?.length || m.filamentTypes?.length || m.filamentMmPerFilament?.length) > 0;
}

// The G-code's own thumbnail, or one the server renders from the toolpath (#26); a placeholder if neither works.
// The print in 3D (#78), in the layer viewer.
function view3d(id) {
  const job = lastView?.jobs.find(item => item.id === id);
  if (job) window.layerViewer?.open(id, job.fileName, job.metadata?.filamentColours?.[0]);
}

function jobThumb(j) {
  return `<img class="job-thumb" loading="lazy" alt="View ${esc(j.fileName)} in 3D" title="View in 3D" onclick="view3d('${esc(j.id)}')" src="/api/queue/${encodeURIComponent(j.id)}/thumbnail"
    onerror="this.replaceWith(Object.assign(document.createElement('div'), { className: 'job-thumb none', textContent: '▦' }))">`;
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
    const res = await fetch('/api/queue');
    if (res.redirected || res.status === 401) { location.href = '/login'; return; }
    if (res.ok) render(await res.json());
  } catch (e) { /* keep last view; next poll retries */ }
}

let pendingCount = 0;
async function clearQueue() {
  const n = pendingCount;
  if (!n || !confirm(`Remove ${n} waiting job${n === 1 ? '' : 's'} (including jobs on hold) from the queue? A print that is already running is not affected.`)) return;
  const res = await fetch('/api/queue/clear', { method: 'POST' });
  if (!res.ok) { setMsg('Could not clear the queue.', 'err'); return; }
  const { removed } = await res.json();
  setMsg(`Removed ${removed} job${removed === 1 ? '' : 's'} from the queue.`, 'ok');
  refresh();
}

function setMsg(text, kind) {
  const el = document.getElementById('uploadMsg');
  el.textContent = text;
  el.className = 'msg' + (kind ? ' ' + kind : '');
}

async function uploadFiles(files) {
  const label = document.getElementById('uploadLabel');
  for (const file of files) {
    if (!/\.gcode(?:\.3mf)?$/i.test(file.name)) { setMsg(`${file.name}: only .gcode and .gcode.3mf files can be queued.`, 'err'); continue; }
    label.textContent = `Uploading ${file.name}…`;
    const form = new FormData();
    form.append('file', file);
    try {
      const res = await fetch('/api/queue', { method: 'POST', body: form });
      const body = await res.json().catch(() => null);
      if (res.ok) setMsg(`Added ${file.name}.`, 'ok');
      else setMsg(`${file.name}: ${body?.error || 'upload failed (' + res.status + ')'}`, 'err');
    } catch (e) {
      setMsg(`${file.name}: could not reach the server.`, 'err');
    }
  }
  label.textContent = 'Add G-code to queue';
  document.getElementById('fileInput').value = '';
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
    setMsg(body?.error || 'Could not release the job.', 'err');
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
  if (btn.textContent.includes('new') && !confirm('Replace the API key? Slicers using the old key stop working.')) return;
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
  if (btn.textContent.includes('new') && !confirm('Replace the API token? Home Assistant stops working until you update it.')) return;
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
