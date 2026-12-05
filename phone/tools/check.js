// Chrome 79 compatibility check: ESLint, stylelint and a ban list for what both miss.
'use strict';
const { execFileSync } = require('child_process');
const fs = require('fs');
const path = require('path');

const root = path.join(__dirname, '..');
// "node tools/check.js <file...>" checks other files (used to prove that the check can fail).
const given = process.argv.slice(2);
const js = given.length ? given.filter((f) => f.endsWith('.js')) : ['ui/ui.js', 'preview/mock.js', 'tools/behaviour.js'];
const css = given.length ? given.filter((f) => f.endsWith('.css')) : ['ui/ui.css'];

const banned = {
  js: [/\?\./, /\?\?/, /\|\|=|&&=/, /\.at\(/, /\.replaceAll\(/, /\.replaceChildren\(/, /\bstructuredClone\b/, /Object\.hasOwn\(/, /Promise\.any\(/, /\.findLast(Index)?\(/],
  // Flexbox gap and friends are invisible to the CSS tools. Grids use "grid-gap".
  css: [/(^|[;{\s])(row-|column-)?gap\s*:/, /(^|[;{\s])inset\s*:/, /(^|[;{\s])aspect-ratio\s*:/, /:(is|where|has)\(/, /:focus-visible/, /backdrop-filter/, /@container/],
};

let failed = false;
function tool(name, args) {
  const bin = path.join(root, 'node_modules', name, name === 'eslint' ? 'bin/eslint.js' : 'bin/stylelint.mjs');
  try {
    execFileSync(process.execPath, [bin, ...args], { cwd: root, stdio: 'inherit' });
    console.log(`${name}: ok`);
  } catch (e) {
    failed = true;
    console.log(`${name}: FAILED`);
  }
}

// An ignored file must not count as a pass, hence no warnings allowed.
if (js.length) tool('eslint', ['--max-warnings', '0', ...js]);
if (css.length) tool('stylelint', css);

let hits = 0;
for (const [kind, files] of [['js', js], ['css', css]]) {
  for (const file of files) {
    // Comments may name a banned feature.
    const text = fs.readFileSync(path.resolve(root, file), 'utf8').replace(/\/\*[\s\S]*?\*\//g, (c) => c.replace(/[^\n]/g, ' '));
    text.split('\n').forEach((line, i) => {
      for (const pattern of banned[kind]) {
        if (pattern.test(line)) {
          hits++;
          console.log(`${file}:${i + 1}: banned for Chrome 79: ${pattern.source}`);
        }
      }
    });
  }
}
console.log(`ban list: ${hits ? hits + ' hits' : 'ok'}`);
process.exit(failed || hits ? 1 : 0);
