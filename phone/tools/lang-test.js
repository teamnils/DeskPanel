// Regression test for the phone language choice: runs lang.js with a fake window, no browser needed.
const assert = require('assert');
const fs = require('fs');
const path = require('path');
const vm = require('vm');

const source = fs.readFileSync(path.join(__dirname, '../ui/lang.js'), 'utf8');

function load({ native, storage, navigatorLanguage = 'en-US' }) {
  const posted = [];
  const window = { console };
  if (native) window.DeskNative = { language: () => native.language, systemLanguage: () => native.system, post: (m) => posted.push(JSON.parse(m)) };
  if (storage) window.localStorage = storage;
  const document = { documentElement: {} };
  vm.runInNewContext(source, { window, document, navigator: { language: navigatorLanguage }, console });
  return { lang: window.DeskLang, posted, document };
}

// The app has no WebView storage: the choice must come from the native side.
let r = load({ native: { language: 'en', system: 'de' } });
assert.strictEqual(r.lang.language(), 'en');
assert.strictEqual(r.lang.t('Speichern'), 'Save');

r = load({ native: { language: 'de', system: 'en' } });
assert.strictEqual(r.lang.language(), 'de');
assert.strictEqual(r.lang.t('Speichern'), 'Speichern');

// Automatic follows the phone: German for de, English for everything else.
assert.strictEqual(load({ native: { language: 'auto', system: 'de' } }).lang.language(), 'de');
assert.strictEqual(load({ native: { language: 'auto', system: 'fr' } }).lang.language(), 'en');

// Browser preview without a bridge: localStorage, then navigator.language.
const store = { v: null, getItem() { return this.v; }, setItem(k, v) { this.v = v; } };
r = load({ storage: store, navigatorLanguage: 'de-DE' });
assert.strictEqual(r.lang.language(), 'de');
r.lang.choose('en');
assert.strictEqual(store.v, 'en');
assert.strictEqual(load({ storage: store, navigatorLanguage: 'de-DE' }).lang.language(), 'en');

// A broken storage must not break the page.
const broken = { getItem() { throw new Error('denied'); }, setItem() { throw new Error('denied'); } };
assert.strictEqual(load({ storage: broken, navigatorLanguage: 'de' }).lang.language(), 'de');

// choose() tells the app, so notifications and update messages follow.
r = load({ native: { language: 'auto', system: 'en' } });
r.lang.choose('de');
assert.deepStrictEqual(r.posted, [{ type: 'setLanguage', language: 'de' }]);

// Every text used in ui.js exists in the English table.
const ui = fs.readFileSync(path.join(__dirname, '../ui/ui.js'), 'utf8');
const missing = [];
for (const m of ui.matchAll(/\bt\('((?:[^'\\]|\\.)*)'/g)) {
  const key = m[1].replace(/\\'/g, "'");
  if (!(key in r.lang.table)) missing.push(key);
}
assert.deepStrictEqual(missing, [], 'missing English texts');
console.log('lang-test ok');
