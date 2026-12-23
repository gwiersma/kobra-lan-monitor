// Translates the pages. The code and the HTML stay in English; a dictionary per language (lang/*.json) has the English
// text as its key, with {0}, {1}… where a number or a name goes. The server sends this file, with the dictionary, as
// /language.js, and only when the language is not English. Mark names of people's own things with translate="no".
(() => {
  const dictionary = window.translations;
  const NAME = /[A-Za-z]{2}/;
  const SKIP = 'script, style, code, pre, textarea, [translate="no"]';
  const ATTRIBUTES = ['title', 'aria-label', 'placeholder', 'alt', 'label'];

  const exact = new Map();
  const patterns = [];
  for (const [english, translated] of Object.entries(dictionary)) {
    if (!/\{\d\}/.test(english)) { exact.set(english, translated); continue; }
    const words = english.replace(/\{\d\}/g, '');
    const names = [...english.matchAll(/\{(\d)\}/g)].map(m => m[1]);
    const quoted = names.map(n => english.includes(`"{${n}}"`));
    // A short text around a gap must not swallow whole sentences.
    const gap = words.length >= 14 ? '([\\s\\S]*?)' : '((?:(?![.!?,] )[\\s\\S])*?(?<!\\.))';
    const source = english.split(/\{\d\}/).map(part => part.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join(gap);
    patterns.push({ regex: new RegExp(`^${source}$`), names, quoted, translated, weight: words.length });
  }
  patterns.sort((a, b) => b.weight - a.weight);   // the most specific text first

  // Returns null when there is no translation.
  function whole(text, depth) {
    const found = exact.get(text);
    if (found !== undefined) return found;
    for (const { regex, names, quoted, translated } of patterns) {
      const match = regex.exec(text);
      if (!match || match.slice(1).join('') === text) continue;
      const values = {};
      // What is between quotes is a name the user chose, the rest can be a text of its own.
      names.forEach((name, i) => { values[name] = quoted[i] || depth > 3 ? match[i + 1] : translate(match[i + 1], depth + 1); });
      return translated.replace(/\{(\d)\}/g, (_, name) => values[name] ?? '');
    }
    return null;
  }

  // Texts are often put together from parts: "Layer 3 of 10, 1.2 mm. Loading…"
  function parts(text, separator, depth) {
    const pieces = text.split(separator);
    if (pieces.length < 3) return null;
    let any = false;
    const done = pieces.map((piece, i) => {
      if (i % 2 || !NAME.test(piece)) return piece;
      const translated = core(piece, depth + 1);
      any ||= translated !== null;
      return translated ?? piece;
    });
    return any ? done.join('') : null;
  }

  function core(text, depth) {
    const found = whole(text, depth);
    if (found !== null) return found;
    if (/[^.][.:]$/.test(text)) {
      const sentence = whole(text.slice(0, -1), depth);
      if (sentence !== null) return sentence + text.slice(-1);
    }
    return (depth > 5 ? null
      : parts(text, /((?<=[.!?…]) )/, depth) ?? parts(text, /(, )/, depth)
        ?? parts(text, /((?<=:) )/, depth) ?? parts(text, /( (?=\())/, depth));
  }

  function translate(text, depth = 0) {
    if (!text || !NAME.test(text)) return text;
    const [, before, middle, after] = /^((?:\s|[,.] )*)([\s\S]*?)(\s*)$/.exec(text);
    const translated = core(middle.replace(/\s+/g, ' '), depth);
    if (translated === null) window.untranslated?.add(text);   // set it to a new Set() to see what is missing
    return translated === null ? text : before + translated + after;
  }

  // What was already translated, so a result is never translated again.
  const texts = new WeakMap();
  const attributes = new WeakMap();

  function text(node) {
    const value = node.nodeValue;
    if (texts.get(node) === value || !NAME.test(value) || node.parentElement?.closest(SKIP)) return;
    const translated = translate(value);
    texts.set(node, translated);
    if (translated !== value) node.nodeValue = translated;
  }

  function attribute(element, name) {
    const value = element.getAttribute(name);
    if (!value || element.closest('[translate="no"]')) return;
    const done = attributes.get(element) ?? {};
    if (done[name] === value) return;
    const translated = translate(value);
    attributes.set(element, { ...done, [name]: translated });
    if (translated !== value) element.setAttribute(name, translated);
  }

  function tree(node) {
    if (node.nodeType === Node.TEXT_NODE) return text(node);
    if (node.nodeType !== Node.ELEMENT_NODE) return;
    for (const name of ATTRIBUTES) attribute(node, name);
    for (const element of node.querySelectorAll('[title], [aria-label], [placeholder], [alt], [label]'))
      for (const name of ATTRIBUTES) attribute(element, name);
    const walker = document.createTreeWalker(node, NodeFilter.SHOW_TEXT);
    while (walker.nextNode()) text(walker.currentNode);
  }

  document.documentElement.lang = window.language;
  // Runs before the browser paints, so the English text is never seen.
  new MutationObserver(changes => {
    for (const change of changes) {
      if (change.type === 'characterData') text(change.target);
      else if (change.type === 'attributes') attribute(change.target, change.attributeName);
      else for (const node of change.addedNodes) tree(node);
    }
  }).observe(document.documentElement, { childList: true, subtree: true, characterData: true, attributes: true, attributeFilter: ATTRIBUTES });
  tree(document.documentElement);

  for (const name of ['confirm', 'alert']) {
    const original = window[name].bind(window);
    window[name] = message => original(translate(String(message)));
  }
  // Dates and numbers without a language of their own follow the app.
  for (const [type, names] of [[Date, ['toLocaleString', 'toLocaleDateString', 'toLocaleTimeString']], [Number, ['toLocaleString']]])
    for (const name of names) {
      const original = type.prototype[name];
      type.prototype[name] = function (locale, options) {
        return original.call(this, locale === undefined || locale.length === 0 ? window.language : locale, options);
      };
    }

  window.translate = translate;
})();
