// Leaves out objects of the running print: a map of the bed to point at them, and the same as a list.
window.skipObjects = (() => {
  const field = id => document.getElementById(id);
  const dialog = field('skipDialog');
  const SVG = 'http://www.w3.org/2000/svg';
  let view = null;
  let chosen = new Set();
  let checkedFor = null;     // the print the button was decided for
  let sending = false;

  async function load() {
    const response = await fetch('/api/print/objects', { cache: 'no-store' });
    if (!response.ok) throw new Error('Could not read the objects of this print.');
    return response.json();
  }

  // The button only shows for a print with several objects that the app knows.
  async function follow(status) {
    const button = field('skipBtn');
    const active = status.connectionStatus === 'connected' && ['printing', 'step', 'attention'].includes(status.stateTone);
    const print = active && status.filename || null;
    if (print !== checkedFor) {
      checkedFor = print;
      button.hidden = true;
      if (dialog.open) dialog.close();
    }
    if (!print || !button.hidden || Date.now() < (follow.next ?? 0)) return;
    follow.next = Date.now() + 30000;
    try {
      const loaded = await load();
      if (checkedFor === print) button.hidden = loaded.objects.length < 2;
    } catch { /* asked again later */ }
  }

  function toggle(name) {
    if (sending || view.objects.find(item => item.name === name).skipped) return;
    if (!chosen.delete(name)) chosen.add(name);
    mark();
  }

  function mark() {
    for (const shape of field('skipMap').querySelectorAll('[data-name]')) shape.classList.toggle('chosen', chosen.has(shape.dataset.name));
    for (const box of field('skipList').querySelectorAll('input')) {
      const item = view.objects.find(object => object.name === box.value);
      box.checked = item.skipped || chosen.has(item.name);
      box.disabled = sending || item.skipped;
    }
    const left = view.objects.filter(item => !item.skipped && !chosen.has(item.name)).length;
    field('skipSend').disabled = sending || !chosen.size || !left;
    if (chosen.size && !left) say('That is everything that is left. Stop the print instead.');
    else if (!sending && field('skipStatus').dataset.kind !== 'result') say('');
  }

  function say(text, kind = '') {
    field('skipStatus').textContent = text;
    field('skipStatus').dataset.kind = kind;
  }

  function render() {
    const points = view.objects.flatMap(item => item.outline);
    const xs = points.map(point => point[0]), ys = points.map(point => point[1]);
    const bed = view.bed ?? { minX: Math.min(...xs) - 5, maxX: Math.max(...xs) + 5, minY: Math.min(...ys) - 5, maxY: Math.max(...ys) + 5 };
    const [width, height] = [bed.maxX - bed.minX, bed.maxY - bed.minY];
    const map = field('skipMap');
    map.setAttribute('viewBox', `-2 -2 ${width + 4} ${height + 4}`);
    const plate = document.createElementNS(SVG, 'rect');
    plate.setAttribute('width', width);
    plate.setAttribute('height', height);
    plate.classList.add('plate');
    // The largest first, so small objects stay on top and can be pointed at.
    const size = item => {
      const [x, y] = [0, 1].map(axis => item.outline.map(point => point[axis]));
      return (Math.max(...x) - Math.min(...x)) * (Math.max(...y) - Math.min(...y));
    };
    map.replaceChildren(plate, ...[...view.objects].sort((a, b) => size(b) - size(a)).map(item => {
      const shape = document.createElementNS(SVG, 'polygon');
      shape.setAttribute('points', item.outline.map(([x, y]) => `${x - bed.minX},${bed.maxY - y}`).join(' '));
      shape.dataset.name = item.name;
      shape.classList.toggle('skipped', item.skipped);
      const title = document.createElementNS(SVG, 'title');
      title.textContent = item.label;
      shape.append(title);
      shape.addEventListener('click', () => { say(''); toggle(item.name); });
      return shape;
    }));
    field('skipList').replaceChildren(...view.objects.map(item => {
      const label = document.createElement('label');
      const box = document.createElement('input');
      box.type = 'checkbox';
      box.value = item.name;
      box.addEventListener('change', () => { say(''); toggle(item.name); });
      const name = document.createElement('span');
      name.setAttribute('translate', 'no');
      name.textContent = item.label;
      label.append(box, name);
      if (item.skipped) {
        const note = document.createElement('small');
        note.textContent = 'skipped';
        label.append(note);
      }
      const shape = [...map.querySelectorAll('[data-name]')].find(other => other.dataset.name === item.name);
      label.addEventListener('pointerenter', () => shape.classList.add('pointed'));
      label.addEventListener('pointerleave', () => shape.classList.remove('pointed'));
      return label;
    }));
    mark();
  }

  async function open() {
    chosen = new Set();
    try {
      view = await load();
      if (view.objects.length < 2) throw new Error('The objects of this print are not known.');
      say('');
      render();
      dialog.showModal();
    } catch (error) {
      alert(error.message);
    }
  }

  async function send() {
    const names = [...chosen];
    if (!confirm(`Skip ${names.length} object${names.length === 1 ? '' : 's'}? The printer leaves ${names.length === 1 ? 'it' : 'them'} unfinished. This cannot be undone.`)) return;
    sending = true;
    say('Waiting for the printer…');
    mark();
    let result = 'Could not reach server.';
    try {
      const response = await fetch('/api/print/objects/skip', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ print: view.print, names }),
      });
      const body = await response.json().catch(() => null);
      result = response.ok ? 'Skipped. The rest of the print goes on.' : body?.error || 'Failed: no live connection to printer.';
      view = await load();
    } catch { /* the message says it */ }
    sending = false;
    chosen = new Set();
    say(result, 'result');
    if (view.objects.length) render();
    else mark();
  }

  field('skipBtn').addEventListener('click', open);
  field('skipSend').addEventListener('click', send);
  field('skipClose').addEventListener('click', () => dialog.close());
  return { follow };
})();
