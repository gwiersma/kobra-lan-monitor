// Camera check of the build plate (#81) on the queue page: the latest picture and verdict next to
// "Plate is clear", a stronger confirmation when the camera still sees something, and the settings.
window.plateCheck = (() => {
  let state = null;
  let shownImage = null;

  const $ = id => document.getElementById(id);

  async function load() {
    try {
      const res = await fetch('/api/plate', { cache: 'no-store' });
      state = res.ok ? await res.json() : null;
    } catch {
      state = null;
    }
    render();
    return state;
  }

  function render() {
    const box = $('plateCamera');
    const plateCard = $('plateCard');
    // Only while the queue waits for the plate, and only when the check is on.
    const waiting = plateCard && !plateCard.classList.contains('clear') && !$('plateBtn').disabled;
    box.hidden = !state?.enabled || !waiting;
    if (box.hidden) return;

    const result = state.result;
    const verdict = $('plateVerdict');
    verdict.className = 'plate-verdict ' + (result?.status ?? '');
    verdict.textContent = !result ? 'Not checked yet'
      : result.status === 'object' ? 'The camera still sees something on the plate'
      : result.status === 'empty' ? 'The camera sees an empty plate'
      : 'The camera could not check the plate';
    $('plateDetail').textContent = [
      result?.message,
      result?.changedPercent != null ? `${result.changedPercent}% of the plate changed (object from ${state.thresholdPercent}%)` : '',
      result?.checkedAt ? `checked ${new Date(result.checkedAt).toLocaleTimeString()}` : '',
      state.settings.autoConfirm ? 'continues automatically when empty' : '',
    ].filter(Boolean).join(' · ');

    const img = $('plateImage');
    const src = result && result.status !== 'unknown' ? `/api/plate/current.jpg?t=${Date.parse(result.checkedAt)}` : null;
    img.hidden = !src;
    if (src && shownImage !== src) {
      shownImage = src;
      img.src = src;
    }
  }

  async function check() {
    const btn = $('plateCheckBtn');
    btn.disabled = true;
    btn.textContent = 'Checking…';
    try {
      await fetch('/api/plate/check', { method: 'POST' });
    } finally {
      btn.disabled = false;
      btn.textContent = 'Check again';
      await load();
    }
  }

  async function confirmText() {
    await load();
    return state?.result?.status === 'object'
      ? 'The camera still sees something on the build plate. Is it really empty and ready for the next print?'
      : 'Is the build plate empty and ready for the next print?';
  }

  function openSettings() {
    const form = $('plateSettingsForm');
    const s = state?.settings ?? {};
    form.elements.enabled.checked = state?.enabled ?? true;
    form.elements.autoConfirm.checked = !!s.autoConfirm;
    form.elements.sensitivity.value = s.sensitivity ?? 5;
    for (const side of ['left', 'right', 'top', 'bottom'])
      form.elements[side].value = Math.round((s[side] ?? 0) * 100);
    showSensitivity();
    const ref = $('plateReferenceImage');
    if (state?.hasReference) ref.src = `/api/plate/reference.jpg?t=${Date.parse(state.referenceAt)}`;
    else ref.removeAttribute('src');
    $('plateReferenceText').textContent = state?.hasReference
      ? `Empty plate, taken ${new Date(state.referenceAt).toLocaleString()}`
      : 'No picture of the empty plate yet: it is taken when you next confirm the plate is clear.';
    $('plateSettingsMsg').textContent = '';
    $('plateSettings').showModal();
  }

  function showSensitivity() {
    $('plateSensitivityValue').textContent = $('plateSettingsForm').elements.sensitivity.value;
  }

  async function saveSettings() {
    const form = $('plateSettingsForm');
    const body = {
      enabled: form.elements.enabled.checked,
      autoConfirm: form.elements.autoConfirm.checked,
      sensitivity: Number(form.elements.sensitivity.value),
      left: Number(form.elements.left.value) / 100,
      right: Number(form.elements.right.value) / 100,
      top: Number(form.elements.top.value) / 100,
      bottom: Number(form.elements.bottom.value) / 100,
    };
    const res = await fetch('/api/plate/settings', {
      method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body),
    });
    if (!res.ok) {
      $('plateSettingsMsg').textContent = 'Could not save the settings.';
      return;
    }
    $('plateSettings').close();
    await load();
  }

  async function retakeReference() {
    const msg = $('plateSettingsMsg');
    msg.textContent = 'Taking a picture…';
    const res = await fetch('/api/plate/reference', { method: 'POST' });
    const body = await res.json().catch(() => null);
    msg.textContent = res.ok ? 'New picture of the empty plate saved.' : (body?.error || 'The camera gave no picture.');
    await load();
    if (res.ok) openSettings();
  }

  document.addEventListener('DOMContentLoaded', () => {
    $('plateSettingsForm').elements.sensitivity.addEventListener('input', showSensitivity);
    $('plateImage').addEventListener('click', event => event.target.classList.toggle('big'));
  });
  load();
  setInterval(load, 5000);

  return { load, check, confirmText, openSettings, saveSettings, retakeReference };
})();
