// Local preview of the phone UI. Listens on 127.0.0.1 only and serves a fixed list of files.
'use strict';
const http = require('http');
const fs = require('fs');
const path = require('path');

const phone = path.join(__dirname, '..');
const ui = path.join(phone, 'ui');
const port = Number(process.env.PORT) || 8790;
const types = {
  '.html': 'text/html; charset=utf-8', '.css': 'text/css; charset=utf-8', '.js': 'text/javascript; charset=utf-8',
  '.json': 'application/json; charset=utf-8', '.woff2': 'font/woff2',
};

const files = {
  '/': path.join(__dirname, 'preview.html'),
  '/preview/mock.js': path.join(__dirname, 'mock.js'),
  // The example plugin's real page.
  '/preview/widget.html': path.join(phone, '..', 'plugins', 'beispiel', 'widget.html'),
  '/preview/plugin-page.html': path.join(phone, '..', 'plugins', 'beispiel', 'page.html'),
  '/preview/panel.mock.json': path.join(__dirname, 'panel.mock.json'),
  '/preview/config.mock.json': path.join(__dirname, 'config.mock.json'),
  '/ui/ui.css': path.join(ui, 'ui.css'),
  '/ui/ui.js': path.join(ui, 'ui.js'),
  '/ui/lang.js': path.join(ui, 'lang.js'),
};
for (const name of fs.readdirSync(path.join(ui, 'fonts')).filter((f) => f.endsWith('.woff2'))) {
  files['/ui/fonts/' + name] = path.join(ui, 'fonts', name);
}

// Built the same way the Android build will build it (see BRIDGE.md).
const icons = () => 'window.LUCIDE=' + fs.readFileSync(path.join(phone, '..', 'shared', 'icons', 'lucide.json'), 'utf8') + ';';
// The shipped index.html knows nothing about the mock; it is added here.
const device = () => fs.readFileSync(path.join(ui, 'index.html'), 'utf8')
  .replace('<script src="ui.js"></script>', '<script src="/preview/mock.js"></script>\n  <script src="ui.js"></script>');

http.createServer((request, response) => {
  const route = new URL(request.url, 'http://127.0.0.1').pathname;
  let body;
  let type;
  if (route === '/ui/device.html') [body, type] = [device(), types['.html']];
  else if (route === '/ui/icons.js') [body, type] = [icons(), types['.js']];
  else if (Object.prototype.hasOwnProperty.call(files, route)) [body, type] = [fs.readFileSync(files[route]), types[path.extname(files[route])]];
  if (body === undefined) {
    response.writeHead(404).end('not found');
    return;
  }
  response.writeHead(200, { 'Content-Type': type, 'Cache-Control': 'no-store' }).end(body);
}).listen(port, '127.0.0.1', () => console.log(`preview: http://127.0.0.1:${port}/`));
