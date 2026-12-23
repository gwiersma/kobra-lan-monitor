// Shared by every page: applies the saved theme before the first paint and fills <nav class="rail">.
// A page can hand its own controls to the rail with <div data-rail-tools>.
// The language comes from the server, so it is the same on every device. document.write: it has to be there before the page is.
document.write('<script src="/language.js"></script>');
(() => {
  const PAGES = [
    ['Print', '/', '<path d="M12 3 4 7.5v9L12 21l8-4.5v-9z"/><path d="m4 7.5 8 4.5 8-4.5M12 12v9"/>'],
    ['Queue', '/queue.html', '<path d="M4 6h16M4 12h16M4 18h10"/>'],
    ['Files', '/files.html', '<path d="M3 7a2 2 0 0 1 2-2h4l2 2.5h8a2 2 0 0 1 2 2V17a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/>'],
    ['Upkeep', '/maintenance.html', '<path d="M14.5 6.5a4 4 0 0 0-5.3 5L4 16.7 7.3 20l5.2-5.2a4 4 0 0 0 5-5.3l-2.6 2.6-2.4-.6-.6-2.4z"/>'],
    ['Settings', '/options.html', '<path d="M4 7h10M18 7h2M4 17h2M10 17h10"/><circle cx="16" cy="7" r="2"/><circle cx="8" cy="17" r="2"/>'],
  ];
  const THEMES = {
    auto: ['Automatic', '<circle cx="12" cy="12" r="8"/><path d="M12 4a8 8 0 0 1 0 16z" fill="currentColor"/>'],
    light: ['Light', '<circle cx="12" cy="12" r="4"/><path d="M12 3v2M12 19v2M3 12h2M19 12h2M5.6 5.6 7 7M17 17l1.4 1.4M5.6 18.4 7 17M17 7l1.4-1.4"/>'],
    dark: ['Dark', '<path d="M20 14.5A8 8 0 0 1 9.5 4 8 8 0 1 0 20 14.5z"/>'],
  };
  const svg = shape => `<svg viewBox="0 0 24 24" aria-hidden="true">${shape}</svg>`;

  // Hue (0-360) and chroma; petrol is what shell.css has without a scheme.
  const SCHEMES = {
    petrol: ['Petrol', 198, 0.08], ocean: ['Ocean', 250, 0.12], violet: ['Violet', 295, 0.13],
    berry: ['Berry', 345, 0.12], forest: ['Forest', 150, 0.1], graphite: ['Graphite', 250, 0.012],
  };

  let theme = 'auto', scheme = 'petrol';
  try {
    theme = localStorage.getItem('theme') || 'auto';
    scheme = localStorage.getItem('scheme') || 'petrol';
  } catch { /* private window */ }
  if (!THEMES[theme]) theme = 'auto';
  const applyTheme = () => {
    if (theme === 'auto') document.documentElement.removeAttribute('data-theme');
    else document.documentElement.setAttribute('data-theme', theme);
  };
  applyTheme();

  // A scheme is a name from the list, or a hue the user picked ("hue-120").
  const applyScheme = () => {
    const root = document.documentElement;
    const custom = /^hue-(\d{1,3})$/.exec(scheme);
    if (!custom && !SCHEMES[scheme]) scheme = 'petrol';
    if (scheme === 'petrol') return root.removeAttribute('data-scheme');
    const [, hue, chroma] = custom ? ['', Number(custom[1]) % 360, 0.12] : SCHEMES[scheme];
    root.style.setProperty('--hue', hue);
    root.style.setProperty('--chroma', chroma);
    root.setAttribute('data-scheme', scheme);
  };
  applyScheme();

  const save = (key, value) => { try { localStorage.setItem(key, value); } catch { /* private window */ } };
  // For the Appearance settings.
  window.appearance = {
    schemes: SCHEMES,
    get theme() { return theme; },
    get scheme() { return scheme; },
    setTheme(value) {
      theme = THEMES[value] ? value : 'auto';
      save('theme', theme);
      applyTheme();
      document.dispatchEvent(new Event('appearancechange'));
    },
    setScheme(value) {
      scheme = value;
      applyScheme();
      save('scheme', scheme);
      document.dispatchEvent(new Event('appearancechange'));
    },
  };
  // Another tab changed it.
  window.addEventListener('storage', event => {
    if (event.key === 'theme') { theme = THEMES[event.newValue] ? event.newValue : 'auto'; applyTheme(); }
    else if (event.key === 'scheme') { scheme = event.newValue || 'petrol'; applyScheme(); }
    else return;
    document.dispatchEvent(new Event('appearancechange'));
  });

  document.addEventListener('DOMContentLoaded', () => {
    const rail = document.querySelector('.rail');
    if (!rail) return;
    // Pages that belong to another one.
    const path = { '/index.html': '/', '/advanced.html': '/options.html', '/climate.html': '/', '/wizard.html': '/options.html' }[location.pathname] ?? location.pathname;
    rail.setAttribute('aria-label', 'Main');
    rail.innerHTML = `<a class="rail-name" href="/"><img src="/logo.svg" alt="" width="30" height="30"><span>Kobracharmer</span></a>
      <div class="rail-links">${PAGES.map(([name, href, shape]) =>
        `<a href="${href}"${href === path ? ' aria-current="page"' : ''}>${svg(shape)}${name}</a>`).join('')}</div>
      <div class="rail-foot"><button type="button" class="theme-toggle"></button></div>`;

    const tools = document.querySelector('[data-rail-tools]');
    if (tools) {
      tools.classList.add('rail-tools');
      rail.insertBefore(tools, rail.querySelector('.rail-foot'));
    }

    // Opened from the setup guide (?guide=1): a way back to it.
    const guide = new URLSearchParams(location.search).get('guide');
    if (guide) {
      const back = document.createElement('a');
      back.className = 'guide-back';
      back.href = `/wizard.html${guide === 'added' ? '?printer=added' : ''}#plate`;
      back.textContent = 'Back to the setup guide';
      document.querySelector('main')?.before(back);
    }

    const button = rail.querySelector('.theme-toggle');
    const showTheme = () => {
      const [name, shape] = THEMES[theme];
      button.innerHTML = `${svg(shape)}<span class="theme-name">${name}</span>`;
      button.title = `Theme: ${name}`;
      button.setAttribute('aria-label', button.title);
    };
    showTheme();
    document.addEventListener('appearancechange', showTheme);
    button.addEventListener('click', () => {
      const names = Object.keys(THEMES);
      window.appearance.setTheme(names[(names.indexOf(theme) + 1) % names.length]);
    });
  });
})();
