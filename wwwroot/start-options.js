// What the printer does before a queued print starts (#57): auto-leveling, resonance compensation,
// flow calibration and drying in the ACE. Each is "printer default", on or off per job; the printer's
// defaults are saved from the same dialog. Nothing is sent for options that are never set.
window.startOptions = (() => {
  const OPTIONS = [
    ['autoLeveling', 'Auto-leveling', 'leveling'],
    ['vibrationCompensation', 'Resonance compensation', 'resonance comp.'],
    ['flowCalibration', 'Flow calibration', 'flow cal.'],
    ['dryFirst', 'Dry filament in the ACE first', 'dry first'],
  ];
  const field = id => document.getElementById(id);
  const dialog = field('startOptions');
  let jobId = null;
  let defaults = null;

  const merged = (job, printerDefaults) =>
    Object.fromEntries(OPTIONS.map(([key]) => [key, job?.startOptions?.[key] ?? printerDefaults?.[key] ?? null]));

  // Short text for the queue list and the slice preview: what is switched on or off, or ''.
  function describe(job, printerDefaults) {
    const values = merged(job, printerDefaults);
    return OPTIONS.filter(([key]) => values[key] != null)
      .map(([key, , short]) => (values[key] ? short : `no ${short}`)).join(', ');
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
    }));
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
    }));
  }

  const read = container => Object.fromEntries([...field(container).querySelectorAll('select')]
    .map(select => [select.dataset.key, select.value === '' ? null : select.value === 'true']));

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
    const job = view.jobs.find(item => item.id === jobId);
    if (!job) throw new Error('This job is no longer in the queue.');
    render(job);
  }

  field('startOptionsForm').addEventListener('submit', async event => {
    event.preventDefault();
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
    async open(id) {
      jobId = id;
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
