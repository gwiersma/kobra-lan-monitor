// Camera check of the build plate (#81) on the queue page: the latest picture and verdict next to
// "Plate is clear", and a stronger confirmation when the camera still sees something.
// The settings and the calibration are under Settings (plate-options.js).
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
      result?.message?.replace(/\.$/, ''),
      result?.changedPercent > 0 ? `${result.changedPercent}% of the plate area changed` : '',
      result?.checkedAt ? `checked ${new Date(result.checkedAt).toLocaleTimeString()}` : '',
      state.settings.autoConfirm ? 'continues automatically when empty' : '',
    ].filter(Boolean).join(', ');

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

  document.addEventListener('DOMContentLoaded', () => {
    $('plateImage').addEventListener('click', event => event.target.classList.toggle('big'));
  });
  load();
  setInterval(load, 5000);

  return { load, check, confirmText };
})();
