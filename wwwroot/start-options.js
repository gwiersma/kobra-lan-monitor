// What the printer does before a print starts (#57): auto-leveling, resonance compensation, flow
// calibration and drying in the ACE. Unset choices follow the printer's defaults, which are saved from
// the same dialog. Nothing is sent for options that are never set. The Files page asks right before
// starting a file (#178).
window.startOptions = (() => {
  const OPTIONS = [
    ['autoLeveling', 'Auto-leveling', 'leveling'],
    ['vibrationCompensation', 'Resonance compensation', 'resonance comp.'],
    ['flowCalibration', 'Flow calibration', 'flow cal.'],
  ];
  const DRYING = { off: 'Off', before: 'Before printing', during: 'During printing' };
  const field = id => document.getElementById(id);
  const dialog = field('startOptions');
  let jobId = null;
  let start = null;   // Files page: starts the print with the chosen options, returns an error or nothing
  let defaults = null;

  const merged = (job, printerDefaults) =>
    Object.fromEntries(OPTIONS.map(([key]) => [key, job?.startOptions?.[key] ?? printerDefaults?.[key] ?? null]));

  // Short text for the queue list and the slice preview: what is switched on or off, or ''.
  function describe(job, printerDefaults) {
    const values = merged(job, printerDefaults);
    const choices = OPTIONS.filter(([key]) => values[key] != null)
      .map(([key, , short]) => values[key] ? short : `no ${short}`);
    const dryingOptions = dryingChoice(job?.startOptions) ? job.startOptions : printerDefaults;
    const drying = dryingChoice(dryingOptions);
    if (drying) {
      choices.push([{ off: 'no drying', before: 'dry first', during: 'dry while printing' }[drying],
        dryingOptions.dryingPreset, dryingOptions.dryingMinutes && `${dryingOptions.dryingMinutes / 60} h`].filter(Boolean).join(' '));
    }
    return choices.join(', ');
  }

  function dryingChoice(options) {
    if (options?.dryDuring === true) return 'during';
    if (options?.dryFirst === true) return 'before';
    return options?.dryFirst === false || options?.dryDuring === false ? 'off' : '';
  }

  function dryingRow(options, fallback) {
    const row = document.createElement('label');
    row.className = 'start-option';
    const text = document.createElement('span');
    text.textContent = 'Filament drying';
    const select = document.createElement('select');
    select.dataset.key = 'drying';
    select.append(new Option(fallback, ''), ...Object.entries(DRYING).map(([value, name]) => new Option(name, value)));
    select.value = dryingChoice(options);
    select.dataset.original = select.value;
    select.dataset.preset = options?.dryingPreset ?? '';
    select.dataset.minutes = options?.dryingMinutes ?? '';
    row.append(text, select);
    return row;
  }

  // Files page: which ACE slot feeds the print. The queue has its own dialog for this.
  async function renderSlots() {
    const rows = field('startSlotRows');
    rows.replaceChildren();
    const known = jobId ? await fetch(`/api/queue/${encodeURIComponent(jobId)}/mapping`, { cache: 'no-store' }).then(r => r.ok ? r.json() : null).catch(() => null) : null;
    let slots = known?.slots;
    let filaments = known?.filaments ?? [];
    if (!filaments.length) {
      const status = await fetch('/api/status', { cache: 'no-store' }).then(r => r.ok ? r.json() : null).catch(() => null);
      slots = (status?.aceBoxes ?? []).flatMap(box => (box.slots ?? []).map(slot =>
        ({ box: box.id, slot: slot.index, type: slot.type, usable: slot.usable && slot.type })));
      filaments = [{ filament: 0 }];
    }
    slots = (slots ?? []).filter(slot => slot.usable);
    if (!slots.length) return;
    const several = filaments.length > 1;
    const boxes = new Set(slots.map(slot => slot.box)).size > 1;
    rows.append(...filaments.map(filament => {
      const row = document.createElement('label');
      row.className = 'start-option';
      const text = document.createElement('span');
      text.textContent = several ? `Filament ${filament.filament + 1}, ${filament.type || 'unknown'}` : 'Filament from';
      const select = document.createElement('select');
      select.dataset.filament = filament.filament;
      if (!several) select.append(new Option('What is loaded now', ''));
      select.append(...slots.map(slot => new Option(`${boxes ? `ACE ${slot.box + 1}, slot` : 'Slot'} ${slot.slot + 1}, ${slot.type}`, `${slot.box}:${slot.slot}`)));
      // For one filament a choice is only sent when someone makes it.
      if (filament.assignment && (several || known.saved)) select.value = `${filament.assignment.box}:${filament.assignment.slot}`;
      row.append(text, select);
      return row;
    }));
    if (!known) {
      const note = document.createElement('p');
      note.className = 'hint';
      note.textContent = 'The app does not know this file, so it cannot say which filaments it uses. Choosing a slot is for prints in one colour.';
      rows.append(note);
    }
  }

  function readSlots() {
    const chosen = [...field('startSlotRows').querySelectorAll('select')].filter(select => select.value).map(select => {
      const [box, slot] = select.value.split(':').map(Number);
      return { filament: Number(select.dataset.filament), box, slot };
    });
    return chosen.length ? chosen : null;
  }

  const stateText = value => value == null ? 'not sent' : value ? 'on' : 'off';

  function render(job) {
    field('startOptionsRows').replaceChildren(...OPTIONS.map(([key, label]) => {
      const row = document.createElement('label');
      row.className = 'start-option';
      const text = document.createElement('span');
      text.textContent = label;
      const select = document.createElement('select');
      select.dataset.key = key;
      select.append(new Option(`Printer default (${stateText(defaults?.[key])})`, ''), new Option('On', 'true'), new Option('Off', 'false'));
      const value = job.startOptions?.[key];
      select.value = value == null ? '' : String(value);
      row.append(text, select);
      return row;
    }), dryingRow(job.startOptions, `Printer default (${DRYING[dryingChoice(defaults)] ?? 'not sent'})`));
    field('startDefaultsRows').replaceChildren(...OPTIONS.map(([key, label]) => {
      const row = document.createElement('label');
      row.className = 'start-option';
      const text = document.createElement('span');
      text.textContent = label;
      const select = document.createElement('select');
      select.dataset.key = key;
      select.append(new Option('Not sent', ''), new Option('On', 'true'), new Option('Off', 'false'));
      select.value = defaults?.[key] == null ? '' : String(defaults[key]);
      row.append(text, select);
      return row;
    }), dryingRow(defaults, 'Not sent'));
  }

  function read(container) {
    const rows = field(container);
    const drying = rows.querySelector('[data-key="drying"]');
    const value = drying.value;
    const keepDryingSettings = (value === 'before' || value === 'during') && value === drying.dataset.original;
    const options = Object.fromEntries([...rows.querySelectorAll('select:not([data-key="drying"])')]
      .map(select => [select.dataset.key, select.value === '' ? null : select.value === 'true']));
    return {
      ...options,
      dryFirst: value === 'before' ? true : value === 'off' ? false : null,
      dryDuring: value === 'during' ? true : null,
      dryingPreset: keepDryingSettings ? drying.dataset.preset || null : null,
      dryingMinutes: keepDryingSettings && drying.dataset.minutes ? Number(drying.dataset.minutes) : null,
    };
  }

  function message(text, failed = false) {
    field('startOptionsMessage').textContent = text;
    field('startOptionsMessage').classList.toggle('err', failed);
  }

  async function put(url, body) {
    const response = await fetch(url, { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
    if (!response.ok) throw new Error((await response.json().catch(() => null))?.error || `Request failed (${response.status}).`);
  }

  async function load() {
    const response = await fetch('/api/queue', { cache: 'no-store' });
    if (!response.ok) throw new Error('Could not load the queue.');
    const view = await response.json();
    defaults = view.startDefaults;
    if (start) { render({}); await renderSlots(); return; }
    const job = view.jobs.find(item => item.id === jobId);
    if (!job) throw new Error('This job is no longer in the queue.');
    render(job);
  }

  field('startOptionsForm').addEventListener('submit', async event => {
    event.preventDefault();
    if (start) {
      const button = event.submitter ?? event.target.querySelector('[type="submit"]');
      button.disabled = true;
      message('');
      const error = await start(read('startOptionsRows'), readSlots());
      button.disabled = false;
      if (error) message(error, true);
      else dialog.close();
      return;
    }
    try {
      await put(`/api/queue/${encodeURIComponent(jobId)}/start-options`, read('startOptionsRows'));
      message('Saved for this print.');
      window.refresh?.();
    } catch (error) {
      message(error.message, true);
    }
  });
  field('startDefaultsSave').addEventListener('click', async () => {
    try {
      await put('/api/printer/start-options', read('startDefaultsRows'));
      await load();
      message('Printer defaults saved.');
      window.refresh?.();
    } catch (error) {
      message(error.message, true);
    }
  });
  field('startOptionsClose').addEventListener('click', () => dialog.close());

  return {
    describe,
    async open(id, startPrint = null) {
      jobId = id;
      start = startPrint;
      message('');
      try {
        await load();
        dialog.showModal();
      } catch (error) {
        alert(error.message);
      }
    },
  };
})();
