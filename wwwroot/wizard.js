// The setup guide: after the first login, from Settings, or to add a printer (?printer=new).
// Every step saves on its own, so leaving halfway loses nothing.
(() => {
  const $ = id => document.getElementById(id);
  const mode = new URLSearchParams(location.search).get('printer');   // new, added or null
  const NAMES = { language: 'Language', printer: 'Printer', camera: 'Camera', plate: 'Plate', slicer: 'Slicer', 'home-assistant': 'Home Assistant', done: 'Done' };
  // The slicer and Home Assistant belong to the app, not to one printer.
  const steps = mode === 'new' || mode === 'added' ? ['printer', 'camera', 'plate', 'done'] : Object.keys(NAMES);
  let step = null;
  let printer = null;
  let connected = false;
  let timer = null;

  const get = url => fetch(url, { cache: 'no-store' }).then(r => r.ok ? r.json() : null).catch(() => null);
  async function send(url, body, method = 'POST') {
    try {
      const res = await fetch(url, { method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body ?? {}) });
      const data = await res.json().catch(() => null);
      return res.ok ? { ok: true, data } : { ok: false, error: data?.error || 'That did not work. Try again.' };
    } catch {
      return { ok: false, error: 'The app does not answer.' };
    }
  }
  function show(id, text, tone = '') {
    const el = $(id);
    el.textContent = text;
    el.classList.remove('good', 'bad');
    if (tone) el.classList.add(tone);
    if (el.classList.contains('result')) el.hidden = !text;
  }

  function task(ok, title, text, link) {
    const li = document.createElement('li');
    li.className = ok ? 'ok' : '';
    li.innerHTML = `<svg viewBox="0 0 24 24" aria-hidden="true">${ok ? '<path d="m5 12.5 4.5 4.5L19 7.5"/>' : '<circle cx="12" cy="12" r="8"/>'}</svg><div><b></b><span></span></div>`;
    li.querySelector('b').textContent = title;
    li.querySelector('span').textContent = text;
    if (link) {
      const a = document.createElement('a');
      [a.textContent, a.href] = link;
      li.append(a);
    }
    return li;
  }

  async function loadPrinter() {
    printer = (await get('/api/printers'))?.find(p => p.active) ?? null;
  }

  // The whole profile goes along: what is left out would be cleared.
  const savePrinter = changes => send(`/api/printers/${printer.id}`, {
    name: printer.name, host: printer.host, networkCameraHost: printer.networkCameraHost, networkCameraUsername: printer.networkCameraUsername,
    networkCameraPassword: printer.networkCameraPassword, networkCameraRtspPath: printer.networkCameraRtspPath, ...changes,
  }, 'PUT');

  // --- Printer ---
  function lookForConnection() {
    clearInterval(timer);
    let tries = 0;
    const look = async () => {
      const status = await get('/api/status');
      if (step !== 'printer') return clearInterval(timer);
      if (status?.connectionStatus === 'connected') {
        clearInterval(timer);
        connected = true;
        await loadPrinter();
        const slots = (status.aceBoxes ?? []).reduce((n, box) => n + (box.slots?.length ?? 0), 0);
        show('printerResult', `Connected to ${printer?.model || printer?.name || 'the printer'}${slots ? `, with ${status.aceBoxes.length > 1 ? `${status.aceBoxes.length} ACE units` : 'an ACE'} (${slots} slots)` : ''}.`, 'good');
        buttons();
      } else if (++tries === 12) {
        show('printerResult', status?.error ? `Saved, but not connected yet: ${status.error}` : 'Saved, but not connected yet. Is the printer on? You can go on; the app keeps trying.', 'bad');
        connected = true;   // nothing more to do here
        buttons();
      }
    };
    look();
    timer = setInterval(look, 2000);
  }

  async function connectPrinter(test) {
    if (!$('printerForm').reportValidity()) return;
    const name = $('printerName').value.trim(), host = $('printerHost').value.trim();
    $('next').disabled = true;
    $('printerAnyway').hidden = true;
    if (test) {
      show('printerResult', 'Looking for the printer…');
      const found = await send('/api/printers/test', { host });
      if (!found.ok) {
        show('printerResult', found.error, 'bad');
        $('printerAnyway').hidden = false;
        $('next').disabled = false;
        return;
      }
    }
    show('printerResult', 'Saving…');
    let saved;
    if (mode === 'new') {
      saved = await send('/api/printers', { name, host });
      if (saved.ok) saved = await send(`/api/printers/${saved.data.id}/activate`);
      if (saved.ok) return location.replace('/wizard.html?printer=added#printer');
    } else {
      saved = printer ? await savePrinter({ name, host }) : { ok: false, error: 'No printer to change. Reload this page.' };
    }
    $('next').disabled = false;
    if (!saved.ok) return show('printerResult', saved.error, 'bad');
    await loadPrinter();
    show('printerResult', 'Connecting…');
    lookForConnection();
  }

  // --- Camera ---
  function startCamera() {
    const picture = $('cameraPicture');
    show('cameraState', 'Starting the camera…');
    picture.style.visibility = 'hidden';
    picture.src = `/api/stream.mjpg?t=${Date.now()}`;
  }
  function stopCamera() {
    if (!$('cameraPicture').getAttribute('src')) return;
    $('cameraPicture').removeAttribute('src');   // ends the stream
    if (printer?.effectiveCameraSource !== 'network') send('/api/camera/stop');
  }
  $('cameraPicture').addEventListener('load', () => { $('cameraPicture').style.visibility = ''; show('cameraState', ''); });
  $('cameraPicture').addEventListener('error', () => show('cameraState', 'No picture. Is the printer on?'));
  $('cameraRetry').addEventListener('click', startCamera);
  $('cameraRotate').addEventListener('click', async () => {
    const rotationDeg = ((printer?.cameraRotationDeg ?? 0) + 90) % 360;
    const saved = await send('/api/camera/rotation', { rotationDeg });
    if (!saved.ok) return show('cameraState', saved.error);
    printer.cameraRotationDeg = rotationDeg;
    startCamera();
  });
  $('cameraForm').addEventListener('submit', async event => {
    event.preventDefault();
    if (!printer) return;
    const saved = await savePrinter({
      networkCameraHost: $('camHost').value.trim(), networkCameraUsername: $('camUser').value.trim(),
      networkCameraPassword: $('camPass').value, networkCameraRtspPath: $('camPath').value.trim(),
    });
    show('cameraMsg', saved.ok ? 'Saved.' : saved.error, saved.ok ? '' : 'bad');
    if (!saved.ok) return;
    await loadPrinter();
    startCamera();
  });

  // --- Slicer ---
  $('slicerGenerate').addEventListener('click', async () => {
    if ($('slicerGenerate').dataset.replace && !confirm('Replace the API key? Slicers using the old key stop working.')) return;
    const made = await send('/api/settings/slicer-api-key');
    if (!made.ok) return show('slicerMsg', made.error, 'bad');
    $('slicerKey').textContent = made.data.key;
    $('slicerGenerate').textContent = 'Make a new key';
    $('slicerGenerate').dataset.replace = '1';
    show('slicerMsg', 'Copy it now: it is shown only once.');
  });

  // --- Home Assistant ---
  let ha = null;
  function showHa() {
    if (!ha?.enabled) return show('haResult', '');
    if (ha.status?.connected) return show('haResult', 'Connected. The printer appears in Home Assistant under MQTT.', 'good');
    show('haResult', ha.status?.lastError ? `Not connected: ${ha.status.lastError}` : 'Connecting…', ha.status?.lastError ? 'bad' : '');
  }
  function lookForHa() {
    clearInterval(timer);
    let tries = 0;
    timer = setInterval(async () => {
      if (step !== 'home-assistant') return clearInterval(timer);
      ha = await get('/api/settings/home-assistant') ?? ha;
      showHa();
      if (ha?.status?.connected || ++tries === 10) clearInterval(timer);
    }, 1500);
  }
  $('haForm').addEventListener('submit', async event => {
    event.preventDefault();
    const saved = await send('/api/settings/home-assistant', {
      enabled: true, host: $('haHost').value.trim(), port: Number($('haPort').value), username: $('haUser').value.trim(),
      password: $('haPass').value, clearPassword: false, useTls: ha?.useTls ?? false,
      discoveryPrefix: ha?.discoveryPrefix || 'homeassistant', baseTopic: ha?.baseTopic || 'kobracharmer',
    }, 'PUT');
    if (!saved.ok) return show('haResult', saved.error, 'bad');
    show('haResult', 'Connecting…');
    lookForHa();
  });

  function plateTasks(plate, links) {
    const to = hash => links ? ['Open', `/options.html?guide=${mode ?? '1'}#${hash}`] : null;
    const running = plate?.calibration?.running;
    return [
      task(!!plate?.calibrated, 'Calibrate the camera', running ? `Busy, ${plate.calibration.pictures} pictures so far` : plate?.calibrated ? `Done, ${plate.calibrated.count} pictures` : 'A picture of the empty plate at every height', to('calibration')),
      task(!!plate?.settings?.zone, 'Draw the detection area', plate?.settings?.zone ? 'Done' : 'Mark the plate, so the print head does not count', to('detection-area')),
      task(!!(plate?.enabled && plate?.calibrated), 'Turn the check on', plate?.enabled ? 'On' : 'Off', to('camera')),
    ];
  }

  // --- Language ---
  $('languages').addEventListener('change', async event => {
    const saved = await send('/api/settings/language', { language: event.target.value }, 'PUT');
    if (saved.ok) location.reload();
    else show('languageMsg', 'Could not save the language.', 'bad');
  });

  // What each step does when it opens.
  const open = {
    async language() {
      const { language, languages } = await get('/api/settings/language') ?? { languages: [] };
      $('languages').replaceChildren(...languages.map(({ id, name }) => {
        const label = document.createElement('label');
        const input = Object.assign(document.createElement('input'), { type: 'radio', name: 'language', value: id, checked: id === language });
        label.lang = id;
        label.append(input, name);
        return label;
      }));
    },
    async printer() {
      const adding = mode === 'new';
      $('switchNote').hidden = !adding;
      if (!adding) {
        await loadPrinter();
        $('printerName').value = printer?.name ?? '';
        $('printerHost').value = printer?.host ?? '';
        if (printer) { show('printerResult', 'Connecting…'); lookForConnection(); }
      }
    },
    async camera() {
      await loadPrinter();
      if (step !== 'camera') return;
      $('camHost').value = printer?.networkCameraHost ?? '';
      $('camUser').value = printer?.networkCameraUsername ?? '';
      $('camPass').value = printer?.networkCameraPassword ?? '';
      $('camPath').value = printer?.networkCameraRtspPath ?? '';
      $('networkCamera').open = !!printer?.hasNetworkCamera;
      startCamera();
    },
    async plate() { $('plateTasks').replaceChildren(...plateTasks(await get('/api/plate'), true)); },
    async slicer() {
      $('slicerHost').textContent = location.origin;
      if ($('slicerGenerate').dataset.replace) return;
      const { configured } = await get('/api/settings/slicer-api-key') ?? {};
      $('slicerKey').textContent = configured ? 'Set, and not shown again' : 'None yet';
      if (configured) { $('slicerGenerate').textContent = 'Make a new key'; $('slicerGenerate').dataset.replace = '1'; }
    },
    async 'home-assistant'() {
      ha = await get('/api/settings/home-assistant');
      const fixed = !!ha?.fromEnvironment?.length;
      $('haEnv').hidden = !fixed;
      for (const el of $('haForm').elements) el.disabled = fixed;
      $('haHost').value = ha?.host ?? '';
      $('haPort').value = ha?.port ?? 1883;
      $('haUser').value = ha?.username ?? '';
      $('haPass').placeholder = ha?.hasPassword ? 'set (leave empty to keep)' : '';
      showHa();
      if (ha?.enabled && !ha.status?.connected) lookForHa();
    },
    async done() {
      const app = steps.includes('slicer');
      const [status, plate, key, mqtt] = await Promise.all(['/api/status', '/api/plate', ...(app ? ['/api/settings/slicer-api-key', '/api/settings/home-assistant'] : [])].map(get));
      await loadPrinter();
      const online = status?.connectionStatus === 'connected';
      const checks = !!(plate?.enabled && plate?.calibrated && plate?.settings?.zone);
      const rows = [
        task(online, 'Printer', online ? `${printer?.name ?? 'Printer'} is connected` : 'Not connected yet', online ? null : ['Set up', '#printer']),
        task(checks, 'Plate camera', checks ? 'Checks the plate after every print' : 'Not finished. You press Plate is clear yourself', checks ? null : ['Set up', '#plate']),
      ];
      if (app) rows.push(
        task(!!key?.configured, 'Slicer', key?.configured ? 'Can send prints to the queue' : 'No API key yet', key?.configured ? null : ['Set up', '#slicer']),
        task(!!mqtt?.status?.connected, 'Home Assistant', mqtt?.status?.connected ? 'Connected' : 'Not connected', mqtt?.status?.connected ? null : ['Set up', '#home-assistant']));
      $('summary').replaceChildren(...rows);
    },
  };

  function buttons() {
    const connecting = step === 'printer' && !connected;
    $('back').hidden = step === steps[0];
    $('skip').hidden = step === 'done' || step === 'language' || connecting && mode === 'new';
    $('skip').textContent = step === 'printer' ? 'Finish later' : 'Skip';
    $('next').textContent = connecting ? 'Connect' : step === 'done' ? 'Go to the Print page' : 'Continue';
    $('next').disabled = false;
  }

  function render() {
    const wanted = location.hash.slice(1);
    const next = steps.includes(wanted) ? wanted : steps[0];
    if (step === next) return;
    if (step === 'camera') stopCamera();
    clearInterval(timer);
    const first = step === null;
    step = next;
    connected = false;
    for (const section of document.querySelectorAll('.step')) section.hidden = section.dataset.step !== step;
    const at = steps.indexOf(step);
    $('steps').innerHTML = steps.map((id, i) =>
      `<li class="${i < at ? 'past' : ''}"${i === at ? ' aria-current="step"' : ''}><span class="mark">${i + 1}</span><span class="name">${NAMES[id]}</span></li>`).join('');
    buttons();
    open[step]();
    window.scrollTo(0, 0);
    if (!first) document.querySelector(`[data-step="${step}"] h2`).focus();
  }

  const go = by => { location.hash = steps[steps.indexOf(step) + by]; };
  async function finish() {
    await send('/api/setup/finish');
    location.href = '/';
  }
  $('back').addEventListener('click', () => go(-1));
  $('skip').addEventListener('click', () => step === 'printer' ? finish() : go(1));
  $('next').addEventListener('click', () => {
    if (step === 'done') finish();
    else if (step === 'printer' && !connected) connectPrinter(true);
    else go(1);
  });
  $('printerAnyway').addEventListener('click', () => connectPrinter(false));
  $('printerForm').addEventListener('submit', event => { event.preventDefault(); if (!connected) connectPrinter(true); });
  // Another address has to be tested again.
  $('printerForm').addEventListener('input', () => { clearInterval(timer); connected = false; show('printerResult', ''); buttons(); });
  window.addEventListener('hashchange', render);
  window.addEventListener('pagehide', stopCamera);

  if (mode === 'new') $('wizardTitle').textContent = 'Add a printer';
  if (mode === 'added') $('wizardTitle').textContent = 'Set up the new printer';
  render();
})();
