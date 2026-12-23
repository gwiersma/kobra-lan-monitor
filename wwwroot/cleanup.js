// Delete many files at once, for the Files and Queue pages.
// cleanup.open({ title, place, printer, items: [{ name, size, date, locked }], remove }) lets the user pick by age and
// calls remove(item) for each; that returns an error text or null. Resolves to { deleted, error }, or null when cancelled.
window.cleanup = (() => {
  document.body.insertAdjacentHTML('beforeend', `<dialog class="cleanup" id="cleanupDialog" aria-labelledby="cleanupTitle">
    <h2 id="cleanupTitle"></h2>
    <p class="sub" id="cleanupPlace"></p>
    <label class="cleanup-age">Select files
      <select id="cleanupAge">
        <option value="7">older than a week</option>
        <option value="30">older than a month</option>
        <option value="90">older than 3 months</option>
        <option value="0">all of them</option>
        <option value="none">one by one</option>
      </select>
    </label>
    <ul class="cleanup-list" id="cleanupList"></ul>
    <div class="msg" id="cleanupStatus" role="status"></div>
    <div class="cleanup-actions">
      <button type="button" class="secondary" id="cleanupClose" autofocus></button>
      <button type="button" class="secondary danger" id="cleanupDelete"></button>
    </div>
  </dialog>`);
  const $ = id => document.getElementById(id);
  const dialog = $('cleanupDialog');
  let busy = false;
  let options = null;
  let finish = null;

  const esc = text => String(text ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const count = n => `${n} ${n === 1 ? 'file' : 'files'}`;
  const totalSize = items => items.reduce((sum, item) => sum + (item.size ?? 0), 0);
  const formatDate = value => value ? new Date(value).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }) : '';

  function formatBytes(bytes) {
    if (bytes == null) return '';
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1024 ** 2) return `${(bytes / 1024).toFixed(1)} KB`;
    if (bytes < 1024 ** 3) return `${(bytes / 1024 ** 2).toFixed(1)} MB`;
    return `${(bytes / 1024 ** 3).toFixed(2)} GB`;
  }

  const ticked = () => [...$('cleanupList').querySelectorAll('input:checked')].map(box => box.item);

  function renderButtons() {
    const items = ticked();
    $('cleanupDelete').disabled = busy || !items.length;
    $('cleanupDelete').textContent = items.length ? `Delete ${count(items.length)} (${formatBytes(totalSize(items))})` : 'Nothing selected';
    $('cleanupClose').textContent = busy ? 'Stop' : 'Cancel';
    $('cleanupAge').disabled = busy;
  }

  function tickByAge() {
    const days = $('cleanupAge').value;
    for (const box of $('cleanupList').querySelectorAll('input:not(:disabled)')) {
      // A file without a date is only selected with "all of them": its age is not known.
      box.checked = days === '0' || (days !== 'none' && Date.now() - Date.parse(box.item.date) > days * 864e5);
    }
    renderButtons();
  }

  function done(result) {
    dialog.close();
    finish?.(result);
    finish = null;
  }

  async function deleteTicked() {
    const items = ticked();
    if (!items.length || !confirm(`Delete ${count(items.length)} from ${options.from}? This cannot be undone.`)) return;
    busy = true;
    renderButtons();
    const deleted = [];
    let error = null;
    for (const item of items) {
      if (!busy) break;
      $('cleanupStatus').textContent = `Deleting ${deleted.length + 1} of ${items.length}…`;
      error = await options.remove(item);
      if (error) break;
      deleted.push(item);
    }
    busy = false;
    done({ deleted, error });
  }

  function cancel() {
    if (busy) busy = false; else done(null);
  }

  $('cleanupAge').addEventListener('change', tickByAge);
  $('cleanupList').addEventListener('change', renderButtons);
  $('cleanupDelete').addEventListener('click', deleteTicked);
  $('cleanupClose').addEventListener('click', cancel);
  dialog.addEventListener('cancel', event => { event.preventDefault(); cancel(); });

  function open(settings) {
    options = settings;
    $('cleanupTitle').textContent = settings.title;
    $('cleanupPlace').textContent = settings.place;
    $('cleanupStatus').textContent = '';
    $('cleanupAge').value = '30';
    const age = item => Date.parse(item.date) || Infinity;
    $('cleanupList').replaceChildren(...[...settings.items].sort((a, b) => age(a) - age(b) || 0).map(item => {
      const row = document.createElement('li');
      row.innerHTML = `<label><input type="checkbox" ${item.locked ? 'disabled' : ''}><span>${esc(item.name)}
        <small>${esc([formatBytes(item.size), formatDate(item.date) || 'date unknown', item.locked].filter(Boolean).join(', '))}</small></span></label>`;
      row.querySelector('input').item = item;
      return row;
    }));
    tickByAge();
    dialog.showModal();
    return new Promise(resolve => { finish = resolve; });
  }

  // A bar of how storage is divided. parts: [{ label, size, tone }], tone 1-3 (strong to light), "other" or "free".
  // A part that is too small to see still gets a sliver. The legend has the numbers, so colour is never the only clue.
  function storageBar(box, parts) {
    const shown = parts.filter(part => part.size > 0);
    const html = `<div class="storage-bar" aria-hidden="true">${shown.map(part =>
      `<i data-tone="${part.tone}" style="flex-grow:${part.size}" title="${esc(`${part.label}: ${formatBytes(part.size)}`)}"></i>`).join('')}</div>
      <ul class="storage-legend">${shown.map(part => `<li><i data-tone="${part.tone}"></i>${esc(part.label)} <b>${formatBytes(part.size)}</b></li>`).join('')}</ul>`;
    if (box.shown !== html) box.innerHTML = box.shown = html;
  }

  return { open, count, formatBytes, storageBar };
})();
