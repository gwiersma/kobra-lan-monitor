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
    const wasCalibrating = !!state?.calibration?.running;
    try {
      const res = await fetch('/api/plate', { cache: 'no-store' });
      state = res.ok ? await res.json() : null;
    } catch {
      state = null;
    }
    render();
    if ($('plateSettings').open) {
      // A finished calibration resets the zone on the server; show that instead of saving the old one over it.
      if (wasCalibrating && state && !state.calibration?.running && !state.calibration?.error) {
        applyZone(state.settings);
        $('plateZoneHeight').value = 0;
        $('plateSettingsMsg').textContent = 'Calibration done. The detection zone is now the whole picture: draw it on the overlay so it covers the plate at every height, then save.';
      }
      renderCalibration();
      if (!drawingZone) showReference();
    }
    return state;
  }

  function renderCalibration() {
    const calibration = state?.calibration;
    const info = state?.calibrated;
    const running = !!calibration?.running;
    $('plateCalibrate').disabled = running;
    $('plateCalibrateStop').hidden = !running;
    const lines = [];
    if (running) {
      lines.push(`Calibrating: ${calibration.phase ?? ''}`
        + (calibration.z != null ? ` · Z ${calibration.z.toFixed(1)} mm` : '')
        + ` · ${calibration.pictures} pictures. Do not touch the printer.`);
    } else {
      if (calibration?.error) lines.push(calibration.error);
      lines.push(info
        ? `Calibrated ${new Date(info.calibratedAt).toLocaleString()}: Z ${info.minZ.toFixed(1)} to ${info.maxZ.toFixed(1)} mm, ${info.count} pictures. Moved the camera? Calibrate again.`
        : 'Not calibrated: the check only works at heights where you confirmed the plate clear before. Calibrate once to have a picture of the empty plate at every height.');
      if (calibration?.note) lines.push(calibration.note);
    }
    const text = $('plateCalibrationText');
    text.textContent = lines.join(' ');
    text.classList.toggle('warn', !running && !!(calibration?.error || calibration?.note));
  }

  function applyZone(settings) {
    const form = $('plateSettingsForm');
    for (const side of ['left', 'right', 'top', 'bottom'])
      form.elements[side].value = Math.round((settings?.[side] ?? 0) * 100);
    zone = settings?.zone?.slice() ?? null;
    drawingZone = false;
    renderZone();
  }

  // The pictures to draw the zone on: the overlay of all heights (or the last reference), then each height.
  function zonePictures() {
    const pictures = [];
    if (state?.hasOverlay)
      pictures.push({ src: `/api/plate/calibration.jpg?t=${Date.parse(state.calibrated?.calibratedAt) || 0}`,
        text: 'Overlay of the plate at its highest and lowest position' });
    else if (state?.hasReference)
      pictures.push({ src: `/api/plate/reference.jpg?t=${Date.parse(state.referenceAt)}`,
        text: `Empty plate, taken ${new Date(state.referenceAt).toLocaleString()}` });
    for (const z of state?.heights ?? [])
      pictures.push({ src: `/api/plate/heights/${Math.round(z * 10)}.jpg`, text: `Empty plate at Z ${z.toFixed(1)} mm` });
    return pictures;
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
    applyZone(s);
    $('plateZoneHeight').value = 0;
    showSensitivity();
    showReference();
    renderCalibration();
    $('plateSettingsMsg').textContent = '';
    $('plateSettings').showModal();
  }

  function showReference() {
    const pictures = zonePictures();
    const slider = $('plateZoneHeight');
    slider.max = Math.max(0, pictures.length - 1);
    if (Number(slider.value) > pictures.length - 1) slider.value = 0;
    $('plateZoneHeightLabel').hidden = pictures.length < 2;
    const picture = pictures[Number(slider.value)];
    $('plateZoneHeightText').textContent = picture?.text ?? '';
    const ref = $('plateReferenceImage');
    const src = picture?.src ?? null;
    if (ref.getAttribute('src') !== src) {
      $('plateZoneImage').hidden = true;
      $('plateDrawZone').disabled = true;
      if (src) ref.src = src;
      else ref.removeAttribute('src');
    }
    $('plateReferenceText').textContent = !src
      ? 'Calibrate the camera or take a reference picture of the empty plate to draw a detection zone.'
      : state?.calibrated
        ? 'Draw the zone on the overlay so it covers the plate at its highest and its lowest position, then slide through the heights to check it.'
        : 'The plate is elsewhere in the picture at other heights. Calibrate the camera to draw a zone that fits every height.';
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

  async function startCalibration() {
    const button = $('plateCalibrateStart');
    button.disabled = true;
    $('plateCalibrateMsg').textContent = 'Starting…';
    const res = await fetch('/api/plate/calibrate', { method: 'POST' }).catch(() => null);
    const body = await res?.json().catch(() => null);
    if (res?.ok) {
      $('plateCalibrateDialog').close();
      await load();
      return;
    }
    $('plateCalibrateMsg').textContent = body?.error || 'Could not start the calibration.';
    button.disabled = !$('plateCalibrateConfirm').checked;
  }

  document.addEventListener('DOMContentLoaded', () => {
    $('plateSettingsForm').elements.sensitivity.addEventListener('input', showSensitivity);
    $('plateZoneHeight').addEventListener('input', showReference);
    $('plateCalibrate').addEventListener('click', () => {
      $('plateCalibrateConfirm').checked = false;
      $('plateCalibrateStart').disabled = true;
      $('plateCalibrateMsg').textContent = '';
      $('plateCalibrateDialog').showModal();
    });
    $('plateCalibrateConfirm').addEventListener('change', event => {
      $('plateCalibrateStart').disabled = !event.target.checked;
    });
    $('plateCalibrateStart').addEventListener('click', startCalibration);
    $('plateCalibrateStop').addEventListener('click', async () => {
      $('plateCalibrateStop').disabled = true;
      await fetch('/api/plate/calibrate/cancel', { method: 'POST' }).catch(() => null);
      $('plateCalibrateStop').disabled = false;
      await load();
    });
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
