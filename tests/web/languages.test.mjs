// The translator (wwwroot/i18n.js), and whether every text of the pages is in the dictionaries.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import vm from 'node:vm';

const ROOT = path.resolve(import.meta.dirname, '../../wwwroot');
const dictionary = name => JSON.parse(fs.readFileSync(path.join(ROOT, 'lang', `${name}.json`), 'utf8'));

function translator(translations) {
  const window = { language: 'nl', translations, confirm() {}, alert() {} };
  const context = vm.createContext({
    window, Node: { TEXT_NODE: 3, ELEMENT_NODE: 1 }, document: { documentElement: {} }, MutationObserver: class { observe() {} },
  });
  vm.runInContext(fs.readFileSync(path.join(ROOT, 'i18n.js'), 'utf8'), context);
  return { translate: window.translate, window };
}

const sample = translator({
  Files: 'Bestanden', Ready: 'Klaar', Saved: 'Opgeslagen', 'not connected': 'niet verbonden', 'Try again.': 'Opnieuw.',
  '{0} files': '{0} bestanden', '{0} left': 'nog {0}', 'On {0}{1}': 'Op {0}{1}', 'Remove "{0}"?': '"{0}" verwijderen?',
  '{0} of {1}': '{1}: {0}', '{0} job{1} waiting.': '{0} wacht.', 'Could not save: {0}': 'Niet opgeslagen: {0}',
});

for (const [text, expected] of [
  ['Files', 'Bestanden'],
  ['  Files\n', '  Bestanden\n'],
  ['5 files', '5 bestanden'],
  ['5 files, 73.5 MB', '5 bestanden, 73.5 MB'],
  ['5 files, 1.5 h left. Try again.', '5 bestanden, nog 1.5 h. Opnieuw.'],
  ['On S1 Max, not connected', 'Op S1 Max, niet verbonden'],
  ['3 of 10', '10: 3'],
  ['2 jobs waiting.', '2 wacht.'],
  ['Could not save: Ready', 'Niet opgeslagen: Klaar'],
  ['Saved.', 'Opgeslagen.'],
  // A name the user chose is not a text of the app.
  ['Remove "Files"?', '"Files" verwijderen?'],
  // What is not known stays as it is.
  ['benchy.gcode', 'benchy.gcode'], ['PETG', 'PETG'], ['12:30', '12:30'], ['', ''],
]) test(`translates ${JSON.stringify(text)}`, () => assert.equal(sample.translate(text), expected));

test('the untranslated texts can be collected', () => {
  sample.window.untranslated = new Set();
  sample.translate('Something new');
  sample.translate('Files');
  assert.deepEqual([...sample.window.untranslated], ['Something new']);
  delete sample.window.untranslated;
});

test('a long text is translated in no time', () => {
  const { translate } = translator(dictionary('de'));
  const start = performance.now();
  translate('word, and. more: of (left) '.repeat(200));
  assert.ok(performance.now() - start < 2000);
});

// Names, examples and units that are the same everywhere.
const SAME = /^(https?:|groups=|\/|homeassistant\.local|[\d.]+( mm)?$|Kobracharmer$|Kobra |EUR$|PLA|Octo\/Klipper$|&times;|Moonraker$|OrcaSlicer 2)/;
const decode = text => text.replace(/&rarr;/g, '→').replace(/&hellip;/g, '…').replace(/&nbsp;/g, ' ').replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&#10;/g, '\n').replace(/&amp;/g, '&');

function textsOf(html) {
  const plain = html.replace(/<!--[\s\S]*?-->/g, '').replace(/<(script|style|svg|code|pre)\b[\s\S]*?<\/\1>/g, '<x>').replace(/<(\w+)\b[^>]*translate="no"[^>]*>[\s\S]*?<\/\1>/g, '<x>');
  const attributes = [...plain.matchAll(/\s(?:title|aria-label|placeholder|alt|label)="([^"]*)"/g)].map(match => match[1]);
  return [...attributes, ...plain.split(/<[^>]*>/)].map(text => decode(text).replace(/\s+/g, ' ').trim())
    .filter(text => /[A-Za-z]{2}/.test(text) && !SAME.test(text));
}

for (const page of fs.readdirSync(ROOT).filter(name => name.endsWith('.html')))
  test(`${page}: every text is in the dictionaries`, () => {
    const { translate, window } = translator(dictionary('nl'));
    window.untranslated = new Set();
    for (const text of textsOf(fs.readFileSync(path.join(ROOT, page), 'utf8'))) translate(text);
    assert.deepEqual([...window.untranslated], [], 'add these to every file in wwwroot/lang');
  });
