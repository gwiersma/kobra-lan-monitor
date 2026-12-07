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
  const labels = { waiting: 'Waiting', slicing: 'Slicing', done: 'Added to print queue', failed: 'Failed' };
  let editing = '';
  let rendering = false;
  let uploading = false;
  let saving = false;
  let previousJobs = '';
  let previousProfiles = '';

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
      const { available, info, jobs: items, profiles } = await request(api);
      field('builtInSlicer').hidden = !available && !items.length && !uploading;
      field('sliceControls').hidden = !available;
      chooseButton.disabled = uploading;
      if (available) {
        field('sliceBundle').textContent = `Anycubic profile bundle ${info.profileVersion}`;
        field('sliceUpdate').hidden = !info.availableProfileVersion;
        field('sliceUpdate').textContent = info.availableProfileVersion
          ? `Anycubic profile bundle ${info.availableProfileVersion} is available in Slicer Next ${info.availablePackageVersion}. Rebuild the slicer sidecar to use it.`
          : '';
        const profileList = JSON.stringify(profiles);
        if (profileList !== previousProfiles) {
          const selected = selector.value;
          const options = profiles.map(profile => new Option(profile.name, profile.id));
          selector.replaceChildren(selector.options[0], ...options);
          if (profiles.some(profile => profile.id === selected)) selector.value = selected;
          previousProfiles = profileList;
        }
      }
      const jobList = JSON.stringify(items);
      if (jobList !== previousJobs) {
        const rows = items.map(job => {
          const row = document.createElement('li');
          row.textContent = `${job.fileName} · ${labels[job.status]}${job.error ? ' · ' + job.error : ''}`;
          return row;
        });
        jobs.replaceChildren(...rows);
        previousJobs = jobList;
      }
    } catch {
      field('sliceControls').hidden = true;
      field('builtInSlicer').hidden = !jobs.children.length && !uploading;
    } finally {
      rendering = false;
    }
  }

  chooseButton.addEventListener('click', () => fileInput.click());
  fileInput.addEventListener('change', async () => {
    const file = fileInput.files[0];
    fileInput.value = '';
    if (!file || uploading) return;
    if (!file.name.toLowerCase().endsWith('.stl') || !file.size || file.size > 100 * 1024 * 1024) {
      message('sliceMessage', 'Choose a non-empty STL of up to 100 MB.', true);
      return;
    }
    uploading = true;
    chooseButton.disabled = true;
    message('sliceMessage', `Uploading ${file.name}…`);
    const body = new FormData();
    body.append('file', file);
    body.append('profile', selector.value);
    try {
      await request(api + '/jobs', { method: 'POST', body });
      message('sliceMessage', '');
    } catch (error) {
      message('sliceMessage', error.message, true);
    } finally {
      uploading = false;
      chooseButton.disabled = false;
      refreshSlices();
    }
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
})();
