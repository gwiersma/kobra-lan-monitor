// Slice options on top of the chosen profile, and named option presets (#24).
// slicer.js asks window.sliceOptions.read() for the options to send with a model.
(() => {
  const field = id => document.getElementById(id);
  const panel = field('sliceOptions');
  if (!panel) return;
  const inputs = [...panel.querySelectorAll('[data-option]')];
  const arrange = field('sliceAutoArrange');
  const orient = field('sliceAutoOrient');
  const presetSelect = field('sliceOptionPreset');
  const storageKey = 'kobra-slice-options';
  let presets = [];
  let profileKey = null;

  function message(text, failed = false) {
    const element = field('sliceOptionsMessage');
    element.textContent = text;
    element.classList.toggle('err', failed);
  }

  async function request(url, options) {
    const response = await fetch(url, { cache: 'no-store', ...options });
    if (response.status === 204) return null;
    const body = await response.json().catch(() => null);
    if (!response.ok) throw new Error(body?.error || `Request failed (${response.status}).`);
    return body;
  }

  // The options object the API expects; empty fields are left out.
  function read() {
    const options = {};
    for (const input of inputs) {
      if (input.value === '') continue;
      const kind = input.dataset.kind;
      options[input.dataset.option] = kind === 'bool' ? input.value === 'true'
        : kind === 'enum' ? input.value : Number(input.value);
    }
    if (!arrange.checked) options.autoArrange = false;
    if (orient.checked) options.autoOrient = true;
    return options;
  }

  function write(options = {}) {
    for (const input of inputs) {
      const value = options[input.dataset.option];
      input.value = value === undefined || value === null ? '' : String(value);
    }
    arrange.checked = options.autoArrange !== false;
    orient.checked = options.autoOrient === true;
    changed();
  }

  function changed() {
    let count = 0;
    for (const input of inputs) {
      input.classList.toggle('changed', input.value !== '');
      if (input.value !== '') count++;
    }
    if (!arrange.checked) count++;
    if (orient.checked) count++;
    field('sliceOptionsSummary').textContent = count ? `(${count} changed)` : '(profile settings)';
    localStorage.setItem(storageKey, JSON.stringify(read()));
  }

  // Show the selected profile's own values as placeholders.
  function showProfileValues(values) {
    for (const input of inputs) {
      let value = values?.[input.dataset.profile];
      if (Array.isArray(value)) value = value[0];
      if (value === undefined || value === null) value = '';
      if (input.dataset.kind === 'percent') value = String(value).replace('%', '');
      if (input.tagName === 'SELECT') {
        const shown = input.dataset.kind === 'bool' ? (value === '1' ? 'on' : value === '0' ? 'off' : '')
          : [...input.options].find(option => option.value === value)?.textContent ?? value;
        input.options[0].textContent = shown ? `Profile (${shown})` : 'Profile';
      } else {
        input.placeholder = value;
      }
    }
  }

  // Which profile the next slice uses: the per-printer choice, a custom profile, or the default.
  function currentProfile() {
    const custom = field('sliceProfile')?.value;
    if (custom) return 'custom:' + custom;
    const choice = field('sliceChoice');
    return choice && !choice.hidden && field('sliceProcess').value ? 'process:' + field('sliceProcess').value : 'default';
  }

  async function refresh() {
    // 3MF projects slice with their own settings, so options don't apply.
    const project = !field('sliceProject')?.hidden;
    panel.hidden = project || field('sliceControls')?.hidden;
    if (panel.hidden) return;
    const key = currentProfile();
    if (key === profileKey) return;
    profileKey = key;
    if (key.startsWith('custom:')) { showProfileValues(null); return; }
    const query = key.startsWith('process:') ? '?process=' + encodeURIComponent(key.slice(8)) : '';
    try {
      showProfileValues(await request('/api/slicer/options' + query));
    } catch {
      profileKey = null;
      showProfileValues(null);
    }
  }

  async function loadPresets(selectId) {
    try { presets = await request('/api/slicer/option-presets') ?? []; } catch { presets = []; }
    presetSelect.replaceChildren(new Option('None', ''), ...presets.map(preset => new Option(preset.name, preset.id)));
    presetSelect.value = presets.some(preset => preset.id === selectId) ? selectId : '';
    field('deleteSliceOptionPreset').hidden = !presetSelect.value;
  }

  presetSelect.addEventListener('change', () => {
    const preset = presets.find(item => item.id === presetSelect.value);
    field('deleteSliceOptionPreset').hidden = !preset;
    if (preset) {
      write(preset.options);
      field('sliceOptionPresetName').value = preset.name;
    }
    message('');
  });

  field('saveSliceOptionPreset').addEventListener('click', async () => {
    const name = field('sliceOptionPresetName').value.trim();
    if (!name) { message('Enter a name for the preset.', true); return; }
    try {
      const preset = await request('/api/slicer/option-presets', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ name, options: read() }),
      });
      await loadPresets(preset.id);
      message(`Saved preset "${preset.name}".`);
    } catch (error) {
      message(error.message, true);
    }
  });

  field('deleteSliceOptionPreset').addEventListener('click', async () => {
    const preset = presets.find(item => item.id === presetSelect.value);
    if (!preset || !confirm(`Delete the preset "${preset.name}"?`)) return;
    try {
      await request('/api/slicer/option-presets/' + encodeURIComponent(preset.id), { method: 'DELETE' });
      await loadPresets('');
      message(`Deleted preset "${preset.name}".`);
    } catch (error) {
      message(error.message, true);
    }
  });

  field('resetSliceOptions').addEventListener('click', () => {
    write({});
    presetSelect.value = '';
    field('deleteSliceOptionPreset').hidden = true;
    message('');
  });

  for (const input of [...inputs, arrange, orient]) input.addEventListener('change', changed);
  for (const id of ['sliceProcess', 'sliceProfile', 'sliceMachine']) field(id)?.addEventListener('change', refresh);

  try { write(JSON.parse(localStorage.getItem(storageKey) || '{}')); } catch { write({}); }
  loadPresets('');
  refresh();
  // The profile lists are filled by slicer.js's status poll; follow along.
  setInterval(refresh, 1500);

  window.sliceOptions = {
    read,
    // True when the options change anything for a model (not used for 3MF projects).
    isEmpty: () => Object.keys(read()).length === 0,
  };
})();
