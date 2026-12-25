(() => {
  const field = id => document.getElementById(id);
  const api = '/api/slicer';
  const selector = field('sliceProfile');
  const dialog = field('sliceProfileEditor');
  const saveButton = field('saveSliceProfile');
  const copyButton = field('copySliceProfile');
  const deleteButton = field('deleteSliceProfile');
  const fileInput = field('sliceFile');
  const chooseButton = field('chooseSliceFile');
  const jobs = field('sliceJobs');
  const projectForm = field('sliceProject');
  const plateSelector = field('slicePlate');
  const confirmed = field('sliceModelConfirmed');
  let projectFile;
  const labels = { waiting: 'Waiting', slicing: 'Slicing', done: 'Sliced', failed: 'Failed' };
  let editing = '';
  let rendering = false;
  let uploading = false;
  let saving = false;
  let previousJobs = '';
  let previousProfiles = '';

  // Slicer profiles enabled for the active printer (#31).
  const choice = { machine: field('sliceMachine'), process: field('sliceProcess'), filament: field('sliceFilament') };
  const selectionDialog = field('sliceSelection');
  const defaultProfileText = selector.options[0].textContent;
  let catalog = null;
  let catalogIndex = null;
  let loadingCatalog = null;
  let selection = null;
  let printer = { id: null, name: '' };
  let previousSelection = '';
  let autoOpened = false;
  const draft = { machines: new Set(), processes: new Set(), filaments: new Set() };
  const short = name => name.replace(' @Anycubic ', ' @ ');
  // Imported profiles (#27) are marked in the lists.
  const label = kind => item => short(item.name) + (catalogIndex?.[kind].get(item.name)?.imported ? ', imported' : '');

  function message(id, text, failed = false) {
    const element = field(id);
    element.textContent = text;
    element.classList.toggle('err', failed);
  }

  async function request(url, options) {
    const response = await fetch(url, { cache: 'no-store', ...options });
    if (response.status === 204) return null;
    const body = await response.json().catch(() => null);
    if (!response.ok || !body) {
      const error = response.status === 413 ? 'The file or profile is too large.' : `Request failed (${response.status}).`;
      throw new Error(body?.error || error);
    }
    return body;
  }

  async function refreshSlices() {
    if (rendering) return;
    rendering = true;
    try {
      const { available, info, jobs: items, profiles, selection: saved, printerId, printerName } = await request(api);
      printer = { id: printerId, name: printerName || '' };
      if (JSON.stringify(saved) !== JSON.stringify(selection)) { selection = saved; previousSelection = ''; }
      field('builtInSlicer').hidden = !available && !items.length && !uploading;
      field('sliceControls').hidden = !available;
      chooseButton.disabled = uploading;
      if (available) {
        field('sliceBundle').textContent = `OrcaSlicer ${info.packageVersion}, Anycubic profiles ${info.profileVersion}`;
        field('sliceUpdate').hidden = !info.availableProfileVersion;
        field('sliceUpdate').textContent = info.availableProfileVersion
          ? `OrcaSlicer ${info.availablePackageVersion} (Anycubic profiles ${info.availableProfileVersion}) is available. Update the slicer image to use it.`
          : '';
        if (catalog?.version !== info.profileVersion) loadCatalog();
        renderChoice();
        if (!selection && !autoOpened && !selectionDialog.open && !dialog.open
            && !localStorage.getItem('kobra-slice-later-' + printer.id)) {
          autoOpened = true;
          openSelection();
        }
        const profileList = JSON.stringify(profiles);
        if (profileList !== previousProfiles) {
          const selected = selector.value;
          const options = profiles.map(profile => new Option(profile.name, profile.id));
          selector.replaceChildren(selector.options[0], ...options);
          if (profiles.some(profile => profile.id === selected)) selector.value = selected;
          previousProfiles = profileList;
        }
      }
      // Finished jobs show a preview of what was sliced (slice-preview.js, #26).
      const preview = window.slicePreview;
      const jobList = JSON.stringify(items) + (preview ? await preview.key(items) : '');
      if (jobList !== previousJobs) {
        previousJobs = jobList;
        const rows = await Promise.all(items.map(async job => {
          const row = document.createElement('li');
          row.textContent = `${job.fileName}, ${labels[job.status]}${job.error ? ', ' + job.error : ''}${job.warning ? ', ' + job.warning : ''}`;
          if (preview && job.status === 'done' && job.queueJobIds?.length) row.append(await preview.render(job));
          return row;
        }));
        jobs.replaceChildren(...rows);
      }
    } catch {
      field('sliceControls').hidden = true;
      field('builtInSlicer').hidden = !jobs.children.length && !uploading;
    } finally {
      rendering = false;
    }
  }

  // Concurrent callers share one request.
  function loadCatalog() {
    loadingCatalog ??= fetchCatalog().finally(() => { loadingCatalog = null; });
    return loadingCatalog;
  }

  async function fetchCatalog() {
    try {
      catalog = await request(api + '/catalog');
      catalogIndex = {
        machines: new Map(catalog.machines.map(item => [item.name, item])),
        processes: new Map(catalog.processes.map(item => [item.name, item])),
        filaments: new Map(catalog.filaments.map(item => [item.name, item])),
      };
      previousSelection = '';
      renderChoice();
    } catch {
      // The next status poll tries again.
    }
    return catalog;
  }

  function fill(select, names, preferred) {
    const current = select.value || preferred;
    const kind = select === choice.process ? 'processes' : select === choice.filament ? 'filaments' : null;
    select.replaceChildren(...names.map(name => new Option(kind ? label(kind)({ name }) : short(name), name)));
    if (names.includes(current)) select.value = current;
  }

  // Enabled names that are still in the catalog (all of them until the catalog has loaded).
  function present(kind) {
    return catalogIndex ? selection[kind].filter(name => catalogIndex[kind].has(name)) : selection[kind];
  }

  function updateChoiceLists() {
    const machine = choice.machine.value;
    const suits = kind => present(kind).filter(name => !catalogIndex || catalogIndex[kind].get(name).compatible.includes(machine));
    // Without an earlier choice, start from the usual 0.20 mm Standard and plain PLA.
    const processes = suits('processes');
    const filaments = suits('filaments');
    fill(choice.process, processes, selection.last?.process ?? processes.find(name => name.startsWith('0.20mm Standard')));
    fill(choice.filament, filaments, selection.last?.filament ?? filaments.find(name => /^Anycubic PLA @/.test(name)));
  }

  function renderChoice() {
    field('sliceChoice').hidden = !selection || selector.value !== '' || Boolean(projectFile);
    selector.options[0].textContent = projectFile ? 'Project settings'
      : selection ? 'None: use the profiles above' : defaultProfileText;
    const state = JSON.stringify([selection, catalog?.version]);
    if (state === previousSelection) return;
    previousSelection = state;
    const missing = selection && catalogIndex
      ? ['machines', 'processes', 'filaments'].flatMap(kind => selection[kind].filter(name => !catalogIndex[kind].has(name)))
      : [];
    field('sliceMissing').hidden = !missing.length;
    field('sliceMissing').textContent = missing.length
      ? `No longer in Anycubic profile bundle ${catalog.version}: ${missing.join(', ')}. Choose profiles again.`
      : '';
    if (!selection) return;
    fill(choice.machine, present('machines'), selection.last?.machine);
    updateChoiceLists();
  }

  choice.machine.addEventListener('change', updateChoiceLists);
  selector.addEventListener('change', () => { field('sliceChoice').hidden = !selection || selector.value !== '' || Boolean(projectFile); });

  // --- Choosing which profiles this printer offers ---
  const normalize = value => value.toLowerCase().replace(/anycubic|[^a-z0-9]/g, '');
  const suitsDraft = list => list.filter(item => item.compatible.some(name => draft.machines.has(name)));
  const prune = (set, items) => { const names = new Set(items.map(item => item.name)); for (const name of set) if (!names.has(name)) set.delete(name); };

  function suggestModel(models) {
    const name = normalize(printer.name);
    return models.filter(model => name.includes(normalize(model))).sort((a, b) => b.length - a.length)[0] || '';
  }

  function applyDefaults(model) {
    const machines = catalog.machines.filter(machine => machine.model === model);
    const nozzle = machines.find(machine => machine.nozzle === '0.4') ?? machines[0];
    draft.machines = new Set(nozzle ? [nozzle.name] : []);
    draft.processes = new Set(suitsDraft(catalog.processes)
      .filter(profile => profile.name.includes('Standard') && !profile.name.includes('((')).map(profile => profile.name));
    draft.filaments = new Set(suitsDraft(catalog.filaments)
      .filter(profile => profile.vendor === 'Anycubic').map(profile => profile.name));
  }

  function checkboxes(container, items, set, label, onChange) {
    container.replaceChildren(...items.map(item => {
      const row = document.createElement('label');
      const box = document.createElement('input');
      box.type = 'checkbox';
      box.checked = set.has(item.name);
      box.addEventListener('change', () => {
        if (box.checked) set.add(item.name); else set.delete(item.name);
        onChange?.();
      });
      row.append(box, label(item));
      return row;
    }));
  }

  function renderFilaments() {
    const query = field('selectionFilamentSearch').value.trim().toLowerCase();
    const filaments = suitsDraft(catalog.filaments);
    prune(draft.filaments, filaments);
    const shown = filaments.filter(item => !query || `${item.name} ${item.type} ${item.vendor}`.toLowerCase().includes(query));
    checkboxes(field('selectionFilaments'), shown, draft.filaments, label('filaments'));
  }

  function renderSelection() {
    const machines = catalog.machines.filter(machine => machine.model === field('selectionModel').value);
    prune(draft.machines, machines);
    checkboxes(field('selectionMachines'), machines, draft.machines, machine => machine.imported ? `${machine.name} (imported)` : `${machine.nozzle} mm nozzle`, renderSelection);
    const processes = suitsDraft(catalog.processes);
    prune(draft.processes, processes);
    checkboxes(field('selectionProcesses'), processes, draft.processes, label('processes'));
    renderFilaments();
  }

  // --- Imported profiles ---
  const KINDS = { machine: 'machines', process: 'processes', filament: 'filaments' };
  const KIND_NAMES = { machine: 'printer', process: 'process', filament: 'filament' };

  async function renderImports() {
    let items = [];
    try { items = await request(api + '/imports'); } catch { /* shown as empty */ }
    const list = field('selectionImports');
    list.replaceChildren(...items.map(item => {
      const row = document.createElement('li');
      const text = document.createElement('span');
      const detail = document.createElement('small');
      detail.textContent = `${KIND_NAMES[item.kind]}, based on ${short(item.base)}`;
      text.append(item.name, detail);
      const remove = document.createElement('button');
      remove.type = 'button';
      remove.className = 'secondary';
      remove.textContent = 'Delete';
      remove.setAttribute('aria-label', `Delete imported profile ${item.name}`);
      remove.addEventListener('click', async () => {
        if (!confirm(`Delete the imported profile "${item.name}"? Printers stop offering it.`)) return;
        try {
          await request(`${api}/imports/${item.id}`, { method: 'DELETE' });
          draft[KINDS[item.kind]].delete(item.name);
          await reloadAfterImport();
        } catch (error) {
          message('sliceSelectionMessage', error.message, true);
        }
      });
      row.append(text, remove);
      return row;
    }));
    list.hidden = !items.length;
  }

  async function reloadAfterImport() {
    catalog = null;
    await loadCatalog();
    if (catalog) renderSelection();
    await renderImports();
  }

  field('importSliceProfiles').addEventListener('click', () => field('importSliceFile').click());
  field('importSliceFile').addEventListener('change', async event => {
    const file = event.target.files[0];
    event.target.value = '';
    if (!file) return;
    const button = field('importSliceProfiles');
    button.disabled = true;
    message('sliceSelectionMessage', `Importing ${file.name}…`);
    try {
      const body = new FormData();
      body.append('file', file);
      const { results } = await request(api + '/imports', { method: 'POST', body });
      const imported = results.filter(result => !result.error);
      const failed = results.filter(result => result.error);
      await reloadAfterImport();
      // Enable new imports that suit the chosen nozzles; Save profiles stores the choice.
      for (const result of imported.filter(result => result.kind === 'machine'))
        if (catalogIndex?.machines.get(result.name)?.model === field('selectionModel').value) draft.machines.add(result.name);
      for (const result of imported.filter(result => result.kind !== 'machine')) {
        const kind = KINDS[result.kind];
        if (catalogIndex?.[kind].get(result.name)?.compatible.some(name => draft.machines.has(name))) draft[kind].add(result.name);
      }
      renderSelection();
      const ignored = [...new Set(imported.flatMap(result => result.ignored))];
      const parts = [];
      if (imported.length) parts.push(`Imported ${imported.map(result => result.name).join(', ')}. Save profiles to use them on this printer.`);
      if (ignored.length) parts.push(`Ignored unknown settings: ${ignored.slice(0, 8).join(', ')}${ignored.length > 8 ? '…' : ''}.`);
      parts.push(...failed.map(result => `${result.file}: ${result.error}`));
      message('sliceSelectionMessage', parts.join(' '), failed.length > 0);
    } catch (error) {
      message('sliceSelectionMessage', error.message, true);
    } finally {
      button.disabled = false;
    }
  });

  async function openSelection() {
    if (!catalog && !await loadCatalog()) {
      message('sliceMessage', 'Could not load the slicer profiles.', true);
      return;
    }
    const models = [...new Set(catalog.machines.map(machine => machine.model).filter(Boolean))].sort();
    const model = selection
      ? catalogIndex.machines.get(selection.machines.find(name => catalogIndex.machines.has(name)))?.model ?? ''
      : suggestModel(models);
    const select = field('selectionModel');
    select.replaceChildren(new Option('Choose a model', ''), ...models.map(name => new Option(name, name)));
    select.value = model;
    if (selection) {
      draft.machines = new Set(selection.machines);
      draft.processes = new Set(selection.processes);
      draft.filaments = new Set(selection.filaments);
    } else if (model) applyDefaults(model);
    else for (const set of Object.values(draft)) set.clear();
    field('sliceSelectionPrinter').textContent = printer.name || 'this printer';
    field('selectionFilamentSearch').value = '';
    message('sliceSelectionMessage', '');
    renderSelection();
    renderImports();
    selectionDialog.showModal();
  }

  field('chooseSliceProfiles').addEventListener('click', openSelection);
  // The same dialog, at the part for own profiles.
  field('importOwnProfiles').addEventListener('click', async () => {
    await openSelection();
    field('importSliceProfiles').scrollIntoView({ block: 'center' });
    field('importSliceProfiles').focus();
  });
  field('selectionModel').addEventListener('change', event => { applyDefaults(event.target.value); renderSelection(); });
  field('selectionFilamentSearch').addEventListener('input', renderFilaments);
  field('laterSliceSelection').addEventListener('click', () => {
    if (!selection) localStorage.setItem('kobra-slice-later-' + printer.id, '1');
    selectionDialog.close();
  });
  field('sliceSelectionForm').addEventListener('submit', async event => {
    event.preventDefault();
    const button = field('saveSliceSelection');
    button.disabled = true;
    try {
      selection = await request(api + '/selection', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ machines: [...draft.machines], processes: [...draft.processes], filaments: [...draft.filaments] }),
      });
      previousSelection = '';
      selectionDialog.close();
      renderChoice();
    } catch (error) {
      message('sliceSelectionMessage', error.message, true);
    } finally {
      button.disabled = false;
    }
  });

  function setProject(file, project = null) {
    projectFile = project && file;
    projectForm.hidden = !project;
    renderChoice();
    if (!project) return;

    selector.value = '';
    plateSelector.replaceChildren(new Option('All plates', '0'), ...project.plates.map(plate =>
      new Option(plate.name === `Plate ${plate.number}` ? plate.name : `Plate ${plate.number}, ${plate.name}`, plate.number)));
    confirmed.checked = false;
    confirmed.required = Boolean(project.warning);
    field('sliceConfirmModel').hidden = !project.warning;
    field('sliceModelWarning').textContent = project.warning || '';
  }

  async function sendModel(file, inspect = false) {
    uploading = true;
    chooseButton.disabled = true;
    message('sliceMessage', `Uploading ${file.name}…`);
    const body = new FormData();
    body.append('file', file);
    if (selector.value) body.append('profile', selector.value);
    else if (projectFile) {
      // A 3MF project slices with its own saved settings.
      body.append('plate', plateSelector.value);
      if (confirmed.checked) body.append('confirmedPrinterModel', field('sliceModelWarning').textContent);
    } else if (selection && choice.machine.value) {
      for (const [key, select] of Object.entries(choice)) body.append(key, select.value);
    }
    // Slice options (slice-options.js) apply to STL and STEP, not to 3MF projects.
    if (!projectFile && !/\.3mf$/i.test(file.name) && window.sliceOptions && !window.sliceOptions.isEmpty()) {
      body.append('options', JSON.stringify(window.sliceOptions.read()));
    }
    try {
      const result = await request(api + (inspect ? '/project' : '/jobs'), { method: 'POST', body });
      if (inspect) setProject(file, result);
      else setProject(null);
      message('sliceMessage', inspect ? file.name : result.queued ? `Added ${file.name} to the print queue.` : '');
    } catch (error) {
      message('sliceMessage', error.message, true);
    } finally {
      uploading = false;
      chooseButton.disabled = false;
      refreshSlices();
    }
  }

  chooseButton.addEventListener('click', () => fileInput.click());
  fileInput.addEventListener('change', async () => {
    const file = fileInput.files[0];
    fileInput.value = '';
    if (!file || uploading) return;
    setProject(null);
    const name = file.name.toLowerCase();
    if (!/\.(stl|3mf|step|stp)$/.test(name) || !file.size || file.size > 100 * 1024 * 1024) {
      message('sliceMessage', 'Choose a non-empty STL, STEP or 3MF of up to 100 MB.', true);
      return;
    }
    await sendModel(file, name.endsWith('.3mf') && !name.endsWith('.gcode.3mf'));
  });

  projectForm.addEventListener('submit', event => {
    event.preventDefault();
    if (projectFile && !uploading) sendModel(projectFile);
  });

  field('editSliceProfile').addEventListener('click', async event => {
    const button = event.currentTarget;
    button.disabled = true;
    const selected = selector.value;
    try {
      const profile = await request(api + '/profiles/' + (selected || 'default'));
      editing = selected;
      field('sliceProfileName').value = selected ? profile.name : '';
      field('sliceProfileSettings').value = JSON.stringify(selected ? profile.settings : profile, null, 2);
      saveButton.textContent = selected ? 'Save changes' : 'Save new profile';
      copyButton.hidden = deleteButton.hidden = !selected;
      message('sliceProfileMessage', '');
      dialog.showModal();
    } catch (error) {
      message('sliceMessage', error.message, true);
    } finally {
      button.disabled = false;
    }
  });

  field('closeSliceProfile').addEventListener('click', () => dialog.close());
  function setSaving(value) {
    saving = value;
    saveButton.disabled = copyButton.disabled = deleteButton.disabled = field('closeSliceProfile').disabled = value;
  }
  dialog.addEventListener('cancel', event => { if (saving) event.preventDefault(); });

  field('sliceProfileForm').addEventListener('submit', async event => {
    event.preventDefault();
    let settings;
    try {
      settings = JSON.parse(field('sliceProfileSettings').value);
    } catch {
      message('sliceProfileMessage', 'Enter valid JSON settings.', true);
      return;
    }
    const update = editing && event.submitter !== copyButton;
    setSaving(true);
    try {
      const preset = await request(api + '/profiles' + (update ? '/' + editing : ''), {
        method: update ? 'PUT' : 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ name: field('sliceProfileName').value, settings })
      });
      dialog.close();
      // The next status poll also refreshes this list if a request is already in flight.
      const option = Array.from(selector.options).find(option => option.value === preset.id);
      if (option) option.textContent = preset.name;
      else selector.add(new Option(preset.name, preset.id));
      selector.value = preset.id;
      refreshSlices();
    } catch (error) {
      message('sliceProfileMessage', error.message, true);
    } finally {
      setSaving(false);
    }
  });

  deleteButton.addEventListener('click', async () => {
    if (!confirm('Delete this custom profile?')) return;
    setSaving(true);
    try {
      await request(api + '/profiles/' + editing, { method: 'DELETE' });
      dialog.close();
      Array.from(selector.options).find(option => option.value === editing)?.remove();
      refreshSlices();
    } catch (error) {
      message('sliceProfileMessage', error.message, true);
    } finally {
      setSaving(false);
    }
  });

  refreshSlices();
  setInterval(refreshSlices, 3000);
  if (window.slicePreview) window.slicePreview.changed = () => { previousJobs = ''; refreshSlices(); window.refresh?.(); };
})();
