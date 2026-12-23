// Settings, plate camera: the camera check of the build plate (#81), its calibration and the detection area.
// One way to set it up: calibrate (a picture of the empty plate at every height), then mark the plate
// on one of those pictures. The server follows the plate to every other height; the check compares
// inside the area where the plate is at the height of the picture it compares with.
(() => {
  let state = null;
  let zone = null;          // the drawn area (points 0..1), or null for the rectangle below
  let zoneZ = null;         // the height of the picture the area was drawn on
  let track = null;         // { zoneZ, heights: { tenths: points } }: the area at every height
  let rect = null;          // { left, top, right, bottom } when no area is drawn
  let drawingZone = false;
  let zoneChanged = false;
  let formLoaded = false;
  const maxZonePoints = 16;
  const wholePicture = { left: 0, top: 0, right: 1, bottom: 1 };

  const $ = id => document.getElementById(id);

  async function load() {
    const wasCalibrating = !!state?.calibration?.running;
    try {
      const res = await fetch('/api/plate', { cache: 'no-store' });
      state = res.ok ? await res.json() : null;
    } catch {
      state = null;
    }
    if (!state) {
      $('plateCalibrationText').textContent = 'No printer connected.';
      return;
    }
    if (!formLoaded) {
      fillForm();
      formLoaded = true;
    }
    // A finished calibration resets the area on the server: the camera may have moved.
    if (wasCalibrating && !state.calibration?.running) {
      applyZone(state.settings);
      $('plateZoneHeight').value = 0;
      $('plateZoneMsg').textContent = state.calibration?.error
        ? ''
        : 'Calibration done. Now draw the detection area around the plate on one of the pictures below and save it.';
      track = null;
    }
    renderCalibration();
    if (!drawingZone) showPicture();
  }

  async function loadTrack() {
    track = await fetch('/api/plate/zones', { cache: 'no-store' }).then(r => r.ok ? r.json() : null).catch(() => null);
    if (!track?.heights) track = null;
    renderZone();
  }

  function fillForm() {
    const form = $('plateSettingsForm');
    const s = state.settings ?? {};
    form.elements.enabled.checked = state.enabled ?? true;
    form.elements.autoConfirm.checked = !!s.autoConfirm;
    form.elements.sensitivity.value = s.sensitivity ?? 5;
    showSensitivity();
    applyZone(s);
    // Start on the picture the area was drawn on.
    const list = pictures();
    const slider = $('plateZoneHeight');
    slider.max = Math.max(0, list.length - 1);
    if (zoneZ != null && list.length)
      slider.value = list.reduce((best, p, i) => Math.abs(p.z - zoneZ) < Math.abs(list[best].z - zoneZ) ? i : best, 0);
  }

  function renderCalibration() {
    const calibration = state?.calibration;
    const info = state?.calibrated;
    const running = !!calibration?.running;
    $('plateCalibrate').disabled = running;
    $('plateCalibrate').textContent = info ? 'Calibrate again…' : 'Calibrate camera…';
    $('plateCalibrateStop').hidden = !running;
    const lines = [];
    if (running) {
      lines.push(`Calibrating: ${calibration.phase ?? ''}`
        + (calibration.z != null ? `, Z ${calibration.z.toFixed(1)} mm` : '')
        + `, ${calibration.pictures} pictures. Do not touch the printer.`);
    } else {
      if (calibration?.error) lines.push(calibration.error);
      lines.push(info
        ? `Calibrated ${new Date(info.calibratedAt).toLocaleString()}: Z ${info.minZ.toFixed(1)} to ${info.maxZ.toFixed(1)} mm, ${info.count} pictures. Moved the camera? Calibrate again.`
        : 'Not calibrated yet. Until then the check only works at heights where you confirmed the plate clear before.');
      if (calibration?.note) lines.push(calibration.note);
    }
    const text = $('plateCalibrationText');
    text.textContent = lines.join(' ');
    text.classList.toggle('warn', !running && !!(calibration?.error || calibration?.note));
  }

  function applyZone(settings) {
    zone = settings?.zone?.slice() ?? null;
    zoneZ = settings?.zoneZ ?? null;
    rect = {
      left: settings?.left ?? wholePicture.left, top: settings?.top ?? wholePicture.top,
      right: settings?.right ?? wholePicture.right, bottom: settings?.bottom ?? wholePicture.bottom,
    };
    drawingZone = false;
    zoneChanged = false;
    renderZone();
  }

  // The pictures to draw on: the empty plate at every calibrated height, or else the last reference.
  function pictures() {
    const list = (state?.heights ?? []).map(z => ({
      src: `/api/plate/heights/${Math.round(z * 10)}.jpg`, z, text: `Empty plate at Z ${z.toFixed(1)} mm`,
    }));
    if (!list.length && state?.hasReference)
      list.push({ src: `/api/plate/reference.jpg?t=${Date.parse(state.referenceAt)}`, z: null,
        text: `Empty plate, taken ${new Date(state.referenceAt).toLocaleString()}` });
    return list;
  }

  function shownPicture() {
    return pictures()[Number($('plateZoneHeight').value)] ?? null;
  }

  // The area on the picture at this height: where the server followed the plate to, or as drawn.
  function zoneAt(z) {
    if (drawingZone || zone === null || z == null || !track?.heights) return zone;
    const tenths = Math.round(z * 10);
    let best = null;
    for (const key of Object.keys(track.heights))
      if (best === null || Math.abs(key - tenths) < Math.abs(best - tenths)) best = Number(key);
    return best === null ? zone : track.heights[best];
  }

  function showPicture() {
    const list = pictures();
    const slider = $('plateZoneHeight');
    slider.max = Math.max(0, list.length - 1);
    if (Number(slider.value) > list.length - 1) slider.value = 0;
    $('plateZoneHeightLabel').hidden = list.length < 2;
    slider.disabled = drawingZone;
    const picture = list[Number(slider.value)];
    $('plateZoneHeightText').textContent = picture?.text ?? '';
    const img = $('plateReferenceImage');
    const src = picture?.src ?? null;
    if (img.getAttribute('src') !== src) {
      $('plateZoneImage').hidden = true;
      $('plateDrawZone').disabled = true;
      if (src) img.src = src;
      else img.removeAttribute('src');
    }
    $('plateReferenceText').textContent = !src
      ? 'Calibrate the camera first: then the pictures to draw on appear here.'
      : picture.z == null
        ? 'Not calibrated: this picture shows the plate at one height only. Calibrate so the area follows the plate to every height.'
        : '';
    renderZone();
  }

  function points() {
    const here = zoneAt(shownPicture()?.z);
    if (here !== null) return here;
    const { left, top, right, bottom } = rect ?? wholePicture;
    return [{ x: left, y: top }, { x: right, y: top }, { x: right, y: bottom }, { x: left, y: bottom }];
  }

  function isWholePicture() {
    return zone === null && rect && rect.left <= 0 && rect.top <= 0 && rect.right >= 1 && rect.bottom >= 1;
  }

  function renderZone() {
    $('plateDrawZone').textContent = zone === null ? 'Draw area' : 'Draw again';
    $('plateUndoPoint').hidden = !drawingZone;
    $('plateUndoPoint').disabled = !zone?.length;
    $('plateWholePicture').hidden = isWholePicture() && !drawingZone;
    const z = shownPicture()?.z;
    $('plateZoneHint').textContent = drawingZone
      ? 'Tap along the edge of the plate in order. At least 3 corners, then save. The app then follows the plate to every other height.'
      : isWholePicture() ? 'No area yet: the whole picture counts, print head included.'
      : zone !== null && track && z != null
        ? (Math.abs(z - track.zoneZ) < 0.05 ? 'Drawn on this picture.' : `Followed from the picture at Z ${track.zoneZ.toFixed(1)} mm.`)
          + (track.lost?.includes(Math.round(z * 10)) ? ' The plate could not be matched at this height: the area is the one from the height next to it.' : '')
      : '';
    const canvas = $('plateZoneCanvas');
    canvas.classList.toggle('drawing', drawingZone);
    const ctx = canvas.getContext('2d');
    const { width, height } = canvas;
    ctx.clearRect(0, 0, width, height);
    const shape = points();
    if (!shape.length || isWholePicture()) return;

    const outline = new Path2D();
    outline.moveTo(shape[0].x * width, shape[0].y * height);
    for (const point of shape.slice(1)) outline.lineTo(point.x * width, point.y * height);
    if (shape.length >= 3) {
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
    if (drawingZone) {
      ctx.fillStyle = '#50e6cf';
      for (const point of shape) {
        ctx.beginPath();
        ctx.arc(point.x * width, point.y * height, 5, 0, 2 * Math.PI);
        ctx.fill();
      }
    }
  }

  function showSensitivity() {
    $('plateSensitivityValue').textContent = $('plateSettingsForm').elements.sensitivity.value;
  }

  // Settings and area go together: the server stores them as one.
  async function save(msg, area) {
    const form = $('plateSettingsForm');
    const saved = state?.settings ?? {};
    const useArea = area ? { zone, zoneZ: zone === null ? null : zoneZ, ...(rect ?? wholePicture) }
      : { zone: saved.zone ?? null, zoneZ: saved.zoneZ ?? null, left: saved.left, top: saved.top, right: saved.right, bottom: saved.bottom };
    const body = {
      enabled: form.elements.enabled.checked,
      autoConfirm: form.elements.autoConfirm.checked,
      sensitivity: Number(form.elements.sensitivity.value),
      ...useArea,
    };
    msg.textContent = area && zone !== null && zoneZ != null ? 'Saving, and following the plate through every height…' : 'Saving…';
    const res = await fetch('/api/plate/settings', {
      method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body),
    }).catch(() => null);
    const out = await res?.json().catch(() => null);
    if (!res?.ok) {
      msg.textContent = out?.error ?? 'Could not save.';
      return;
    }
    msg.textContent = out?.followed
      ? `Saved. The area follows the plate through ${out.followed.heights} heights`
        + (out.followed.lost ? ` (${out.followed.lost} could not be matched and use the area of the height next to them)` : '')
        + '. Slide through the heights to check it.'
      : 'Saved.';
    await load();
    if (area) {
      applyZone(state?.settings);
      await loadTrack();
    }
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

  $('plateSettingsForm').elements.sensitivity.addEventListener('input', showSensitivity);
  $('plateSave').addEventListener('click', () => save($('plateSettingsMsg'), false));
  $('plateSaveZone').addEventListener('click', () => {
    if (drawingZone && zone.length < 3) {
      $('plateZoneMsg').textContent = 'Add at least 3 corners first.';
      return;
    }
    drawingZone = false;
    $('plateZoneHeight').disabled = false;
    save($('plateZoneMsg'), true);
  });
  $('plateZoneHeight').addEventListener('input', showPicture);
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
  $('plateReferenceImage').addEventListener('load', () => {
    $('plateZoneImage').hidden = false;
    $('plateDrawZone').disabled = false;
  });
  $('plateReferenceImage').addEventListener('error', () => {
    $('plateZoneImage').hidden = true;
    $('plateDrawZone').disabled = true;
    $('plateReferenceText').textContent = 'The picture could not be loaded.';
  });
  $('plateDrawZone').addEventListener('click', () => {
    zone = [];
    zoneZ = shownPicture()?.z ?? null;
    drawingZone = true;
    $('plateZoneHeight').disabled = true;
    zoneChanged = true;
    $('plateZoneMsg').textContent = '';
    renderZone();
  });
  $('plateUndoPoint').addEventListener('click', () => {
    zone.pop();
    renderZone();
  });
  $('plateWholePicture').addEventListener('click', () => {
    zone = null;
    zoneZ = null;
    rect = { ...wholePicture };
    drawingZone = false;
    $('plateZoneHeight').disabled = false;
    zoneChanged = true;
    renderZone();
  });
  $('plateZoneCanvas').addEventListener('click', event => {
    if (!drawingZone || zone.length >= maxZonePoints) return;
    const bounds = event.currentTarget.getBoundingClientRect();
    zone.push({ x: (event.clientX - bounds.left) / bounds.width, y: (event.clientY - bounds.top) / bounds.height });
    renderZone();
  });
  window.addEventListener('beforeunload', event => {
    if (zoneChanged) event.preventDefault();
  });

  load().then(loadTrack);
  setInterval(load, 5000);
})();
