// Camera check of the build plate (#81) on the queue page: the latest picture and verdict next to
// "Plate is clear", a stronger confirmation when the camera still sees something, and the settings.
window.plateCheck = (() => {
  let state = null;
  let shownImage = null;
  let zone = null;
  let drawingZone = false;
  const maxZonePoints = 16;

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
      result?.changedPercent > 0 ? `${result.changedPercent}% of the plate area changed` : '',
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
    zone = s.zone?.slice() ?? null;
    drawingZone = false;
    showSensitivity();
    showReference();
    renderZone();
    $('plateSettingsMsg').textContent = '';
    $('plateSettings').showModal();
  }

  function showReference() {
    const ref = $('plateReferenceImage');
    const src = state?.hasReference ? `/api/plate/reference.jpg?t=${Date.parse(state.referenceAt)}` : null;
    if (ref.getAttribute('src') !== src) {
      $('plateZoneImage').hidden = true;
      $('plateDrawZone').disabled = true;
      if (src) ref.src = src;
      else ref.removeAttribute('src');
    }
    $('plateReferenceText').textContent = state?.hasReference
      ? `Empty plate, taken ${new Date(state.referenceAt).toLocaleString()}`
      : 'Take a reference picture of the empty plate to draw a detection zone.';
  }

  function rectangle() {
    const fields = $('plateSettingsForm').elements;
    const [left, right, top, bottom] = ['left', 'right', 'top', 'bottom'].map(side => Number(fields[side].value) / 100);
    return [{ x: left, y: top }, { x: right, y: top }, { x: right, y: bottom }, { x: left, y: bottom }];
  }

  function renderZone() {
    $('plateRectangle').hidden = zone !== null;
    $('plateDrawZone').textContent = zone === null ? 'Draw zone' : 'Redraw zone';
    $('plateUndoPoint').hidden = !drawingZone;
    $('plateUndoPoint').disabled = !zone?.length;
    $('plateUseRectangle').hidden = zone === null;
    $('plateZoneHint').textContent = drawingZone
      ? 'Tap along the plate edge in order. Add at least 3 corners, then save.'
      : '';
    const canvas = $('plateZoneCanvas');
    canvas.classList.toggle('drawing', drawingZone);
    const ctx = canvas.getContext('2d');
    const { width, height } = canvas;
    ctx.clearRect(0, 0, width, height);
    const points = zone ?? rectangle();
    if (!points.length) return;

    const outline = new Path2D();
    outline.moveTo(points[0].x * width, points[0].y * height);
    for (const point of points.slice(1)) outline.lineTo(point.x * width, point.y * height);
    if (points.length >= 3) {
      outline.closePath();
      const shade = new Path2D();
      shade.rect(0, 0, width, height);
      shade.addPath(outline);
      ctx.fillStyle = 'rgba(0, 0, 0, 0.48)';
      ctx.fill(shade, 'evenodd');
    }
    ctx.lineWidth = 3;
    ctx.strokeStyle = '#50e6cf';
    ctx.stroke(outline);
    if (zone !== null) {
      ctx.fillStyle = '#50e6cf';
      for (const point of points) {
        ctx.beginPath();
        ctx.arc(point.x * width, point.y * height, 5, 0, 2 * Math.PI);
        ctx.fill();
      }
    }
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
      zone,
    };
    const res = await fetch('/api/plate/settings', {
      method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body),
    });
    if (!res.ok) {
      const error = await res.json().catch(() => null);
      $('plateSettingsMsg').textContent = error?.error ?? 'Could not save the settings.';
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
    if (res.ok) showReference();
  }

  document.addEventListener('DOMContentLoaded', () => {
    $('plateSettingsForm').elements.sensitivity.addEventListener('input', showSensitivity);
    $('plateImage').addEventListener('click', event => event.target.classList.toggle('big'));
    $('plateRectangle').addEventListener('input', renderZone);
    $('plateReferenceImage').addEventListener('load', () => {
      $('plateZoneImage').hidden = false;
      $('plateDrawZone').disabled = false;
    });
    $('plateReferenceImage').addEventListener('error', () => {
      $('plateZoneImage').hidden = true;
      $('plateDrawZone').disabled = true;
      $('plateReferenceText').textContent = 'The reference picture could not be loaded.';
    });
    $('plateDrawZone').addEventListener('click', () => {
      zone = [];
      drawingZone = true;
      renderZone();
    });
    $('plateUndoPoint').addEventListener('click', () => {
      zone.pop();
      renderZone();
    });
    $('plateUseRectangle').addEventListener('click', () => {
      zone = null;
      drawingZone = false;
      renderZone();
    });
    $('plateZoneCanvas').addEventListener('click', event => {
      if (!drawingZone || zone.length >= maxZonePoints) return;
      const bounds = event.currentTarget.getBoundingClientRect();
      zone.push({ x: (event.clientX - bounds.left) / bounds.width, y: (event.clientY - bounds.top) / bounds.height });
      renderZone();
    });
  });
  load();
  setInterval(load, 5000);

  return { load, check, confirmText, openSettings, saveSettings, retakeReference };
})();
