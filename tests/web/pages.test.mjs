// The pages have no build step, so nothing else notices a typing error in them. No packages needed: node --test tests/web
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import vm from 'node:vm';

const ROOT = path.resolve(import.meta.dirname, '../../wwwroot');
const read = name => fs.readFileSync(path.join(ROOT, name), 'utf8');
const pages = fs.readdirSync(ROOT).filter(name => name.endsWith('.html'));
const scripts = fs.readdirSync(ROOT).filter(name => name.endsWith('.js'));
const withoutComments = html => html.replace(/<!--[\s\S]*?-->/g, '');
const markup = html => withoutComments(html).replace(/<script\b[\s\S]*?<\/script>/g, '');
const inlineScripts = html => [...withoutComments(html).matchAll(/<script>([\s\S]*?)<\/script>/g)].map(match => match[1]);
const loaded = html => [...withoutComments(html).matchAll(/<script src="\/?([^"?]+)/g)].map(match => match[1]);

for (const name of scripts) test(`${name} can be read by a browser`, () => { new vm.Script(read(name), { filename: name }); });

for (const name of pages) {
  const html = read(name);

  test(`${name}: the scripts in the page can be read by a browser`, () => {
    for (const script of inlineScripts(html)) new vm.Script(script, { filename: name });
  });

  test(`${name}: every id is used once`, () => {
    const ids = [...markup(html).matchAll(/\sid="([^"]+)"/g)].map(match => match[1]);
    assert.deepEqual(ids.filter((id, i) => ids.indexOf(id) !== i), []);
  });

  test(`${name}: labels and descriptions point to something in the page`, () => {
    const ids = new Set([...html.matchAll(/\sid="([^"]+)"/g)].map(match => match[1]));
    const targets = [...markup(html).matchAll(/\s(?:for|aria-labelledby|aria-describedby|aria-controls)="([^"]+)"/g)].flatMap(match => match[1].split(/\s+/));
    assert.deepEqual(targets.filter(id => !ids.has(id)), []);
  });

  test(`${name}: every file it loads exists`, () => {
    const files = [...markup(html).matchAll(/<(?:link|img)\b[^>]*\s(?:href|src)="\/?([^":?#]+)/g)].map(match => match[1]);
    assert.deepEqual([...files, ...loaded(html)].filter(file => !fs.existsSync(path.join(ROOT, file)) && file !== 'language.js'), []);
  });

  test(`${name}: has the icon of the app`, () => assert.match(html, /<link rel="icon" type="image\/png" href="\/favicon\.png\?v=\d+">/));

  test(`${name}: links to pages of the app lead somewhere`, () => {
    const links = [...markup(html).matchAll(/<a\b[^>]*\shref="\/([^":?#]*\.html)(?:\?[^"#]*)?(?:#([^"]+))?"/g)];
    for (const [, page, section] of links) {
      assert.ok(pages.includes(page), `${page} does not exist`);
      if (section) assert.match(read(page), new RegExp(`(id|data-step)="${section}"`), `${page}#${section}`);
    }
  });

  test(`${name}: buttons call a function that exists`, () => {
    const code = [...loaded(html).filter(file => scripts.includes(file)).map(read), ...inlineScripts(html)].join('\n');
    const called = [...html.matchAll(/\son(?:click|change|input|submit)="(?:event\.preventDefault\(\);\s*)?(?:return )?([A-Za-z_$][\w$]*)\(/g)].map(match => match[1]);
    const missing = [...new Set(called)].filter(name => name !== 'if' && !new RegExp(`function ${name}\\b|(?:const|let|var) ${name}\\b|window\\.${name} =`).test(code));
    assert.deepEqual(missing, []);
  });

  test(`${name}: every picture and icon button has a name for a screen reader`, () => {
    for (const [tag] of markup(html).matchAll(/<img\b[^>]*>/g)) assert.match(tag, /\salt="/, tag);
    for (const [whole, attributes, content] of markup(html).matchAll(/<button\b([^>]*)>([\s\S]*?)<\/button>/g)) {
      const text = content.replace(/<svg[\s\S]*?<\/svg>/g, '').replace(/<[^>]+>/g, '').trim();
      assert.ok(text || /aria-label(ledby)?=|title=|\sid=/.test(attributes), whole.slice(0, 160));   // with an id, a script fills it
    }
  });
}

test('texts are not read back from the page: they can be in another language', () => {
  for (const name of [...scripts, ...pages])
    assert.doesNotMatch(read(name), /(?:textContent|innerText)(?:\.includes\(|\.startsWith\(| ?[!=]==? ?['"`][A-Za-z])/, name);
});
