// Which ACE slot feeds each filament of a queued print (#25). The queue sends the mapping with the
// print start; multi-colour prints without a saved choice use the suggestion shown here.
window.aceMapping = (() => {
  const field = id => document.getElementById(id);
  const dialog = field('aceMapping');
  let jobId = null;
  let data = null;

  const slotLabel = slot => `ACE ${slot.box + 1}, slot ${slot.slot + 1}, ${slot.type || 'empty'}`
    + (slot.remaining != null && slot.type ? `, ${slot.remaining}%, about ${slot.remainingGrams} g` : '');

  async function request(url, options) {
    const response = await fetch(url, { cache: 'no-store', ...options });
    if (response.status === 204) return null;
    const body = await response.json().catch(() => null);
    if (!response.ok) throw new Error(body?.error || `Request failed (${response.status}).`);
    return body;
  }

  function message(text, failed = false) {
    field('aceMappingMessage').textContent = text;
    field('aceMappingMessage').classList.toggle('err', failed);
  }

  function render() {
    field('aceMappingIntro').textContent = !data.slots.length
      ? 'The printer reports no ACE. Slots can be chosen once it does.'
      : data.saved ? 'Your choice is saved and sent when this print starts.'
        : data.multiColour ? 'Suggested from the loaded ACE slots (same material, nearest colour). It is used when the print starts unless you save another choice.'
          : 'Single-colour prints start without a slot choice, unless you save one here.';
    field('aceMappingRows').replaceChildren(...data.filaments.map(filament => {
      const row = document.createElement('li');
      const head = document.createElement('div');
      head.className = 'filament';
      const swatch = document.createElement('span');
      swatch.className = 'swatch';
      swatch.style.background = filament.colour || 'transparent';
      head.append(swatch, `Filament ${filament.filament + 1}, ${filament.type || 'unknown'}${filament.grams ? `, ${filament.grams.toFixed(1)} g` : ''}`);

      const select = document.createElement('select');
      select.dataset.filament = filament.filament;
      select.setAttribute('aria-label', `ACE slot for filament ${filament.filament + 1}`);
      select.append(new Option('No slot', ''));
      for (const slot of data.slots) {
        const option = new Option(slotLabel(slot) + (slot.usable ? '' : ' (empty)'), `${slot.box}:${slot.slot}`);
        option.style.color = slot.usable ? '' : 'var(--muted)';
        select.append(option);
      }
      if (filament.assignment) {
        const value = `${filament.assignment.box}:${filament.assignment.slot}`;
        // A saved slot the printer doesn't report right now stays visible, so saving again keeps it.
        if (![...select.options].some(option => option.value === value))
          select.append(new Option(`ACE ${filament.assignment.box + 1}, slot ${filament.assignment.slot + 1} (not reported)`, value));
        select.value = value;
      }
      row.append(head, select);
      if (filament.warning) {
        const warning = document.createElement('div');
        warning.className = 'warning';
        warning.textContent = filament.warning;
        row.append(warning);
      }
      return row;
    }));
  }

  async function load() {
    data = await request(`/api/queue/${encodeURIComponent(jobId)}/mapping`);
    render();
  }

  async function save(assignments) {
    try {
      await request(`/api/queue/${encodeURIComponent(jobId)}/mapping`, {
        method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ assignments }),
      });
      await load();
      message(assignments ? 'Slots saved.' : 'Using the suggestion.');
      window.refresh?.();
    } catch (error) {
      message(error.message, true);
    }
  }

  field('aceMappingForm').addEventListener('submit', event => {
    event.preventDefault();
    const assignments = [...field('aceMappingRows').querySelectorAll('select')]
      .filter(select => select.value)
      .map(select => {
        const [box, slot] = select.value.split(':').map(Number);
        return { filament: Number(select.dataset.filament), box, slot };
      });
    save(assignments);
  });
  field('aceMappingAuto').addEventListener('click', () => save(null));
  field('aceMappingClose').addEventListener('click', () => dialog.close());

  return {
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
