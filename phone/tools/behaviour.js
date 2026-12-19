/* Runs inside the preview page (device.html with the mock). Evaluated by run-browser.js,
   so it must stay within what Chromium 79 understands. */
(async function () {
  'use strict';
  var results = [];
  var log = window.mockLog;
  var $ = function (id) { return document.getElementById(id); };
  var sleep = function (ms) { return new Promise(function (done) { setTimeout(done, ms); }); };
  var check = function (name, ok, detail) { results.push({ name: name, ok: Boolean(ok), detail: ok ? undefined : detail }); };
  var receive = function (message) { window.Panel.receive(JSON.stringify(message)); };
  var posted = function (type) { return log.filter(function (m) { return m.type === type; }); };
  var tile = function (id) { return document.querySelector('.tile[data-id="' + id + '"]'); };
  var pageName = function () { return $('page-name').textContent; };
  function pointer(node, type, x, y) {
    node.dispatchEvent(new PointerEvent(type, { bubbles: true, pointerId: 7, clientX: x || 0, clientY: y || 0 }));
  }
  function tap(node) { pointer(node, 'pointerdown', 400, 150); pointer(node, 'pointerup', 400, 150); }
  function drag(from, to) {
    var start = tile('play') || $('view');
    pointer(start, 'pointerdown', from, 150);
    pointer($('view'), 'pointermove', (from + to) / 2, 152);
    pointer($('view'), 'pointermove', to, 152);
    pointer($('view'), 'pointerup', to, 152);
  }
  var corner = function () { pointer($('hotspot'), 'pointerdown', 40, 40); pointer($('hotspot'), 'pointerup', 40, 40); };
  var fiveTaps = function () { for (var i = 0; i < 5; i++) corner(); };
  var key = function (k) { document.querySelector('#overlay [data-key="' + k + '"]').click(); };
  var type = function (digits) { digits.split('').forEach(key); };
  var overlayText = function () { return $('overlay').hidden ? '' : $('overlay').textContent; };
  var choice = function (i) { return document.querySelectorAll('#overlay .choices button')[i]; };

  for (var i = 0; i < 50 && !window.mockReady; i++) await sleep(100);
  check('mock started', window.mockReady);
  check('12 tiles, start page, 2 dots', document.querySelectorAll('.tile').length === 12 && pageName() === 'Start' && $('dots').children.length === 2);

  // press feedback and press on release
  log.length = 0;
  pointer(tile('play'), 'pointerdown', 400, 150);
  check('touch down: pressed look and haptic, nothing sent yet', tile('play').classList.contains('down') && posted('haptic').length === 1 && posted('press').length === 0);
  pointer(tile('play'), 'pointerup', 400, 150);
  check('release: one press with the button id only', posted('press').length === 1 && Object.keys(posted('press')[0]).sort().join() === 'id,seq,type' && posted('press')[0].id === 'play');
  await sleep(100);
  check('ack ok: tile flashes', tile('play').classList.contains('ok'));

  // swiping
  log.length = 0;
  drag(600, 350);
  check('swipe left: second page, no press', pageName() === 'Programme' && posted('press').length === 0, pageName());
  await sleep(200);
  check('image icon: requested once, then shown', posted('icon').length === 1 && tile('image').querySelector('img') !== null);
  drag(350, 600);
  check('swipe right: back to start', pageName() === 'Start', pageName());
  await sleep(200);
  drag(350, 600);
  check('swipe past the first page stays', pageName() === 'Start');
  await sleep(200);
  drag(400, 360);
  check('short drag: neither swipe nor press', pageName() === 'Start' && posted('press').length === 0);

  // folder
  await sleep(200);
  log.length = 0;
  tap(tile('tools'));
  check('folder opens locally with back button, no dots', pageName() === 'Werkzeuge' && !$('back').hidden && $('dots').children.length === 0 && posted('press').length === 0);
  drag(600, 300);
  check('no swiping inside a folder', pageName() === 'Werkzeuge', pageName());
  $('back').click();
  check('back button returns', pageName() === 'Start' && $('back').hidden);

  // microphone state
  tap(tile('mic'));
  await sleep(150);
  check('mic press: muted state shown', tile('mic').classList.contains('muted') && tile('mic').textContent.indexOf('STUMM') >= 0);
  tap(tile('mic'));
  await sleep(150);
  check('mic press again: live state shown', tile('mic').classList.contains('live') && tile('mic').textContent.indexOf('AN') >= 0);

  // failed action
  tap(tile('fail'));
  await sleep(150);
  check('failed ack: red tile and message', tile('fail').classList.contains('failed') && !$('toast').hidden && $('toast').textContent === 'Programm wurde nicht gefunden');

  // PC offline
  receive({ type: 'link', pc: 'offline', server: 'online' });
  log.length = 0;
  tap(tile('play'));
  check('PC offline: badge, dimmed, nothing sent', $('pc-badge').textContent === 'PC offline' && $('grid').classList.contains('offline') && posted('press').length === 0 && $('toast').textContent.indexOf('PC offline') === 0);
  check('PC offline: mic state is not claimed', !tile('mic').classList.contains('live') && !tile('mic').classList.contains('muted'));
  tap(tile('tools'));
  check('PC offline: folders still open', pageName() === 'Werkzeuge');
  $('back').click();
  receive({ type: 'link', pc: 'online', server: 'offline' });
  check('server offline: note with time of last data', $('load-note').textContent.indexOf('Server offline · Stand ') === 0, $('load-note').textContent);
  receive({ type: 'link', pc: 'online', server: 'online' });

  // agent navigation, image icon, config change
  receive({ type: 'navigate', page: 'apps' });
  await sleep(200);
  check('navigate from agent', pageName() === 'Programme');
  check('image icon: kept, not requested again', posted('icon').length === 0 && tile('image').querySelector('img') !== null, posted('icon').length);
  var request = new XMLHttpRequest();
  request.open('GET', '/preview/config.mock.json', false);
  request.send();
  var config = JSON.parse(request.responseText);
  config.accent = '#102040';
  receive(config);
  check('config change: new accent, readable text on it, page kept',
    document.documentElement.style.getPropertyValue('--accent') === '#102040' && document.documentElement.style.getPropertyValue('--on-accent') === '#ffffff' && pageName() === 'Programme');
  var hostile = JSON.parse(request.responseText);
  hostile.pages[0].buttons[0].label = '<img src=x onerror="window.pwned=1">';
  hostile.pages[0].buttons[0].icon = 'set:__proto__';
  receive(hostile);
  receive({ type: 'navigate', page: 'main' });
  await sleep(200);
  check('markup in a label stays text', !window.pwned && tile('mic').querySelector('img') === null && tile('mic').querySelector('.label').textContent.charAt(0) === '<');
  receive(JSON.parse(request.responseText));

  // keep screen on, load card
  log.length = 0;
  $('keep').click();
  check('keep screen on toggles and is reported', $('keep').getAttribute('aria-pressed') === 'true' && posted('keepScreenOn')[0].on === true);
  document.querySelector('[data-tab="pc"]').click();
  await sleep(1200); // next stats message
  check('load card shows PC values with SSD and HDD, no GPU name', ['GPU', 'SSD86 %', 'HDD49 %'].every(function (t) { return $('rows').textContent.indexOf(t) >= 0; }) && $('load-note').hidden && $('status').textContent.indexOf('5070') < 0, $('rows').textContent);
  document.querySelector('[data-tab="server"]').click();
  check('load card shows server values', $('rows').textContent.indexOf('Dienste') >= 0);

  // device admin for the display automatic
  receive({ type: 'home' });
  fiveTaps(); type('1234'); choice(1).click();
  log.length = 0;
  document.querySelector('#overlay .admin').click();
  check('display automatic asks Android for device admin', posted('requestAdmin').length === 1 && $('overlay').hidden);
  receive({ type: 'settings', agentHost: '', agentPort: 8765, chefUrl: '', hasAgentToken: true, hasChefToken: true, adminActive: true });
  check('without a status server the PC is asked for its values', posted('statsWanted').length > 0 && posted('statsWanted').pop().on === true, JSON.stringify(posted('statsWanted')));
  fiveTaps(); type('1234'); choice(1).click();
  check('once allowed, the button is gone', document.querySelector('#overlay .admin') === null);
  receive({ type: 'home' });
  check('without a status server only the clock and the PC values show', $('tabs').hidden && $('weather').hidden && $('events').hidden && $('rows').textContent.indexOf('GPU') >= 0 && $('rows').textContent.indexOf('Dienste') < 0, $('rows').textContent);
  receive({ type: 'settings', agentHost: '', agentPort: 8765, chefUrl: 'https://server.example/panel.json', hasAgentToken: true, hasChefToken: true, adminActive: true });
  check('back on the server card, no PC values are asked for', posted('statsWanted').pop().on === false);
  check('with a status server they are back', !$('tabs').hidden && !$('weather').hidden && !$('events').hidden && $('rows').textContent.indexOf('Dienste') >= 0);

  // widgets: one sandbox over its cells, buttons below stay buttons
  receive({ type: 'home' });
  var wr = new XMLHttpRequest();
  wr.open('GET', '/preview/config.mock.json', false);
  wr.send();
  var wc = JSON.parse(wr.responseText);
  wc.pages[0].buttons = window.mockWidgetLayout(wc.pages[0].buttons);
  log.length = 0;
  receive(wc);
  await sleep(800);
  var frames_ = function () { return document.querySelectorAll('.widget-frame'); };
  var box = frames_()[0] && frames_()[0].getBoundingClientRect();
  var first = tile('mic').getBoundingClientRect();
  var view = $('view').getBoundingClientRect();
  check('widget sandbox covers the full width and two rows, buttons below', frames_().length === 1 && Math.abs(box.width - view.width) < 1 && box.bottom <= first.top && box.height > first.height * 1.9 && document.querySelectorAll('.tile').length === 4, box && box.width + 'x' + box.height);
  check('widget is a sandboxed frame and reported as visible', frames_()[0].getAttribute('sandbox') === 'allow-scripts' && posted('widgetsVisible').length === 1 && posted('widgetsVisible')[0].widgets[0] === 'plugin:beispiel:status');
  receive({ type: 'state', buttons: {}, plugins: {} });
  await sleep(500);
  check('a state update keeps the widget', posted('widgetView').length === 1 && posted('widgetClose').length === 0);
  tap(tile('mic'));
  check('buttons below the widget still press', posted('press').length === 1);
  fiveTaps();
  check('PIN pad removes the widget', frames_().length === 0);
  key('cancel');
  await sleep(500);
  check('and closing it brings it back', frames_().length === 1);
  receive({ type: 'navigate', page: 'apps' });
  await sleep(500);
  check('other page: widget gone and reported', frames_().length === 0 && posted('widgetsVisible').pop().widgets.length === 0);
  receive({ type: 'navigate', page: 'main' });
  receive({ type: 'link', pc: 'offline', server: 'online' });
  await sleep(500);
  check('PC offline: no widget', frames_().length === 0);
  receive({ type: 'link', pc: 'online', server: 'online' });
  receive(JSON.parse(wr.responseText));
  await sleep(400);

  // pages that follow the app in front
  receive({ type: 'home' });
  receive({ type: 'app', page: 'apps' });
  await sleep(100);
  check('linked app: its page is shown', pageName() === 'Programme');
  receive({ type: 'app', page: null });
  check('other app: back to the start page', pageName() === 'Start');
  receive({ type: 'app', page: 'tools' });
  check('linked folder opens', pageName() === 'Werkzeuge' && !$('back').hidden);
  $('back').click();
  receive({ type: 'app', page: null });
  check('manual change wins: no jump afterwards', pageName() === 'Start');
  receive({ type: 'navigate', page: 'apps' });
  receive({ type: 'app', page: null });
  check('a page chosen by hand stays', pageName() === 'Programme');
  receive({ type: 'home' });
  fiveTaps();
  receive({ type: 'app', page: 'apps' });
  check('no switching under the PIN pad', pageName() === 'Start' && overlayText().indexOf('PIN') === 0);
  receive({ type: 'home' });
  var withPlugin = new XMLHttpRequest();
  withPlugin.open('GET', '/preview/config.mock.json', false);
  withPlugin.send();
  var pc = JSON.parse(withPlugin.responseText);
  pc.pluginPages = [{ id: 'plugin:beispiel:main', name: 'Beispiel', actions: [] }];
  receive(pc);
  receive({ type: 'navigate', page: 'plugin:beispiel:main' });
  var hadPlugin = pageName();
  receive({ type: 'app', page: 'apps' });
  check('no switching away from a plugin page', pageName() === hadPlugin);
  receive({ type: 'home' });

  // app update from the settings
  receive({ type: 'home' });
  fiveTaps(); type('1234'); choice(1).click();
  log.length = 0;
  document.querySelector('#overlay .update').click();
  await sleep(200);
  check('update button asks the native side and shows the answer', posted('update').length === 1 && document.querySelector('#overlay .actions .status').textContent === 'Die App ist aktuell.');
  receive({ type: 'home' });

  // hidden exit
  for (var t = 0; t < 4; t++) corner();
  check('4 corner taps do nothing', $('overlay').hidden);
  await sleep(3200);
  corner();
  check('5th tap after more than 3 s does nothing', $('overlay').hidden);
  await sleep(3200);
  fiveTaps();
  check('5 taps open the PIN pad', overlayText().indexOf('PIN eingeben') >= 0);
  type('9999');
  check('wrong PIN is refused', overlayText().indexOf('Falsche PIN') >= 0);
  type('1234');
  check('right PIN opens the menu', overlayText().indexOf('Menü') >= 0 && document.querySelectorAll('#overlay .choices button').length === 3);
  log.length = 0;
  choice(0).click();
  check('launcher entry is reported and closes', posted('openLauncher').length === 1 && $('overlay').hidden);
  fiveTaps(); type('1234'); choice(2).click();
  check('close app is reported', posted('closeApp').length === 1);
  receive({ type: 'home' });
  fiveTaps(); type('1234'); choice(1).click();
  var inputs = document.querySelectorAll('#overlay input');
  document.querySelector('#overlay .primary').click();
  var saved = posted('saveSettings')[0];
  check('saving with an empty token field keeps the token', inputs.length === 5 && saved && !('chefToken' in saved));
  fiveTaps(); type('1234'); choice(1).click();
  var codeInput = document.querySelectorAll('#overlay input')[2];
  var pairNow = document.querySelector('#overlay .pairing button');
  var pairText = function () { return document.querySelector('#overlay .pairing .status').textContent; };
  codeInput.value = '12';
  pairNow.click();
  check('a short code is not sent', posted('pair').length === 0 && pairText().indexOf('6 Ziffern') >= 0);
  codeInput.value = '000000';
  pairNow.click();
  check('pair sends host, port and code only', posted('pair').length === 1 && Object.keys(posted('pair')[0]).sort().join() === 'code,host,port,type');
  await sleep(200);
  check('wrong code is explained, button usable again', pairText() === 'Falscher Code.' && !pairNow.disabled);
  codeInput.value = '123456';
  pairNow.click();
  await sleep(1500);
  check('successful pairing closes the settings', $('overlay').hidden);
  receive({ type: 'link', pc: 'offline', server: 'online', unauthorized: true });
  check('refused token shows "Neu koppeln"', $('pc-badge').textContent === 'Neu koppeln');
  receive({ type: 'link', pc: 'online', server: 'online' });
  receive({ type: 'navigate', page: 'tools' });
  fiveTaps();
  receive({ type: 'home' });
  check('home closes overlay and folder', $('overlay').hidden && pageName() === 'Start');
  fiveTaps();
  for (var w = 0; w < 5; w++) type('0000');
  type('1234');
  check('5 wrong PINs lock the pad', overlayText().indexOf('Gesperrt') >= 0 && overlayText().indexOf('Menü') < 0, overlayText());
  receive({ type: 'home' });

  // long press on the clock
  receive({ type: 'home' });
  pointer($('hotspot'), 'pointerdown', 60, 40);
  await sleep(1000);
  pointer($('hotspot'), 'pointerup', 60, 40);
  await sleep(2500);
  check('a short hold does nothing', $('overlay').hidden);
  await sleep(1000);
  pointer($('hotspot'), 'pointerdown', 60, 40);
  await sleep(3200);
  check('holding the clock 3 s opens the PIN pad', overlayText().indexOf('PIN eingeben') >= 0);
  receive({ type: 'home' });
  receive({ type: 'exit' });
  check('native exit message opens the PIN pad', overlayText().indexOf('PIN eingeben') >= 0);
  receive({ type: 'home' });

  // plugin state and plugin page
  receive({ type: 'state', buttons: {}, plugins: {} });
  var conf = JSON.parse(request.responseText);
  conf.pages[0].buttons[1].hasState = true;
  conf.pluginPages = [{ id: 'plugin:beispiel:main', name: 'Beispiel', actions: ['gruss'] }];
  receive(conf);
  receive({ type: 'state', buttons: {}, plugins: { prev: { active: true, text: 'REC' } } });
  check('plugin state: button turns red with its text', tile('prev').classList.contains('muted') && tile('prev').textContent.indexOf('REC') >= 0);
  log.length = 0;
  receive({ type: 'navigate', page: 'plugin:beispiel:main' });
  await sleep(600);
  var frames = function () { return document.querySelectorAll('#plugin-frame').length; };
  check('plugin page opens in a sandbox with a back button', frames() === 1 && !$('back').hidden && pageName() === 'Beispiel' && document.getElementById('plugin-frame').getAttribute('sandbox') === 'allow-scripts');
  var sandbox = document.getElementById('plugin-frame');
  var reachable = true;
  try { reachable = Boolean(sandbox.contentWindow.document.body); } catch { reachable = false; }
  check('sandbox is a foreign origin', !reachable);
  receive({ type: 'state', buttons: {}, plugins: {} });
  check('a state update does not reload the plugin page', posted('pluginPage').length === 1 && frames() === 1);
  fiveTaps();
  check('PIN pad removes the sandbox, not just hides it', frames() === 0 && overlayText().indexOf('PIN') === 0);
  key('cancel');
  await sleep(400);
  check('closing the PIN pad brings the page back', frames() === 1);
  $('back').click();
  check('leaving destroys the sandbox and tells the agent', frames() === 0 && posted('pageClose').length >= 1 && pageName() === 'Start');
  receive({ type: 'navigate', page: 'plugin:beispiel:main' });
  receive({ type: 'link', pc: 'offline', server: 'online' });
  await sleep(300);
  check('PC offline: no sandbox', frames() === 0);
  receive({ type: 'home' });
  receive({ type: 'link', pc: 'online', server: 'online' });

  // no answer from the PC
  var native = window.DeskNative.post;
  window.DeskNative.post = function () {};
  tap(tile('next'));
  await sleep(15300);
  check('missing ack is reported', $('toast').textContent === 'Keine Antwort vom PC', $('toast').textContent);
  window.DeskNative.post = native;

  // a plugin page as a swipe page
  var base = { type: 'config', revision: 99, accent: '#3ddc97', pin: '1234', startPage: 'main',
    pages: [{ id: 'main', name: 'Start', cols: 4, rows: 3, buttons: [] }],
    pluginPages: [{ id: 'plugin:beispiel:main', name: 'Beispiel', actions: ['gruss'] }],
    swipePages: [{ page: 'plugin:beispiel:main' }, { page: 'plugin:fehlt:x', position: 1 }] };
  receive(base);
  check('swipe page has a dot, a missing plugin is skipped', $('dots').children.length === 2 && pageName() === 'Start');
  var closed = posted('pageClose').length;
  receive({ type: 'app', page: 'plugin:beispiel:main' });
  await sleep(500);
  check('the app in front selects the swipe page', pageName() === 'Beispiel' && frames() === 1 && $('back').hidden && $('dots').children[1].className === 'on');
  receive({ type: 'swipe', dir: -1 });
  check('swiping back leaves it and tells the agent', pageName() === 'Start' && frames() === 0 && posted('pageClose').length === closed + 1);
  receive({ type: 'swipe', dir: 1 });
  check('a swipe message without a plugin page does nothing', pageName() === 'Start');
  receive({ type: 'navigate', page: 'plugin:beispiel:main' });
  check('opening by button still works', pageName() === 'Beispiel' && !$('back').hidden);
  $('back').click();
  base.swipePages = [];
  receive(base);
  check('button only again: no dots', $('dots').children.length === 0);

  return results;
})()
