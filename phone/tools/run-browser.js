// Drives a headless Chromium over the DevTools protocol against the local preview.
//   node tools/run-browser.js <browser.exe> [--shots <dir>]
// Needs the preview server (npm run preview). The browser cannot reach anything but 127.0.0.1.
'use strict';
const { spawn } = require('child_process');
const fs = require('fs');
const os = require('os');
const path = require('path');

const [browser, ...rest] = process.argv.slice(2);
const shots = rest[0] === '--shots' ? path.resolve(rest[1]) : null;
const base = 'http://127.0.0.1:8790/ui/device.html';
const sleep = (ms) => new Promise((done) => setTimeout(done, ms));

async function main() {
  const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'deskpanel-browser-'));
  const child = spawn(browser, [
    '--headless', '--disable-gpu', '--remote-debugging-port=0', `--user-data-dir=${profile}`,
    '--no-first-run', `--lang=${process.env.DESKPANEL_TEST_LANG || 'de'}`, '--disable-extensions', '--disable-background-networking', '--disable-component-update',
    '--disable-sync', '--hide-scrollbars',
    // The widget sandbox stays in the page's process: touch input sent over CDP does not reach a frame that
    // Chrome has moved into a process of its own.
    '--disable-features=IsolateSandboxedIframes',
    '--proxy-server=127.0.0.1:9', '--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1',
    '--proxy-bypass-list=127.0.0.1', 'about:blank',
  ], { stdio: 'ignore' });

  try {
    const portFile = path.join(profile, 'DevToolsActivePort');
    for (let i = 0; i < 100 && !fs.existsSync(portFile); i++) await sleep(100);
    await sleep(200);
    const port = fs.readFileSync(portFile, 'utf8').split('\n')[0];
    const targets = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
    const socket = new WebSocket(targets.find((t) => t.type === 'page').webSocketDebuggerUrl);
    await new Promise((done, fail) => { socket.onopen = done; socket.onerror = fail; });

    let id = 0;
    const waiting = new Map();
    const problems = [];
    socket.onmessage = (event) => {
      const m = JSON.parse(event.data);
      if (m.id) {
        const [done, fail] = waiting.get(m.id);
        waiting.delete(m.id);
        if (m.error) fail(new Error(m.error.message)); else done(m.result);
      } else if (m.method === 'Runtime.exceptionThrown') {
        const d = m.params.exceptionDetails;
        problems.push('exception: ' + ((d.exception && d.exception.description) || d.text));
      } else if (m.method === 'Log.entryAdded' && m.params.entry.level === 'error') {
        problems.push(`log: ${m.params.entry.text} ${m.params.entry.url || ''}`);
      }
    };
    const send = (method, params = {}) => new Promise((done, fail) => {
      waiting.set(++id, [done, fail]);
      socket.send(JSON.stringify({ id, method, params }));
    });
    const evaluate = async (expression) => {
      const r = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
      if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception.description);
      return r.result.value;
    };
    const open = async (query, width = 720, height = 360, scale = 3) => {
      await send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: scale, mobile: false });
      await send('Page.navigate', { url: base + (query ? '?' + query : '') });
      for (let i = 0; i < 100; i++) {
        await sleep(100);
        if (await evaluate(`location.search === ${JSON.stringify(query ? '?' + query : '')} && window.mockReady === true`).catch(() => false)) break;
      }
      await evaluate('document.fonts.ready.then(() => true)');
      await sleep(700); // let the toast, slide and first stats settle
    };

    await send('Page.enable');
    await send('Runtime.enable');
    await send('Log.enable');
    console.log((await send('Browser.getVersion')).product);

    await open('');
    const results = await evaluate(fs.readFileSync(path.join(__dirname, 'behaviour.js'), 'utf8'));
    for (const r of results) console.log(`${r.ok ? 'ok  ' : 'FAIL'} ${r.name}${r.detail ? ' (' + r.detail + ')' : ''}`);
    let failed = results.filter((r) => !r.ok).length;

    // Real touch input, so that hit areas, touch-action and gesture cancelling count too.
    await open('');
    await send('Emulation.setTouchEmulationEnabled', { enabled: true });
    const touch = (type, x, y) => send('Input.dispatchTouchEvent', { type, touchPoints: type === 'touchEnd' ? [] : [{ x, y }] });
    const tapAt = async (x, y) => { await touch('touchStart', x, y); await sleep(30); await touch('touchEnd'); await sleep(120); };
    const centre = (selector) => evaluate(`(() => { const r = document.querySelector(${JSON.stringify(selector)}).getBoundingClientRect(); return [r.x + r.width / 2, r.y + r.height / 2]; })()`);
    const swipe = async (from, to) => {
      await touch('touchStart', from, 180);
      for (let i = 1; i <= 8; i++) { await touch('touchMove', from + (to - from) * i / 8, 182); await sleep(16); }
      await touch('touchEnd');
      await sleep(300);
    };
    const touchCheck = async (name, expression) => {
      const ok = await evaluate(expression);
      console.log(`${ok ? 'ok  ' : 'FAIL'} touch: ${name}`);
      if (!ok) failed++;
    };
    const presses = `window.mockLog.filter((m) => m.type === 'press').length`;
    await tapAt(...await centre('.tile[data-id="play"]'));
    await touchCheck('tap on a tile presses once', `${presses} === 1`);
    await swipe(600, 330);
    await touchCheck('swipe changes the page without pressing', `document.getElementById('page-name').textContent === 'Programme' && ${presses} === 1`);
    await swipe(330, 600);
    await touchCheck('swipe back', `document.getElementById('page-name').textContent === 'Start'`);
    await tapAt(...await centre('.tile[data-id="tools"]'));
    await tapAt(...await centre('#back'));
    await touchCheck('folder and back button', `document.getElementById('page-name').textContent === 'Start' && document.getElementById('back').hidden`);
    await tapAt(...await centre('[data-tab="pc"]'));
    await touchCheck('load card tab', `document.getElementById('rows').textContent.indexOf('GPU') >= 0`);
    await tapAt(...await centre('#keep'));
    await touchCheck('keep screen on', `document.getElementById('keep').getAttribute('aria-pressed') === 'true'`);
    for (let i = 0; i < 5; i++) await tapAt(20, 20);
    await touchCheck('5 taps top left open the PIN pad', `!document.getElementById('overlay').hidden && document.getElementById('overlay').textContent.indexOf('PIN') === 0`);
    for (const digit of '1234') await tapAt(...await centre(`#overlay [data-key="${digit}"]`));
    await touchCheck('typed PIN opens the menu', `document.querySelectorAll('#overlay .choices button').length === 3`);
    // The button inside the widget's sandbox can only be reached with real input.
    await open('widget=1');
    await send('Emulation.setTouchEmulationEnabled', { enabled: true });
    await sleep(500);
    const spot = await evaluate(`(() => { const r = document.querySelector('.widget-frame').getBoundingClientRect(); return [r.right - 60, r.y + r.height / 2]; })()`);
    await tapAt(...spot);
    await sleep(400);
    await touchCheck('button inside the widget triggers its action', `window.mockLog.some((m) => m.type === 'widgetAction' && m.action === 'gruss')`);
    await send('Emulation.setTouchEmulationEnabled', { enabled: false });

    // Layout: nothing may be cut off, in any state and at three sizes.
    const scenes = ['', 'tab=pc', 'open=page2', 'open=folder', 'pc=offline&tab=pc', 'server=offline', 'pc=connecting&server=connecting',
      'data=nulls', 'data=empty', 'unpaired=1', 'mic=muted', 'widget=1', 'grid=6x4', 'grid=8x6', 'pc=offline&open=folder', 'open=plugin', 'plugin=active', 'open=pin', 'open=menu', 'open=settings'];
    const layout = `(() => {
      const found = [];
      const box = (n) => n.getBoundingClientRect();
      const visible = (n) => n.offsetParent !== null || n.getClientRects().length > 0;
      const status = document.getElementById('status');
      if (status.scrollHeight > status.clientHeight + 1) found.push('status column overflows');
      if (document.getElementById('load-note') && box(document.getElementById('load-note')).bottom > innerHeight + 1) found.push('load card below screen');
      const events = document.getElementById('events');
      if (events.scrollHeight > events.clientHeight + 1) found.push('calendar lines cut off');
      // No text under 3 mm (17px of 360px screen height).
      const smallest = 17 * Math.min(innerHeight / 360, innerWidth / 720) - 0.1;
      const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
      for (let t = walker.nextNode(); t; t = walker.nextNode()) {
        const p = t.parentElement;
        if (p.tagName === 'SCRIPT' || !t.textContent.trim() || !visible(p)) continue;
        if (parseFloat(getComputedStyle(p).fontSize) < smallest) found.push('text under 3 mm: ' + t.textContent.trim());
      }
      for (const n of document.querySelectorAll('.tile .sub, #tabs button, .row .value, .row .name, #keep, #pc-badge, #weather .more, #load-note, #events .when, #clock, #date, .keys button, .menu button, .settings button, .settings .hint')) {
        if (!visible(n)) continue;
        const r = box(n);
        if (n.scrollWidth > n.clientWidth + 1 && n.clientWidth > 0) found.push('truncated: ' + (n.id || n.textContent));
        if (r.right > innerWidth + 1 || r.bottom > innerHeight + 1) found.push('off screen: ' + (n.id || n.textContent));
      }
      // Tile content must fit its tile; labels may only be shortened on dense grids.
      for (const tile of document.querySelectorAll('.tile')) {
        const t = box(tile);
        for (const child of tile.children) {
          if (!visible(child)) continue;
          const c = box(child);
          if (c.top < t.top - 0.5 || c.bottom > t.bottom + 0.5) found.push('does not fit in tile: ' + tile.textContent);
          if (child.className === 'label' && !document.querySelector('#grid.dense') && child.scrollHeight > child.clientHeight + 2) found.push('label cut: ' + child.textContent);
        }
      }
      return found;
    })()`;
    for (const [width, height] of [[720, 360], [823, 411], [640, 320], [720, 336], [672, 360]]) {
      for (const scene of scenes) {
        await open(scene, width, height);
        const found = await evaluate(layout);
        if (found.length) {
          failed++;
          console.log(`FAIL layout ${width}x${height} ${scene || 'main'}: ${found.join('; ')}`);
        }
      }
      console.log(`layout ${width}x${height}: ${scenes.length} states checked`);
    }

    if (shots) {
      fs.mkdirSync(shots, { recursive: true });
      const list = [['01-main', ''], ['02-pc-offline', 'pc=offline&tab=pc'], ['03-folder', 'open=folder'], ['04-pin-pad', 'open=pin'],
        ['05-pc-values-mic-muted', 'tab=pc&mic=muted'], ['06-server-offline', 'server=offline'], ['07-data-missing', 'data=nulls'],
        ['08-second-page', 'open=page2'], ['09-menu', 'open=menu'], ['10-settings', 'open=settings'], ['11-action-failed', 'press=fail'], ['14-grid-8x6', 'grid=8x6'], ['15-plugin-page', 'open=plugin'], ['17-widget', 'widget=1'], ['12-with-nav-bar-672x360', '', 672, 360], ['13-with-status-bar-720x336', '', 720, 336]];
      for (const [name, query, width, height] of list) {
        await open(query, width, height);
        const shot = await send('Page.captureScreenshot', { format: 'png' });
        fs.writeFileSync(path.join(shots, name + '.png'), Buffer.from(shot.data, 'base64'));
      }
      console.log(`${list.length} screenshots in ${shots}`);
    }

    for (const p of [...new Set(problems)]) console.log('FAIL ' + p);
    failed += problems.length;
    console.log(`${results.length} behaviour checks, ${failed} failures`);
    await send('Browser.close').catch(() => {});
    process.exitCode = failed ? 1 : 0;
  } finally {
    await sleep(500);
    child.kill();
    try { fs.rmSync(profile, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 }); } catch (e) { console.log('temp profile left in ' + profile); }
  }
}

main().catch((e) => { console.error(e); process.exit(1); });
