// Shared by every page: a "Log out" button when it makes sense, and a clear warning when the
// dashboard runs without any login (auth mode "none").
(async () => {
  let info;
  try {
    const res = await fetch('/api/auth/info', { cache: 'no-store' });
    if (!res.ok) return;
    info = await res.json();
  } catch (e) { return; }

  const nav = document.querySelector('.tab-bar');
  if (info.mode === 'none') {
    const warn = document.createElement('div');
    warn.className = 'auth-warning';
    warn.setAttribute('role', 'alert');
    warn.innerHTML = '<b>No login is active.</b> Anyone who can reach this address can control the printer. ' +
      '<a href="/advanced.html#login-settings">Change this</a>';
    warn.style.cssText = 'background:#b45309;color:#fff;padding:8px 14px;font-size:0.85rem;text-align:center;line-height:1.4';
    warn.querySelector('a').style.cssText = 'color:#fff;text-decoration:underline;white-space:nowrap';
    (nav ? nav.parentNode : document.body).insertBefore(warn, nav ? nav.nextSibling : document.body.firstChild);
  }
  if (info.forcedLocal) console.warn('Auth__ForceLocal is set: single sign-on is bypassed.');

  if (info.canLogout && nav) {
    const form = document.createElement('form');
    form.method = 'post';
    form.action = '/logout';
    form.style.cssText = 'margin:0 0 0 auto;display:flex;align-items:center';
    const btn = document.createElement('button');
    btn.type = 'submit';
    btn.textContent = 'Log out';
    btn.title = info.user ? 'Logged in as ' + info.user : 'Log out';
    btn.style.cssText = 'background:none;border:1px solid var(--border);color:var(--muted);border-radius:6px;' +
      'padding:6px 10px;font:inherit;font-size:0.8rem;cursor:pointer;min-height:36px;white-space:nowrap';
    form.appendChild(btn);
    // Replace the empty spacer on the right of the tab bar (Queue page).
    const spacer = [...nav.children].find(el => el.tagName === 'DIV' && !el.className && !el.children.length);
    // Pages with the EMERGENCY STOP on the right have no room; they show it in Login & security.
    if (spacer) spacer.replaceWith(form);
  }
})();
