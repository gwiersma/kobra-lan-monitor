// Files page script: the files on the printer's local storage or USB drive.
(() => {
  const $ = id => document.getElementById(id);
  const icon = shape => `<svg viewBox="0 0 24 24" aria-hidden="true">${shape}</svg>`;
  const FOLDER = icon('<path d="M3 7a2 2 0 0 1 2-2h4l2 2.5h8a2 2 0 0 1 2 2V17a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/>');
  const FILE = icon('<path d="M6 3h8l4 4v14H6zM14 3v4h4"/>');

  let target = 'local';
  let path = '/';
  let files = [];
  let selected = null;
  let sort = { key: 'date', descending: true };
  let listSession = 0;
  let status = null;
  let wasConnected = null;
  let printerName = '';
  let printerId = null;
  let working = false;
  const previews = new Map();
  const NO_PREVIEW = 'The printer has no picture of this file. It only keeps one for .gcode.3mf files.';

  const esc = text => String(text ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  // The printer can put a date and time before the name: "20261207-185751-Part.gcode" for the queue's "Part.gcode".
  const isJobFile = (name, jobName) => name === jobName || /^\d{8}-\d{6}-$/.test(name.slice(0, -jobName.length)) && name.endsWith(jobName);
  const joinPath = (base, name) => base === '/' ? name : `${base}/${name}`;
  const formatDate = value => value ? new Date(value).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }) : '';

  function formatBytes(bytes) {
    if (bytes == null) return '';
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
    if (bytes < 1024 ** 3) return `${(bytes / 1024 ** 2).toFixed(1)} MB`;
    return `${(bytes / 1024 ** 3).toFixed(2)} GB`;
  }

  function message(id, text, kind = '') {
    $(id).textContent = text;
    $(id).className = 'msg ' + kind;
  }

  async function failure(response, fallback) {
    if (response.status === 503) return 'No live connection to printer.';
    return (await response.json().catch(() => null))?.error || fallback;
  }

  // --- The list ---
  function showListStatus(title, detail = '', retry = false) {
    const box = $('fileListStatus');
    box.hidden = !title;
    box.innerHTML = title ? `<strong>${esc(title)}</strong>${esc(detail)}` : '';
    if (!retry) return;
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'secondary';
    button.textContent = 'Try again';
    button.addEventListener('click', () => loadFiles());
    box.append(document.createElement('br'), button);
  }

  async function loadFiles(selectName = null) {
    const session = ++listSession;
    files = [];
    select(null);
    renderBreadcrumb();
    $('fileTable').hidden = true;
    $('usage').hidden = true;
    showListStatus('Loading…');
    try {
      const res = await fetch(`/api/files?target=${target}&path=${encodeURIComponent(path)}`, { cache: 'no-store' });
      if (session !== listSession) return;
      if (res.redirected || res.status === 401) { location.href = '/login'; return; }
      if (!res.ok) {
        if (res.status === 503) showListStatus('No live connection to printer', 'Check that the printer is on and in LAN mode.', true);
        else showListStatus('Failed to load files', 'The printer did not give a usable answer.', true);
        return;
      }
      const loaded = await res.json();
      if (session !== listSession) return;
      files = loaded;
      if (!files.length) {
        showListStatus(path !== '/' ? 'This folder is empty' : target === 'usb' ? 'No USB drive or no files found' : 'No files found',
          path !== '/' ? '' : target === 'usb' ? 'Put a USB drive in the printer, then refresh.' : 'Upload a file to see it here.');
        return;
      }
      showListStatus('');
      $('fileTable').hidden = false;
      renderList();
      renderUsage();
      const uploaded = selectName && files.find(f => !f.isDirectory && f.fileName === selectName);
      if (uploaded) select(uploaded, false);
    } catch {
      if (session === listSession) showListStatus('Could not reach server', '', true);
    }
  }

  function sorted() {
    const value = { name: f => f.fileName, size: f => f.sizeBytes ?? -1, date: f => Date.parse(f.modifiedAt) || 0 }[sort.key];
    const byName = (a, b) => a.fileName.localeCompare(b.fileName, undefined, { numeric: true });
    return [...files].sort((a, b) => {
      if (a.isDirectory !== b.isDirectory) return a.isDirectory ? -1 : 1;
      if (a.isDirectory && sort.key !== 'name') return byName(a, b);
      const order = sort.key === 'name' ? byName(a, b) : value(a) - value(b);
      return (sort.descending ? -order : order) || byName(a, b);
    });
  }

  function renderList() {
    for (const th of document.querySelectorAll('[data-sort]')) {
      if (th.dataset.sort === sort.key) th.setAttribute('aria-sort', sort.descending ? 'descending' : 'ascending');
      else th.removeAttribute('aria-sort');
    }
    $('fileList').replaceChildren(...sorted().map(f => {
      const row = document.createElement('tr');
      row.className = f.isDirectory ? 'dir' : '';
      const size = f.isDirectory ? '' : formatBytes(f.sizeBytes);
      const date = f.isDirectory ? '' : formatDate(f.modifiedAt);
      row.innerHTML = `<td><button type="button" class="file-name">${f.isDirectory ? FOLDER : FILE}
        <span>${esc(f.fileName)}<small>${esc([size, date].filter(Boolean).join(', '))}</small></span></button></td>
        <td>${esc(size)}</td><td>${esc(date)}</td>`;
      // The button inside the row gives keyboard access; its click also lands here.
      row.addEventListener('click', () => f.isDirectory ? openFolder(f) : select(f));
      row.file = f;
      return row;
    }));
    markRows();
  }

  function isPrinting(f) {
    return target === 'local' && ['printing', 'paused'].includes(status?.state) && status.filename === f.fileName;
  }

  function markRows() {
    for (const row of $('fileList').rows) {
      const current = row.file === selected;
      row.classList.toggle('selected', current);
      const button = row.querySelector('.file-name');
      if (!row.file.isDirectory) button.setAttribute('aria-pressed', current);
      const badge = button.querySelector('.badge');
      if (isPrinting(row.file) && !badge) button.insertAdjacentHTML('beforeend', '<span class="badge printing">Printing</span>');
      else if (!isPrinting(row.file)) badge?.remove();
    }
  }

  function switchFileTarget(next) {
    target = next;
    path = '/';
    for (const [id, name] of [['tabLocal', 'local'], ['tabUsb', 'usb']]) {
      $(id).classList.toggle('active', name === next);
      $(id).setAttribute('aria-pressed', name === next);
    }
  }

  function openFolder(f) {
    path = joinPath(path, f.fileName);
    loadFiles();
  }

  function renderBreadcrumb() {
    const box = $('fileBreadcrumb');
    box.hidden = path === '/';
    if (box.hidden) return;
    const segments = path.split('/').filter(Boolean);
    box.replaceChildren(...[target === 'usb' ? 'USB' : 'Local', ...segments].flatMap((name, i) => {
      const last = i === segments.length;
      const part = document.createElement(last ? 'span' : 'button');
      part.textContent = name;
      if (last) { part.setAttribute('aria-current', 'location'); return [part]; }
      part.type = 'button';
      part.addEventListener('click', () => {
        path = i === 0 ? '/' : '/' + segments.slice(0, i).join('/');
        loadFiles();
      });
      return [part, '/'];
    }));
  }

  // --- The selected file: a pane beside the list, or a dialog on a small screen ---
  const wide = matchMedia('(min-width: 1101px)');
  const dialog = $('previewDialog');

  function placeDetail(open) {
    const detail = $('fileDetail');
    if (wide.matches) {
      $('filePane').append(detail);
      if (dialog.open) dialog.close();
    } else {
      $('dialogHost').append(detail);
      if (open && selected && !dialog.open) dialog.showModal();
      if (!selected && dialog.open) dialog.close();
    }
  }

  function select(f, open = true) {
    selected = f;
    $('fileDetail').hidden = !f;
    $('paneEmpty').hidden = Boolean(f);
    markRows();
    placeDetail(open);
    if (!f) return;
    $('detailName').textContent = f.fileName;
    $('detailSize').textContent = formatBytes(f.sizeBytes) || 'Unknown';
    $('detailDate').textContent = formatDate(f.modifiedAt) || 'Unknown';
    message('fileActionStatus', '');
    renderActions();
    previewFile(f);
    find3d(f);
  }

  // The printer does not hand its files back, but the app keeps the G-code of what the queue printed.
  // The size has to fit too: a file with the same name can come from elsewhere. The copy on the printer
  // is a little larger when the app added a preview picture to it.
  let model = null;

  // Without a picture from the printer, the queue's own picture of that print.
  function queuePicture() {
    if (!model || !$('previewImg').hidden || !$('previewText').textContent || $('previewText').textContent === 'Loading preview…') return;
    const shown = model;
    const picture = new Image();
    picture.onload = () => { if (model === shown) showPreview(picture.src); };
    picture.src = `/api/queue/${encodeURIComponent(model.id)}/thumbnail`;
  }

  async function find3d(f) {
    model = null;
    $('view3d').hidden = $('no3dNote').hidden = true;
    let jobs;
    try {
      const res = await fetch('/api/queue', { cache: 'no-store' });
      if (!res.ok) return;
      jobs = (await res.json()).jobs;
    } catch { return; }
    if (f !== selected) return;
    const fits = job => f.sizeBytes == null || (f.sizeBytes >= job.sizeBytes && f.sizeBytes - job.sizeBytes < 1024 * 1024);
    model = target === 'local' && path === '/'
      ? jobs.filter(job => isJobFile(f.fileName, job.fileName) && job.startedAt && fits(job))
        .sort((a, b) => Date.parse(b.startedAt) - Date.parse(a.startedAt))[0] ?? null
      : null;
    $('view3d').hidden = !model;
    $('no3dNote').hidden = Boolean(model);
    queuePicture();
  }

  function renderActions() {
    if (!selected) return;
    const connected = status?.connectionStatus === 'connected';
    const busy = ['printing', 'paused'].includes(status?.state);
    // Without a known status the server decides.
    const note = target === 'usb' ? 'The app can’t start a print from USB. Start it on the printer’s own screen.' : status && !connected ? 'The printer is not connected.'
      : isPrinting(selected) ? 'This file is being printed now.'
      : busy ? 'Another print is running. This one can start after it.' : '';
    $('printFile').disabled = working || Boolean(note);
    $('deleteFile').disabled = working || Boolean(status && !connected) || isPrinting(selected);
    $('actionNote').hidden = !note;
    $('actionNote').textContent = note;
  }

  function showPreview(src, text = '') {
    const img = $('previewImg');
    img.hidden = !src;
    if (src) img.src = src;
    else img.removeAttribute('src');
    $('previewText').textContent = text;
  }

  async function previewFile(f) {
    const key = [printerId, target, path, f.fileName, f.sizeBytes, f.modifiedAt].join('|');
    if (previews.has(key)) { showPreview(previews.get(key)); return; }
    showPreview(null, 'Loading preview…');
    let src = null;
    let text = '';
    try {
      const res = await fetch(`/api/files/thumbnail?target=${target}&fileName=${encodeURIComponent(f.fileName)}`, { cache: 'no-store' });
      const data = res.ok ? await res.json() : null;
      if (data?.thumbnailBase64) {
        src = `data:image/png;base64,${data.thumbnailBase64}`;
        previews.set(key, src);
      } else text = res.status === 503 ? 'No live connection to printer.' : /\.3mf$/i.test(f.fileName) ? 'No preview available for this file.' : NO_PREVIEW;
    } catch {
      text = 'Could not reach server.';
    }
    if (f !== selected) return;
    showPreview(src, text);
    queuePicture();
  }

  async function act(url, body, fallback) {
    working = true;
    renderActions();
    message('fileActionStatus', '');
    try {
      const res = await fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
      return res.ok ? null : await failure(res, fallback);
    } catch {
      return 'Could not reach server.';
    } finally {
      working = false;
      renderActions();
    }
  }

  async function startPrint(f) {
    if (!confirm(`Start printing "${f.fileName}" now?`)) return;
    const error = await act('/api/print/start', { fileName: f.fileName, path, target }, 'Failed to start print.');
    if (f === selected) message('fileActionStatus', error || 'Sent to the printer. Follow it on the Print page.', error ? 'err' : 'ok');
    else if (error) alert(error);
    pollStatus();
  }

  async function deleteFile(f) {
    if (!confirm(`Delete "${f.fileName}" from the printer? This cannot be undone.`)) return;
    const session = listSession;
    const error = await act('/api/files/delete', { target, path, fileName: f.fileName }, 'Delete failed.');
    if (error) {
      if (f === selected) message('fileActionStatus', error, 'err');
      else alert(error);
    } else if (session === listSession) loadFiles();
  }

  // --- Clean up: many files of the shown folder at once ---
  const cleanup = $('cleanupDialog');
  let cleaning = false;
  const count = n => `${n} ${n === 1 ? 'file' : 'files'}`;
  const totalSize = list => list.reduce((sum, f) => sum + (f.sizeBytes ?? 0), 0);

  function renderUsage() {
    const own = files.filter(f => !f.isDirectory);
    $('usage').hidden = !own.length;
    $('usageText').textContent = `${count(own.length)}, ${formatBytes(totalSize(own))}${path === '/' ? '' : ' in this folder'}`;
  }

  const ticked = () => [...$('cleanupList').querySelectorAll('input:checked')].map(box => box.file);

  function renderCleanupButton() {
    const list = ticked();
    $('cleanupDelete').disabled = cleaning || !list.length;
    $('cleanupDelete').textContent = list.length ? `Delete ${count(list.length)} (${formatBytes(totalSize(list))})` : 'Nothing selected';
    $('cleanupClose').textContent = cleaning ? 'Stop' : 'Cancel';
    $('cleanupAge').disabled = cleaning;
  }

  function tickByAge() {
    const days = $('cleanupAge').value;
    for (const box of $('cleanupList').querySelectorAll('input:not(:disabled)')) {
      const made = Date.parse(box.file.modifiedAt);
      // A file without a date is only selected with "all of them": its age is not known.
      box.checked = days === '0' || (days !== 'none' && Date.now() - made > days * 864e5);
    }
    renderCleanupButton();
  }

  async function openCleanup() {
    const session = listSession;
    // What the queue is sending or printing stays, and so does the print the printer has loaded.
    const inUse = [];
    if (target === 'local') {
      if (status?.filename) inUse.push(status.filename);
      try {
        const res = await fetch('/api/queue', { cache: 'no-store' });
        if (!res.ok) throw new Error();
        for (const job of (await res.json()).jobs)
          if (['Uploading', 'Starting', 'Printing'].includes(job.status)) inUse.push(job.fileName);
      } catch {
        alert('Could not check which files the queue is using. Try again.');
        return;
      }
    }
    if (session !== listSession) return;
    $('cleanupPlace').textContent = `${target === 'usb' ? 'USB drive' : 'Local storage'} of ${printerName || 'the printer'}${path === '/' ? '' : `, folder ${path}`}. Folders are left alone.`;
    const oldestFirst = files.filter(f => !f.isDirectory).sort((a, b) => (Date.parse(a.modifiedAt) || Infinity) - (Date.parse(b.modifiedAt) || Infinity) || 0);
    $('cleanupList').replaceChildren(...oldestFirst.map(f => {
      const item = document.createElement('li');
      const used = inUse.some(name => isJobFile(f.fileName, name));
      item.innerHTML = `<label><input type="checkbox" ${used ? 'disabled' : ''}><span>${esc(f.fileName)}
        <small>${esc([formatBytes(f.sizeBytes), formatDate(f.modifiedAt) || 'date unknown', used ? 'current print, stays' : ''].filter(Boolean).join(', '))}</small></span></label>`;
      item.querySelector('input').file = f;
      return item;
    }));
    message('cleanupStatus', '');
    tickByAge();
    cleanup.showModal();
  }

  async function deleteTicked() {
    const list = ticked();
    const place = { target, path };
    if (!list.length || !confirm(`Delete ${count(list.length)} from the printer? This cannot be undone.`)) return;
    cleaning = true;
    renderCleanupButton();
    let done = 0, error = null;
    for (const f of list) {
      if (!cleaning) break;
      message('cleanupStatus', `Deleting ${done + 1} of ${list.length}…`);
      error = await act('/api/files/delete', { ...place, fileName: f.fileName }, `Could not delete ${f.fileName}.`);
      if (error) break;
      done++;
    }
    cleaning = false;
    cleanup.close();
    if (place.target === target && place.path === path) await loadFiles();
    // The printer does not say whether a delete worked, so the new list decides.
    const left = place.target === target && place.path === path ? list.slice(0, done).filter(f => files.some(now => now.fileName === f.fileName)).length : 0;
    const text = [`Deleted ${count(done - left)}.`, left ? `The printer kept ${count(left)}.` : '', error ?? ''].filter(Boolean).join(' ');
    message('uploadStatus', text, error || left ? 'err' : 'ok');
  }

  // --- Upload ---
  let uploading = false;
  let uploadTimer;
  async function uploadFiles(list) {
    if (!list.length || uploading) return;
    uploading = true;
    clearTimeout(uploadTimer);
    const failed = [], added = [];
    for (const file of list) {
      if (!/\.(gcode|3mf|gco|gc)$/i.test(file.name)) { failed.push(`${file.name}: choose a G-code or 3MF file.`); continue; }
      message('uploadStatus', `Uploading ${file.name}…`);
      const form = new FormData();
      form.append('file', file);
      try {
        const res = await fetch('/api/files/upload', { method: 'POST', body: form });
        if (res.ok) added.push(file.name);
        else failed.push(`${file.name}: ${await failure(res, `Upload failed (${res.status}).`)}`);
      } catch {
        failed.push(`${file.name}: Could not reach server.`);
      }
    }
    uploading = false;
    $('uploadInput').value = '';
    message('uploadStatus', [...failed, added.length ? `Uploaded ${added.join(', ')}.` : ''].filter(Boolean).join('\n'), failed.length ? 'err' : 'ok');
    if (!failed.length) uploadTimer = setTimeout(() => message('uploadStatus', ''), 8000);
    if (added.length) {
      // Uploads land in the root of the local storage, so show that.
      switchFileTarget('local');
      loadFiles(added.at(-1));
    }
  }

  let dragDepth = 0;
  const drop = $('dropZone');
  const hasFiles = event => event.dataTransfer?.types.includes('Files');
  document.addEventListener('dragenter', event => { if (hasFiles(event)) { dragDepth++; drop.classList.add('over'); } });
  document.addEventListener('dragleave', event => { if (hasFiles(event) && --dragDepth <= 0) { dragDepth = 0; drop.classList.remove('over'); } });
  document.addEventListener('dragover', event => { if (hasFiles(event)) event.preventDefault(); });
  document.addEventListener('drop', event => {
    if (!hasFiles(event)) return;
    event.preventDefault();
    dragDepth = 0;
    drop.classList.remove('over');
    uploadFiles([...event.dataTransfer.files]);
  });

  // --- The printer itself ---
  async function loadPrinterName() {
    try {
      const res = await fetch('/api/printers', { cache: 'no-store' });
      const active = res.ok ? (await res.json()).find(p => p.active) : null;
      const changed = printerId !== null && active?.id !== printerId;
      printerId = active?.id ?? null;
      printerName = active?.name ?? '';
      return changed;
    } catch {
      return false;
    }
  }

  async function pollStatus() {
    try {
      const res = await fetch('/api/status', { cache: 'no-store' });
      status = res.ok ? await res.json() : null;
    } catch {
      status = null;
    }
    // Another tab can switch to another printer.
    const switched = await loadPrinterName();
    const connected = status ? status.connectionStatus === 'connected' : null;
    $('offlineNote').hidden = connected !== false;
    $('printerLine').textContent = `On ${printerName || 'the printer'}${connected ? `, ${status.stateLabel || 'connected'}` : connected === false ? ', not connected' : ''}`;
    if (switched) switchFileTarget('local');
    if (switched || (connected && wasConnected === false)) loadFiles();
    if (connected !== null) wasConnected = connected;
    markRows();
    renderActions();
  }

  $('tabLocal').addEventListener('click', () => { switchFileTarget('local'); loadFiles(); });
  $('tabUsb').addEventListener('click', () => { switchFileTarget('usb'); loadFiles(); });
  $('refreshFiles').addEventListener('click', () => loadFiles());
  $('uploadInput').addEventListener('change', event => uploadFiles([...event.target.files]));
  $('printFile').addEventListener('click', () => { if (selected) startPrint(selected); });
  $('deleteFile').addEventListener('click', () => { if (selected) deleteFile(selected); });
  $('openCleanup').addEventListener('click', openCleanup);
  $('cleanupAge').addEventListener('change', tickByAge);
  $('cleanupList').addEventListener('change', renderCleanupButton);
  $('cleanupDelete').addEventListener('click', deleteTicked);
  $('cleanupClose').addEventListener('click', () => { if (cleaning) cleaning = false; else cleanup.close(); });
  cleanup.addEventListener('cancel', event => { if (cleaning) { event.preventDefault(); cleaning = false; } });
  $('view3d').addEventListener('click', () => { if (model) window.layerViewer.open(model.id, model.fileName, model.metadata?.filamentColours?.[0]); });
  $('closePreview').addEventListener('click', () => dialog.close());
  dialog.addEventListener('click', event => { if (event.target === dialog) dialog.close(); });
  dialog.addEventListener('close', () => { if (!wide.matches && selected) select(null); });
  wide.addEventListener('change', () => placeDetail(true));
  for (const th of document.querySelectorAll('[data-sort]')) {
    th.querySelector('button').addEventListener('click', () => {
      const key = th.dataset.sort;
      sort = { key, descending: sort.key === key ? !sort.descending : key !== 'name' };
      renderList();
    });
  }

  loadFiles();
  pollStatus();
  setInterval(pollStatus, 5000);
})();
