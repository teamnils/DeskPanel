/* Stands in for the native side in the browser preview. Also runs in Chromium 79.
   Scenario from the query string:
   ?pc=offline|connecting &server=offline &data=nulls|empty &mic=muted &tab=pc &keep=1
   &open=folder|page2|pin|menu|settings &press=fail &unpaired=1 */
(function () {
  'use strict';

  var query = new URLSearchParams(location.search);
  var link = { pc: query.get('pc') || 'online', server: query.get('server') || 'online' };
  var mic = { mic: query.get('mic') === 'muted' };
  var log = [];

  function send(message) { window.Panel.receive(JSON.stringify(message)); }

  function load(url) {
    var request = new XMLHttpRequest();
    request.open('GET', url, false); // preview only: keeps the start order simple
    request.send();
    return JSON.parse(request.responseText);
  }

  function pad2(n) { return String(n).padStart(2, '0'); }

  // Move the sample dates so that they are always upcoming.
  function shiftedPanel() {
    var panel = load('/preview/panel.mock.json');
    var base = panel.generated_at.slice(0, 10).split('-').map(Number);
    var now = new Date();
    var days = Math.round((new Date(now.getFullYear(), now.getMonth(), now.getDate()) - new Date(base[0], base[1] - 1, base[2])) / 86400000);
    panel.calendar.forEach(function (event) {
      var p = event.start.slice(0, 10).split('-').map(Number);
      var moved = new Date(p[0], p[1] - 1, p[2] + days);
      var date = moved.getFullYear() + '-' + pad2(moved.getMonth() + 1) + '-' + pad2(moved.getDate());
      if (event.start.length > 10) {
        // Keep the timed sample event two hours ahead so it never drops out during a review.
        var soon = new Date(Math.max(Date.now() + 7200000, new Date(date + event.start.slice(10)).getTime()));
        event.start = soon.toISOString();
      } else {
        event.start = date;
      }
    });
    if (query.get('data') === 'nulls') {
      panel.weather = null;
      panel.calendar = null;
      panel.server.cpu_temp_c = null;
      panel.server.disks = null;
      panel.services = null;
    }
    if (query.get('data') === 'empty') panel.calendar = [];
    return panel;
  }

  var tickCount = 0;
  function stats() {
    tickCount++;
    var wave = function (base, amount) { return base + amount * Math.sin(tickCount / 3 + base); };
    send({
      type: 'stats',
      format: 2,
      cpu: { load: wave(14, 6), temp: wave(52, 3), clock: 4800 },
      gpu: { name: 'Example GPU 9999', load: wave(7, 4), temp: wave(41, 2), vramUsedMb: 2150, vramTotalMb: 12282, power: 38 },
      ram: { usedGb: 14.2, totalGb: 31.1 },
      ssd: { usedGb: 1602, totalGb: 1862 },
      hdd: { usedGb: 687, totalGb: 1397 },
    });
  }

  // A stand-in for an uploaded image icon.
  function sampleImage() {
    var canvas = document.createElement('canvas');
    canvas.width = canvas.height = 96;
    var g = canvas.getContext('2d');
    g.fillStyle = '#6d5bd0';
    g.fillRect(8, 8, 80, 80);
    g.fillStyle = '#fff';
    g.beginPath();
    g.arc(48, 48, 22, 0, 2 * Math.PI);
    g.fill();
    return canvas.toDataURL('image/png').split(',')[1];
  }

  // The sandbox of a plugin page: an iframe that, like the second WebView, can only post action ids.
  var frame = null;
  var frameTimer = null;
  var greetings = 0;
  function frameData() {
    if (frame) frame.contentWindow.postMessage({ deskData: { name: 'Vorschau', count: greetings, last: greetings ? 'Hallo!' : '', time: new Date().toLocaleTimeString('de-DE') } }, '*');
  }
  function destroyFrame() {
    clearInterval(frameTimer);
    if (frame) frame.remove();
    frame = null;
  }
  function createFrame(message) {
    destroyFrame();
    frame = document.createElement('iframe');
    frame.id = 'plugin-frame';
    frame.setAttribute('sandbox', 'allow-scripts');
    var r = message.rect;
    frame.style.cssText = 'position:absolute;border:0;left:' + r.x + 'px;top:' + r.y + 'px;width:' + r.width + 'px;height:' + r.height + 'px';
    frame.srcdoc = message.html;
    frame.onload = frameData;
    document.body.appendChild(frame);
    frameTimer = setInterval(frameData, 1000);
  }
  window.addEventListener('message', function (e) {
    if (!frame || e.source !== frame.contentWindow || !e.data) return;
    if (e.data.deskInput) { log.push({ type: 'pageInput', input: e.data.deskInput }); return; }
    if (e.data.deskSwipe) { send({ type: 'swipe', dir: e.data.deskSwipe }); return; }
    if (typeof e.data.deskAction !== 'string') return;
    log.push({ type: 'pageAction', action: e.data.deskAction });
    greetings++;
    frameData();
  });

  function widgetLayout(buttons) {
    var below = buttons.slice(0, 4).map(function (b, i) { return Object.assign({}, b, { pos: 8 + i }); });
    return [{ id: 'w1', pos: 0, label: '', widget: 'plugin:beispiel:status', w: 4, h: 2 }].concat(below);
  }
  window.mockWidgetLayout = widgetLayout;

  // One iframe per widget, standing in for the small WebViews.
  var widgets = {};
  function widgetData(frameNode) {
    frameNode.contentWindow.postMessage({ deskData: { count: greetings, last: greetings ? 'Hallo, Vorschau!' : '', time: new Date().toLocaleTimeString('de-DE') } }, '*');
  }
  function createWidget(message) {
    var node = document.createElement('iframe');
    node.className = 'widget-frame';
    node.setAttribute('sandbox', 'allow-scripts');
    node.dataset.widget = message.widget;
    var r = message.rect;
    node.style.cssText = 'position:absolute;border:0;border-radius:12px;left:' + r.x + 'px;top:' + r.y + 'px;width:' + r.width + 'px;height:' + r.height + 'px';
    node.srcdoc = message.html;
    node.onload = function () { widgetData(node); };
    document.body.appendChild(node);
    widgets[message.key] = node;
  }
  setInterval(function () { Object.keys(widgets).forEach(function (k) { widgetData(widgets[k]); }); }, 1000);
  window.addEventListener('message', function (e) {
    Object.keys(widgets).forEach(function (key) {
      var node = widgets[key];
      if (e.source !== node.contentWindow || !e.data || typeof e.data.deskAction !== 'string') return;
      log.push({ type: 'widgetAction', widget: node.dataset.widget, action: e.data.deskAction });
      greetings++;
      widgetData(node);
    });
  });

  function tap(node) {
    if (!node) return;
    ['pointerdown', 'pointerup'].forEach(function (type) {
      node.dispatchEvent(new PointerEvent(type, { bubbles: true, pointerId: 1 }));
    });
    if (!node.classList.contains('tile')) node.click();
  }

  function openScenario(config) {
    var open = query.get('open');
    if (query.get('tab') === 'pc') document.querySelector('[data-tab="pc"]').click();
    if (open === 'folder') tap(document.querySelector('.tile[data-id="tools"]'));
    if (open === 'page2') send({ type: 'navigate', page: 'apps' });
    if (open === 'plugin') send({ type: 'navigate', page: 'plugin:beispiel:main' });
    if (query.get('plugin') === 'active') send({ type: 'state', buttons: mic, plugins: { tools: { active: true, text: 'REC' } } });
    if (open === 'pin' || open === 'menu' || open === 'settings') {
      var corner = document.getElementById('hotspot');
      for (var i = 0; i < 5; i++) corner.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, pointerId: 2 }));
    }
    if (open === 'menu' || open === 'settings') {
      String(config.pin).split('').forEach(function (digit) {
        document.querySelector('#overlay [data-key="' + digit + '"]').click();
      });
    }
    if (open === 'settings') document.querySelectorAll('#overlay .choices button')[1].click();
    if (query.get('press') === 'fail') tap(document.querySelector('.tile[data-id="fail"]'));
  }

  function start() {
    var config = load('/preview/config.mock.json');
    // ?widget=1: the example widget over two rows with ordinary buttons below.
    if (query.get('widget')) config.pages[0].buttons = widgetLayout(config.pages[0].buttons);
    // ?grid=8x6 fills the start page with that many buttons.
    var size = (query.get('grid') || '').split('x').map(Number);
    if (size.length === 2) {
      var source = config.pages[0].buttons;
      config.pages[0].cols = size[0];
      config.pages[0].rows = size[1];
      config.pages[0].buttons = Array.from({ length: size[0] * size[1] }, function (unused, i) {
        return Object.assign({}, source[i % source.length], { id: i < source.length ? source[i].id : 'extra' + i, pos: i });
      });
    }
    send({ type: 'link', pc: link.pc, server: link.server });
    send({ type: 'device', keepScreenOn: query.get('keep') === '1' });
    send({ type: 'settings', agentHost: '', agentPort: 8765, chefUrl: 'http://server.example/panel.json', hasAgentToken: true, hasChefToken: true, adminActive: query.get('admin') === '1' });
    if (!query.get('unpaired')) {
      send({ type: 'config', revision: config.revision, accent: query.get('accent') ? '#' + query.get('accent') : config.accent, pin: config.pin, startPage: config.startPage, pages: config.pages, pluginPages: [{ id: 'plugin:beispiel:main', name: 'Beispiel', actions: ['gruss'] }] });
    }
    send({ type: 'panel', data: shiftedPanel(), fetchedAt: Date.now() - (link.server === 'offline' ? 420000 : 0) });
    if (link.pc === 'online' && !query.get('unpaired')) {
      send({ type: 'state', buttons: mic });
      stats();
      setInterval(stats, 1000);
    }
    openScenario(config);
    window.mockReady = true;
  }

  window.mockLog = log;
  window.DeskNative = {
    post: function (json) {
      var message = JSON.parse(json);
      log.push(message);
      if (message.type === 'ready') setTimeout(start, 0);
      if (message.type === 'press') {
        setTimeout(function () {
          var failed = message.id === 'fail';
          send({ type: 'ack', id: message.id, seq: message.seq, ok: !failed, error: failed ? 'Programm wurde nicht gefunden' : undefined });
          if (message.id === 'mic') {
            mic.mic = !mic.mic;
            send({ type: 'state', buttons: mic });
          }
        }, 40);
      }
      if (message.type === 'pair') {
        setTimeout(function () {
          send({ type: 'pairResult', ok: message.code === '123456', error: message.code === '123456' ? undefined : 'wrong_code' });
        }, 80);
      }
      if (message.type === 'update') setTimeout(function () { send({ type: 'updateStatus', text: 'Die App ist aktuell.' }); }, 60);
      if (message.type === 'widgetHtml') {
        var source = new XMLHttpRequest();
        source.open('GET', '/preview/widget.html', false);
        source.send();
        setTimeout(function () { send({ type: 'widget', widget: message.widget, html: source.responseText }); }, 40);
      }
      if (message.type === 'widgetView') createWidget(message);
      if (message.type === 'widgetClose' && widgets[message.key]) {
        widgets[message.key].remove();
        delete widgets[message.key];
      }
      if (message.type === 'pluginPage') {
        var request = new XMLHttpRequest();
        request.open('GET', '/preview/plugin-page.html', false);
        request.send();
        setTimeout(function () { send({ type: 'pluginPage', page: message.page, html: request.responseText }); }, 60);
      }
      if (message.type === 'pluginView') createFrame(message);
      if (message.type === 'pluginClose') destroyFrame();
      if (message.type === 'icon') setTimeout(function () { send({ type: 'icon', ref: message.ref, png: sampleImage() }); }, 60);
    },
  };
})();
