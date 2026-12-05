// usage: node build-icons.js <extracted package dir> <out dir>
const fs = require('fs'), path = require('path');
const [src, out] = process.argv.slice(2);
const dir = path.join(src, 'icons');
const icons = {};
for (const file of fs.readdirSync(dir).filter(f => f.endsWith('.svg')).sort()) {
  const svg = fs.readFileSync(path.join(dir, file), 'utf8');
  const inner = svg.slice(svg.indexOf('>', svg.indexOf('<svg')) + 1, svg.lastIndexOf('</svg>'))
    .replace(/\s*\n\s*/g, '').trim();
  if (/<script|<foreignObject|on\w+=|href=/i.test(inner)) throw new Error('unexpected content in ' + file);
  icons[file.slice(0, -4)] = inner;
}
fs.writeFileSync(path.join(out, 'lucide.json'), JSON.stringify(icons));
fs.copyFileSync(path.join(src, 'LICENSE'), path.join(out, 'LICENSE-lucide.txt'));
const version = JSON.parse(fs.readFileSync(path.join(src, 'package.json'))).version;
const missing = ['mic','mic-off','skip-back','play','skip-forward','volume-1','volume-2','volume-x','lock','activity','globe','file-text','check','folder','arrow-left'].filter(n => !icons[n]);
console.log('lucide', version, 'icons:', Object.keys(icons).length, 'missing:', missing.join(',') || 'none');
