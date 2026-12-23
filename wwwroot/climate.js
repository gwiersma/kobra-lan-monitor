// Humidity and temperature inside each ACE over time. Two charts, each with its own scale.
(() => {
  const $ = id => document.getElementById(id);
  const NS = 'http://www.w3.org/2000/svg';
  const HEIGHT = 220, LEFT = 40, RIGHT = 8, TOP = 10, BOTTOM = 26;
  const GAP = 20 * 60e3; // a longer silence (app or printer off) breaks the line
  const CHARTS = [
    { field: 'humidity', name: 'Humidity', unit: '%', floor: 0, step: 20, least: 60, limits: [[25, 'dry'], [40, 'time to dry']] },
    { field: 'temperature', name: 'Temperature', unit: ' °C', floor: 0, step: 20, least: 60, limits: [] },
  ];
  let hours = 24, data = null, request = 0;

  const el = (name, attributes = {}, text) => {
    const node = document.createElementNS(NS, name);
    for (const [key, value] of Object.entries(attributes)) node.setAttribute(key, value);
    if (text != null) node.textContent = text;
    return node;
  };
  const html = (name, className, text) => {
    const node = document.createElement(name);
    if (className) node.className = className;
    if (text != null) node.textContent = text;
    return node;
  };
  const clock = time => new Date(time).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
  const day = time => new Date(time).toLocaleDateString([], { weekday: 'short', day: 'numeric', month: 'short' });
  const moment = time => `${day(time)} ${clock(time)}`;

  function dryingBands(samples, to) {
    const bands = [];
    samples.forEach((sample, i) => {
      if (!sample.drying) return;
      const next = samples[i + 1]?.time ?? to;
      const end = next - sample.time > GAP ? sample.time : next;
      const last = bands.at(-1);
      if (last && last[1] === sample.time) last[1] = end; else bands.push([sample.time, end]);
    });
    return bands;
  }

  function timeTicks(from, to, width) {
    const step = hours <= 24 ? (width < 520 ? 6 : 3) : hours <= 72 ? 12 : 24;
    const tick = new Date(from);
    tick.setHours(0, 0, 0, 0);
    const ticks = [];
    for (; tick <= to; tick.setHours(tick.getHours() + step)) if (tick >= from) ticks.push(tick.getTime());
    const room = Math.max(1, Math.ceil(ticks.length / Math.max(2, Math.floor(width / 84))));
    return ticks.filter((_, i) => i % room === 0);
  }

  function draw(host, chart, samples, from, to) {
    const width = Math.max(260, host.clientWidth);
    const points = samples.filter(sample => sample[chart.field] != null);
    const values = points.map(sample => sample[chart.field]);
    const top = Math.max(chart.least, Math.ceil((Math.max(...values, 0) + 1) / chart.step) * chart.step);
    const x = time => LEFT + (time - from) / (to - from) * (width - LEFT - RIGHT);
    const y = value => TOP + (1 - (value - chart.floor) / (top - chart.floor)) * (HEIGHT - TOP - BOTTOM);

    const svg = el('svg', { viewBox: `0 0 ${width} ${HEIGHT}`, tabindex: 0, role: 'img',
      'aria-label': `${chart.name}: now ${values.at(-1)}${chart.unit}, lowest ${Math.min(...values)}, highest ${Math.max(...values)}. Use the arrow keys to read values.` });
    for (const [start, end] of dryingBands(samples, to))
      svg.append(el('rect', { class: 'band', x: x(start), y: TOP, width: Math.max(2, x(end) - x(start)), height: HEIGHT - TOP - BOTTOM }));
    for (let value = chart.floor; value <= top; value += chart.step) {
      svg.append(el('line', { class: 'grid', x1: LEFT, x2: width - RIGHT, y1: y(value), y2: y(value) }));
      svg.append(el('text', { x: LEFT - 8, y: y(value) + 4, 'text-anchor': 'end' }, value));
    }
    for (const [value, name] of chart.limits) {
      svg.append(el('line', { class: 'limit', x1: LEFT, x2: width - RIGHT, y1: y(value), y2: y(value) }));
    }
    for (const tick of timeTicks(from, to, width))
      svg.append(el('text', { x: x(tick), y: HEIGHT - 6, 'text-anchor': x(tick) < LEFT + 20 ? 'start' : x(tick) > width - 30 ? 'end' : 'middle' },
        hours <= 24 ? clock(tick) : hours <= 72 && new Date(tick).getHours() ? clock(tick) : new Date(tick).toLocaleDateString([], { weekday: 'short', day: 'numeric' })));

    let path = '';
    points.forEach((point, i) => {
      const start = i === 0 || point.time - points[i - 1].time > GAP;
      path += `${start ? 'M' : 'L'}${x(point.time).toFixed(1)} ${y(point[chart.field]).toFixed(1)}`;
    });
    svg.append(el('path', { class: 'line', d: path }));
    for (const [value, name] of chart.limits)
      svg.append(el('text', { class: 'limit-name', x: width - RIGHT - 8, y: y(value) - 5, 'text-anchor': 'end' }, `${name}, ${value}%`));

    const cross = el('line', { class: 'cross', y1: TOP, y2: HEIGHT - BOTTOM, visibility: 'hidden' });
    const dot = el('circle', { class: 'dot', r: 5, visibility: 'hidden' });
    svg.append(cross, dot);
    const last = points.at(-1);
    const tip = html('div', 'tip');
    tip.hidden = true;
    let shown = points.length - 1;
    const rest = () => {
      cross.setAttribute('visibility', 'hidden');
      tip.hidden = true;
      dot.setAttribute('visibility', 'visible');
      dot.setAttribute('cx', x(last.time));
      dot.setAttribute('cy', y(last[chart.field]));
    };
    const show = index => {
      shown = Math.min(points.length - 1, Math.max(0, index));
      const point = points[shown], px = x(point.time);
      cross.setAttribute('visibility', 'visible');
      cross.setAttribute('x1', px);
      cross.setAttribute('x2', px);
      dot.setAttribute('cx', px);
      dot.setAttribute('cy', y(point[chart.field]));
      tip.replaceChildren(html('b', '', `${point[chart.field]}${chart.unit}`), `${moment(point.time)}${point.drying ? ', drying' : ''}`);
      tip.hidden = false;
      tip.style.left = `${Math.min(width - tip.offsetWidth, Math.max(0, px < width / 2 ? px + 12 : px - tip.offsetWidth - 12))}px`;
    };
    host.onpointermove = event => {
      const time = from + (event.clientX - host.getBoundingClientRect().left - LEFT) / (width - LEFT - RIGHT) * (to - from);
      let best = 0;
      points.forEach((point, i) => { if (Math.abs(point.time - time) < Math.abs(points[best].time - time)) best = i; });
      show(best);
    };
    host.onpointerdown = host.onpointermove;
    host.onpointerleave = rest;
    svg.addEventListener('blur', rest);
    svg.addEventListener('keydown', event => {
      const move = { ArrowLeft: -1, ArrowRight: 1 }[event.key];
      if (!move) return;
      event.preventDefault();
      show(tip.hidden ? points.length - 1 : shown + move);
    });
    host.replaceChildren(svg, tip);
    rest();
  }

  function render() {
    if (!data) return;
    const from = Date.parse(data.from), to = Date.parse(data.to);
    $('printerLine').textContent = data.printer ? `Air inside the ACE of ${data.printer}` : 'No active printer';
    $('note').textContent = data.units.length ? '' : 'No readings yet. The app stores one every five minutes while the printer is connected.';
    const open = new Set([...document.querySelectorAll('.unit details[open]')].map(node => node.dataset.unit));
    const plots = [];
    $('units').replaceChildren(...data.units.map(unit => {
      const samples = unit.samples.map(sample => ({ ...sample, time: Date.parse(sample.at) }));
      const section = html('section', 'unit');
      section.append(html('h2', '', `ACE ${unit.id + 1}`));
      for (const chart of CHARTS) {
        const values = samples.map(sample => sample[chart.field]).filter(value => value != null);
        if (!values.length) continue;
        const panel = html('div', 'panel');
        const head = html('div', 'chart-head');
        head.append(html('h3', '', chart.name), html('strong', '', `${values.at(-1)}${chart.unit}`),
          html('span', '', `lowest ${Math.min(...values)}${chart.unit}, highest ${Math.max(...values)}${chart.unit}`));
        const plot = html('div', 'plot');
        panel.append(head, plot);
        if (samples.some(sample => sample.drying)) {
          const key = html('p', 'key');
          key.append(html('i'), 'The ACE was drying');
          panel.append(key);
        }
        section.append(panel);
        plots.push([plot, chart, samples]);
      }
      const details = html('details');
      details.dataset.unit = unit.id;
      details.open = open.has(String(unit.id));
      const table = html('table');
      table.innerHTML = '<thead><tr><th scope="col">Time</th><th scope="col">Humidity</th><th scope="col">Temperature</th><th scope="col">Drying</th></tr></thead>';
      const body = html('tbody');
      for (const sample of [...samples].reverse()) {
        const row = html('tr');
        row.append(...[moment(sample.time), sample.humidity == null ? '' : `${sample.humidity}%`,
          sample.temperature == null ? '' : `${sample.temperature} °C`, sample.drying ? 'Yes' : 'No'].map(text => html('td', '', text)));
        body.append(row);
      }
      table.append(body);
      const readings = html('div', 'readings');
      readings.append(table);
      details.append(html('summary', '', 'Show the readings as a table'), readings);
      section.append(details);
      return section;
    }));
    // The width is only known once the panels are on the page.
    for (const [plot, chart, samples] of plots) draw(plot, chart, samples, from, to);
  }

  async function load() {
    const mine = ++request;
    try {
      const res = await fetch(`/api/climate?hours=${hours}`, { cache: 'no-store' });
      if (!res.ok) throw new Error();
      const answer = await res.json();
      if (mine !== request) return;
      data = answer;
      render();
    } catch {
      if (mine === request) $('note').textContent = 'Could not load the readings. Trying again in a minute.';
    }
  }

  function choose(value) {
    hours = value;
    document.querySelectorAll('.ranges button').forEach(button => button.setAttribute('aria-pressed', Number(button.dataset.hours) === hours));
    load();
  }
  document.querySelector('.ranges').addEventListener('click', event => {
    if (event.target.dataset.hours) choose(Number(event.target.dataset.hours));
  });
  let resizing;
  window.addEventListener('resize', () => { clearTimeout(resizing); resizing = setTimeout(render, 150); });
  // Don't redraw under the pointer.
  setInterval(() => { if (!document.hidden && !document.querySelector('.plot:hover, .plot svg:focus')) load(); }, 60000);
  choose(24);
})();
