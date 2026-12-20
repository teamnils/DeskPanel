/* DeskPanel UI. Runs in Android System WebView 79: ES2019 syntax only.
   All networking is native; see ../BRIDGE.md for the messages. */
(function () {
  'use strict';

  var $ = function (id) { return document.getElementById(id); };
  var state = {
    link: { pc: 'connecting', server: 'connecting' },
    config: null, panel: null, fetchedAt: null, stats: null, mic: {}, icons: {}, settings: {},
    tab: 'server', pageId: null, folders: [], keep: false,
    plugins: {}, looks: {}, slot: null, // what plugins want shown
    autoPage: null, // the page that is shown only because its app is in front
  };
  // The plugin page that was requested or is shown; null if none.
  var pluginView = null;
  // Widgets: built documents by id (null: requested), the shown sandboxes by button id.
  var widgetDocs = {};
  var widgetViews = {};
  var widgetsReported = '';
  var widgetTimer = null;
  var hidden = false; // the app is not on the screen: the native plugin views are gone
  var seq = 0;
  var pending = new Map();
  var toastTimer = null;
  var gesture = null;

  var t = window.DeskLang.t;

  function post(message) {
    if (window.DeskNative) window.DeskNative.post(JSON.stringify(message));
  }

  // A script error goes to the PC's phone log (at most a few a minute), so that it can be found without a cable.
  var errorMinute = 0;
  var errorCount = 0;
  window.addEventListener('error', function (e) {
    var minute = Math.floor(Date.now() / 60000);
    if (minute !== errorMinute) { errorMinute = minute; errorCount = 0; }
    if (++errorCount > 5) return;
    var where = String(e.filename || '').split('/').pop() + ':' + e.lineno + ':' + e.colno;
    post({ type: 'jsError', text: String(e.message) + ' (' + where + ')' + (e.error && e.error.stack ? '\n' + String(e.error.stack).slice(0, 900) : '') });
  });

  function el(tag, className, text) {
    var node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = text;
    return node;
  }

  function clear(node) { node.textContent = ''; }

  function icon(name) {
    var svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    var attributes = {
      viewBox: '0 0 24 24', fill: 'none', stroke: 'currentColor', 'stroke-width': '2',
      'stroke-linecap': 'round', 'stroke-linejoin': 'round', 'aria-hidden': 'true',
    };
    Object.keys(attributes).forEach(function (key) { svg.setAttribute(key, attributes[key]); });
    // Only markup from the bundled set ever gets here, never text from the network.
    var set = window.LUCIDE || {};
    svg.innerHTML = Object.prototype.hasOwnProperty.call(set, name) ? set[name] : '';
    return svg;
  }

  function isNumber(value) { return typeof value === 'number' && isFinite(value); }
  function round(value) { return Math.round(value) || 0; } // never "-0"
  function pad2(n) { return String(n).padStart(2, '0'); }
  function clockText(date) { return pad2(date.getHours()) + ':' + pad2(date.getMinutes()); }

  /* ---------- clock, weather, calendar ---------- */

  var shownMinute = '';
  function tick() {
    var now = new Date();
    var time = clockText(now);
    var key = now.toDateString() + time;
    if (key === shownMinute) return;
    shownMinute = key;
    $('clock').textContent = time;
    $('date').textContent = now.toLocaleDateString(window.DeskLang.locale(), { weekday: 'long', day: 'numeric', month: 'long' });
    renderEvents();
  }

  // WMO weather codes (assumed to be what the server sends).
  function weatherKind(code, day) {
    var sun = day === false ? 'moon' : 'sun';
    var partly = day === false ? 'cloud-moon' : 'cloud-sun';
    if (code === 0) return [t('Klar'), sun];
    if (code === 1) return [t('Meist klar'), sun];
    if (code === 2) return [t('Teils bewölkt'), partly];
    if (code === 3) return [t('Bedeckt'), 'cloud'];
    if (code === 45 || code === 48) return [t('Nebel'), 'cloud-fog'];
    if (code >= 51 && code <= 57) return [t('Nieselregen'), 'cloud-drizzle'];
    if (code >= 61 && code <= 67) return [t('Regen'), 'cloud-rain'];
    if (code >= 71 && code <= 77) return [t('Schnee'), 'cloud-snow'];
    if (code >= 80 && code <= 82) return [t('Schauer'), 'cloud-rain'];
    if (code === 85 || code === 86) return [t('Schneeschauer'), 'cloud-snow'];
    if (code >= 95 && code <= 99) return [t('Gewitter'), 'cloud-lightning'];
    return ['', 'cloud'];
  }

  function renderWeather() {
    var box = $('weather');
    var w = state.panel && state.panel.weather;
    clear(box);
    box.className = state.link.server === 'offline' ? 'stale' : '';
    if (!w) {
      box.appendChild(el('span', 'empty', state.panel ? t('Keine Wetterdaten') : t('Wetter …')));
      return;
    }
    var kind = weatherKind(w.code, w.is_day);
    box.appendChild(icon(kind[1]));
    box.appendChild(el('span', 'temp', isNumber(w.temp) ? round(w.temp) + '°' : '–'));
    var more = el('span', 'more');
    more.appendChild(el('div', null, kind[0]));
    if (isNumber(w.min) && isNumber(w.max)) more.appendChild(el('div', null, t('{0}° bis {1}°', round(w.min), round(w.max))));
    box.appendChild(more);
  }

  function parseStart(event) {
    var text = String(event.start || '');
    var dateOnly = /^(\d{4})-(\d\d)-(\d\d)$/.exec(text);
    // new Date("2026-12-06") would mean UTC midnight, so build local dates by hand.
    var date = dateOnly ? new Date(+dateOnly[1], +dateOnly[2] - 1, +dateOnly[3]) : new Date(text);
    if (isNaN(date.getTime())) return null;
    return { date: date, allDay: Boolean(dateOnly) || event.all_day === true, title: String(event.title || '') };
  }

  function upcoming(list) {
    var now = new Date();
    var today = new Date(now.getFullYear(), now.getMonth(), now.getDate());
    return list.map(function (e) { return e ? parseStart(e) : null; })
      .filter(function (e) {
        // End times are unknown, so a timed event stays for one hour after it started.
        return e && (e.allDay ? e.date >= today : e.date.getTime() >= now.getTime() - 3600000);
      })
      .sort(function (a, b) { return a.date - b.date; })
      .slice(0, 3);
  }

  function renderEvents() {
    var list = $('events');
    clear(list);
    list.className = state.link.server === 'offline' ? 'stale' : '';
    var calendar = state.panel && state.panel.calendar;
    if (!Array.isArray(calendar)) {
      list.appendChild(el('li', 'empty', state.panel ? t('Kein Kalender') : ''));
      return;
    }
    var events = upcoming(calendar);
    if (!events.length) list.appendChild(el('li', 'empty', t('Keine Termine')));
    var now = new Date();
    var today = new Date(now.getFullYear(), now.getMonth(), now.getDate());
    events.forEach(function (e) {
      var day = new Date(e.date.getFullYear(), e.date.getMonth(), e.date.getDate());
      var distance = Math.round((day - today) / 86400000);
      var when;
      var what = e.title;
      if (distance <= 0) {
        when = e.allDay ? t('Heute') : clockText(e.date);
      } else {
        // Short, to leave room for the title: weekday within a week, date after that.
        when = distance === 1 ? t('Morgen')
          : distance < 7 ? e.date.toLocaleDateString(window.DeskLang.locale(), { weekday: 'short' }).replace('.', '')
            : e.date.getDate() + '.' + (e.date.getMonth() + 1) + '.';
        if (!e.allDay) what = clockText(e.date) + ' ' + what;
      }
      var item = el('li');
      item.appendChild(el('span', 'when', when));
      item.appendChild(el('span', 'what', what));
      list.appendChild(item);
    });
  }

  /* ---------- load card ---------- */

  function share(used, total) {
    return isNumber(used) && isNumber(total) && total > 0 ? used / total * 100 : null;
  }

  function percentText(value) { return isNumber(value) ? round(value) + ' %' : '–'; }

  function row(name, percent, text, warn, reason) {
    var node = el('div', 'row' + (warn ? ' warn' : ''));
    if (reason) node.addEventListener('click', function () { toast(name + ': ' + reason); });
    node.appendChild(el('span', 'name', name));
    var meter = el('span', isNumber(percent) ? 'meter' : '');
    if (isNumber(percent)) {
      var fill = el('i');
      fill.style.width = Math.max(0, Math.min(100, percent)) + '%';
      meter.appendChild(fill);
    }
    node.appendChild(meter);
    node.appendChild(el('span', 'value', text));
    return node;
  }

  function loadRow(name, load, temp, reason) {
    var text = percentText(load) + (isNumber(temp) ? ' · ' + round(temp) + '°' : '');
    return row(name, load, text, (isNumber(load) && load >= 95) || (isNumber(temp) && temp >= 85), reason);
  }

  function fillRow(name, percent, reason) {
    return row(name, percent, percentText(percent), isNumber(percent) && percent >= 90, reason);
  }

  function serverRows(rows) {
    var server = (state.panel && state.panel.server) || {};
    var ram = server.ram || {};
    var disks = Array.isArray(server.disks) ? server.disks : [];
    rows.appendChild(loadRow('CPU', server.cpu_percent, server.cpu_temp_c));
    rows.appendChild(fillRow('RAM', share(ram.used, ram.total)));
    // Up to two disks, in the server's order; the card has no room for more.
    var shown = disks.filter(Boolean).slice(0, 2);
    (shown.length ? shown : [{}]).forEach(function (d, i) {
      rows.appendChild(fillRow(String(d.label || (i ? 'Disk 2' : 'Disk')).slice(0, 7), share(d.used, d.total)));
    });
    var services = state.panel && state.panel.services;
    var known = services && isNumber(services.online) && isNumber(services.total);
    rows.appendChild(row(t('Dienste'), null, known ? services.online + ' / ' + services.total : '–', known && services.online < services.total));
  }

  // The status server is optional: without a URL, weather, calendar and the server card disappear.
  function applyServer() {
    var configured = state.settings.chefUrl !== '';
    if (configured === $('tabs').hidden) state.tab = configured ? 'server' : 'pc';
    $('weather').hidden = $('events').hidden = $('tabs').hidden = !configured;
    $('status').classList.toggle('no-server', !configured);
    // The tab may just have changed: the PC only sends its values while they are asked for.
    post({ type: 'statsWanted', on: state.tab === 'pc' });
    renderLoad();
  }

  /* Why a PC value is missing; the agent sends a short code per row. */
  var STATS_FORMAT = 2;
  var REASONS = {
    noAdmin: 'Agent läuft ohne Administratorrechte',
    noDriver: 'Sensortreiber PawnIO fehlt am PC',
    noSensor: 'Sensor nicht verfügbar',
    noGpu: 'Keine unterstützte Grafikkarte',
    noDisk: 'Kein Laufwerk dieser Art',
    unsupported: 'Auf diesem System nicht unterstützt',
    wait: 'Sensor antwortet noch nicht',
    error: 'Sensorfehler, siehe Diagnose am PC'
  };

  function outdated() { return Boolean(state.stats) && state.stats.format !== STATS_FORMAT; }

  function reasonFor(key) {
    var s = state.stats;
    if (!s) return t('Noch keine Werte vom PC');
    if (!s.format) return t('PC-Agent ist veraltet, bitte am PC aktualisieren');
    if (s.format > STATS_FORMAT) return t('Diese App ist veraltet, bitte aktualisieren');
    var code = (s.why || {})[key];
    return code ? t(REASONS[code] || 'Sensor nicht verfügbar') : '';
  }

  function joined(first, second) {
    var a = reasonFor(first), b = reasonFor(second);
    if (!b || a === b) return a;
    return a ? a + ' · ' + t('Temperatur') + ': ' + b : t('Temperatur') + ': ' + b;
  }

  function pcRows(rows) {
    var s = state.stats || {};
    var cpu = s.cpu || {};
    var gpu = s.gpu || {};
    var ram = s.ram || {};
    rows.appendChild(loadRow('CPU', cpu.load, cpu.temp, state.link.pc === 'online' ? joined('cpu', 'cpuTemp') : ''));
    rows.appendChild(loadRow('GPU', gpu.load, gpu.temp, state.link.pc === 'online' ? joined('gpu', 'gpuTemp') : ''));
    rows.appendChild(fillRow('RAM', share(ram.usedGb, ram.totalGb), state.link.pc === 'online' ? reasonFor('ram') : ''));
    // Offline there is nothing to show anyway, and the note needs the line.
    if (state.link.pc === 'online' && !outdated()) rows.appendChild(fillRow('VRAM', share(gpu.vramUsedMb, gpu.vramTotalMb), reasonFor('vram')));
    var ssd = s.ssd || {};
    var hdd = s.hdd || {};
    rows.appendChild(fillRow('SSD', share(ssd.usedGb, ssd.totalGb), state.link.pc === 'online' ? reasonFor('ssd') : ''));
    rows.appendChild(fillRow('HDD', share(hdd.usedGb, hdd.totalGb), state.link.pc === 'online' ? reasonFor('hdd') : ''));
  }

  function renderLoad() {
    var rows = $('rows');
    var note = $('load-note');
    var server = state.tab === 'server';
    var link = server ? state.link.server : state.link.pc;
    var name = server ? 'Server' : 'PC';
    clear(rows);
    note.textContent = '';
    note.className = '';
    Array.prototype.forEach.call($('tabs').children, function (button) {
      button.setAttribute('aria-pressed', String(button.dataset.tab === state.tab));
    });

    if (server) serverRows(rows); else pcRows(rows);
    rows.className = link === 'online' ? '' : 'stale';

    if (link === 'offline') {
      note.className = 'warn';
      note.textContent = t('{0} offline', name) + (server && state.fetchedAt ? t(' · Stand {0}', clockText(new Date(state.fetchedAt))) : '');
    } else if (link === 'connecting') {
      note.textContent = t('Verbinde …');
    } else if (server) {
      var services = state.panel && state.panel.services;
      var down = services && Array.isArray(services.list)
        ? services.list.filter(function (x) { return x && x.up === false; }).map(function (x) { return x.name; }) : [];
      if (down.length) {
        note.className = 'warn';
        note.textContent = t('Ausgefallen: {0}', down.join(', '));
      }
    } else if (outdated()) {
      // Visible without a tap: one side needs an update.
      note.className = 'warn';
      note.textContent = state.stats.format > STATS_FORMAT ? t('App aktualisieren') : t('PC-Agent aktualisieren');
    }
    // The PC tab has one row more and uses the note's line for it.
    note.hidden = !server && !note.textContent;
  }

  /* ---------- macropad ---------- */

  function pages() { return (state.config && state.config.pages) || []; }
  function findPage(id) { return pages().filter(function (p) { return p.id === id; })[0] || null; }

  /* The swipe order: the normal pages, plus the plugin pages the user made swipe pages. A plugin that
     is disabled or missing is not in pluginPages and therefore simply skipped. */
  function swipePages() {
    var list = pages().filter(function (p) { return !p.folder; });
    var extra = ((state.config && state.config.swipePages) || []).filter(function (s) { return pluginPage(s.page); });
    var entry = function (s) {
      var p = pluginPage(s.page);
      return { id: p.id, name: p.name, plugin: true, buttons: [] };
    };
    extra.filter(function (s) { return !s.position; }).forEach(function (s) { list.push(entry(s)); });
    extra.filter(function (s) { return s.position; })
      .sort(function (a, b) { return a.position - b.position; })
      .forEach(function (s) { list.splice(s.position - 1, 0, entry(s)); });
    return list;
  }

  function isSwipePage(id) { return swipePages().some(function (p) { return p.id === id; }); }

  function indexOfCurrent(list) {
    var page = currentPage();
    return list.map(function (p) { return p.id; }).indexOf(page && page.id);
  }

  function swipeTo(step) {
    var list = swipePages();
    var next = indexOfCurrent(list) + step;
    if (state.folders.length || next < 0 || next >= list.length) return false;
    state.pageId = list[next].id;
    state.autoPage = null; // chosen by hand
    renderPad();
    slide($('grid'), step > 0 ? '30%' : '-30%');
    return true;
  }

  function pluginPage(id) {
    var list = (state.config && state.config.pluginPages) || [];
    return list.filter(function (p) { return p.id === id; })[0] || null;
  }

  function currentPage() {
    var id = state.folders.length ? state.folders[state.folders.length - 1] : state.pageId;
    var plugin = pluginPage(id);
    if (plugin) return { id: plugin.id, name: plugin.name, plugin: true, buttons: [] };
    return findPage(id) || swipePages()[0] || pages()[0] || null;
  }

  function iconFor(button) {
    var look = state.looks[button.id];
    var ref = look && look.icon ? 'set:' + look.icon : button.icon;
    if (!ref) return null;
    if (ref.indexOf('set:') === 0) {
      var name = ref.slice(4);
      if (name === 'mic' && state.mic[button.id] === true) name = 'mic-off';
      return icon(name);
    }
    if (state.icons[ref]) {
      var image = el('img');
      image.alt = '';
      image.src = state.icons[ref];
      return image;
    }
    if (state.icons[ref] === undefined && state.link.pc === 'online') {
      state.icons[ref] = null; // asked once
      post({ type: 'icon', ref: ref });
    }
    return icon('image');
  }

  function tile(button) {
    var node = el('button', 'tile' + (button.target ? ' local' : ''));
    node.type = 'button';
    node.dataset.id = button.id;
    var look = state.looks[button.id] || {};
    var color = look.color || button.color || '';
    if (/^#[0-9a-f]{6}$/i.test(color)) node.style.color = color;
    var picture = iconFor(button);
    if (picture) node.appendChild(picture);
    node.appendChild(el('span', 'label', look.label || button.label));
    var live = state.plugins[button.id];
    if (button.hasState && live) {
      if (live.active === true) node.className += ' muted';
      if (live.text) node.appendChild(el('span', 'sub', live.text));
    } else if (button.hasState) {
      var muted = state.mic[button.id];
      if (muted === true || muted === false) {
        node.className += muted ? ' muted' : ' live';
        node.appendChild(el('span', 'sub', muted ? t('STUMM') : t('AN')));
      }
    }
    return node;
  }

  function renderBar() {
    var page = currentPage();
    var back = $('back');
    back.hidden = !state.folders.length;
    $('page-name').textContent = page ? page.name : '';
    var slot = $('slot');
    clear(slot);
    slot.hidden = !state.slot;
    if (state.slot) {
      if (state.slot.icon) slot.appendChild(icon(state.slot.icon));
      if (state.slot.text) slot.appendChild(el('span', null, state.slot.text));
    }
    // Back button, offline badge and toggle leave no usable room for the name.
    $('page-name').style.visibility = state.folders.length && state.link.pc !== 'online' ? 'hidden' : '';

    var badge = $('pc-badge');
    var pc = state.link.pc;
    // Online it says which way the phone reaches the PC.
    badge.hidden = pc === 'online' && !state.path;
    badge.className = pc === 'connecting' ? 'wait' : pc === 'online' ? 'path' : '';
    clear(badge);
    if (pc === 'online') {
      if (state.path) badge.appendChild(document.createTextNode(pathName()));
    } else {
      if (pc === 'offline') badge.appendChild(icon('wifi-off'));
      var label = state.link.unauthorized ? t('Neu koppeln') : pc === 'offline' ? t('PC offline') : t('Verbinde …');
      badge.appendChild(document.createTextNode(label));
    }

    var keep = $('keep');
    clear(keep);
    keep.setAttribute('aria-pressed', String(state.keep));
    keep.appendChild(icon(state.keep ? 'lightbulb' : 'lightbulb-off'));
    keep.appendChild(document.createTextNode(t('Bildschirm anlassen')));
  }

  function renderPad() {
    cancelGesture();
    var grid = $('grid');
    var page = currentPage();
    clear(grid);
    grid.style.transform = '';
    grid.style.transition = '';
    renderBar();
    renderDots();
    reportShown();
    syncPluginView();
    scheduleWidgets(); // also removes them when there is no grid

    if (!page) {
      grid.className = '';
      grid.style.gridTemplateColumns = '';
      grid.style.gridTemplateRows = '';
      var notice = el('div', 'notice');
      notice.appendChild(el('div', null, t('Noch nicht gekoppelt.')));
      notice.appendChild(el('div', null, t('Tippe 5× oben links, um die Einstellungen zu öffnen.')));
      grid.appendChild(notice);
      return;
    }

    if (page.plugin) {
      grid.className = '';
      grid.style.gridTemplateColumns = '';
      grid.style.gridTemplateRows = '';
      grid.appendChild(el('div', 'notice', state.link.pc === 'online' ? t('Lädt …') : t('PC offline')));
      syncPluginView();
      return;
    }

    var cols = page.cols || 4;
    var rows = page.rows || 3;
    grid.className = (cols > 5 || rows > 3 ? 'dense' : '') + (cols > 6 || rows > 4 ? ' tiny' : '') + (state.link.pc === 'online' ? '' : ' offline');
    grid.style.gridTemplateColumns = 'repeat(' + cols + ', minmax(0, 1fr))';
    grid.style.gridTemplateRows = 'repeat(' + rows + ', minmax(0, 1fr))';
    page.buttons.forEach(function (button) {
      if (button.pos >= cols * rows) return;
      var node;
      if (button.widget) {
        node = el('div', 'widget', state.link.pc === 'online' ? '' : t('Widget: PC offline'));
        node.dataset.id = button.id;
        node.dataset.widget = button.widget;
      } else {
        node = tile(button);
      }
      node.style.gridColumn = (button.pos % cols + 1) + ' / span ' + (button.widget ? button.w || 1 : 1);
      node.style.gridRow = (Math.floor(button.pos / cols) + 1) + ' / span ' + (button.widget ? button.h || 1 : 1);
      grid.appendChild(node);
    });
    scheduleWidgets();
  }

  // Plugins with the permission want to know which page is on the screen.
  var reported = null;
  function reportShown() {
    var id = state.link.pc === 'online' ? shownPageId() : null;
    if (id && id !== reported) post({ type: 'shown', page: id });
    reported = id;
  }

  function goBack() {
    state.folders.pop();
    state.autoPage = null;
    renderPad();
  }

  /* One time commands of a plugin that concern the layout. Never over the PIN pad or a menu,
     and not while a finger is on the pad. */
  function runCommand(m) {
    if (m.cmd === 'keepScreenOn') {
      state.keep = Boolean(m.on);
      renderBar();
      post({ type: 'keepScreenOn', on: state.keep });
      return;
    }
    if (!$('overlay').hidden || gesture) return;
    if (m.cmd === 'show') {
      state.autoPage = null;
      openPage(m.page);
    } else if (m.cmd === 'back' && state.folders.length) {
      goBack();
    }
  }

  var shownState = '';
  var brightness = null;
  function setBrightness(level) {
    if (level === brightness) return;
    brightness = level;
    post({ type: 'brightness', level: level });
  }

  function renderDots() {
    var dots = $('dots');
    var list = swipePages();
    clear(dots);
    var page = currentPage();
    if (state.folders.length || list.length < 2) return;
    list.forEach(function (p) {
      dots.appendChild(el('i', page && p.id === page.id ? 'on' : ''));
    });
  }

  function shownPageId() {
    var page = currentPage();
    return page ? page.id : null;
  }

  /* The PC says which page belongs to the app in front (or none). A manual change stays until
     the next app change; nothing moves while the PIN pad, a menu or a plugin page is in use. */
  function showApp(id) {
    if (!state.config || !$('overlay').hidden || gesture) return;
    var current = currentPage();
    // A plugin page opened by a button stays; one reached by swiping is a page like any other.
    if (current && current.plugin && state.folders.length) return;
    if (id && (findPage(id) || isSwipePage(id))) {
      if (shownPageId() !== id) {
        state.folders = [];
        if (findPage(id)) openPage(id);
        else {
          state.pageId = id;
          renderPad();
        }
      }
      state.autoPage = id;
    } else {
      if (state.autoPage && shownPageId() === state.autoPage) {
        state.folders = [];
        state.pageId = state.config.startPage;
        renderPad();
      }
      state.autoPage = null;
    }
  }

  function openPage(id) {
    if (pluginPage(id)) {
      if (state.folders[state.folders.length - 1] !== id) state.folders.push(id);
      renderPad();
      return;
    }
    var page = findPage(id);
    if (!page) {
      if (String(id).indexOf('plugin:') === 0) toast(t('Plugin-Seite nicht verfügbar'));
      return;
    }
    if (page.folder) {
      if (state.folders[state.folders.length - 1] !== id) state.folders.push(id);
    } else {
      state.folders = [];
      state.pageId = id;
    }
    renderPad();
  }

  /* ---------- plugin pages ---------- */

  // The page runs in its own sandbox without any bridge (second WebView on the phone,
  // sandboxed iframe in the preview). This shim is all it gets.
  var PLUGIN_SHIM = '<meta http-equiv="Content-Security-Policy" content="default-src \'none\'; script-src \'unsafe-inline\'; style-src \'unsafe-inline\'; img-src data:">' +
    '<meta name="viewport" content="width=device-width, initial-scale=1, user-scalable=no">' +
    '<script>(function(){var fn=null,last;var framed=window.parent!==window;' +
    'window.__deskData=function(d){last=d;if(fn)fn(d);};' +
    'if(framed)window.addEventListener("message",function(e){if(e.source===window.parent&&e.data&&"deskData" in e.data)window.__deskData(e.data.deskData);});' +
    'window.DeskPlugin={onData:function(f){fn=f;if(last!==undefined)f(last);},' +
    'action:function(id){if(framed)window.parent.postMessage({deskAction:String(id)},"*");else location.href="deskpanel-action:"+encodeURIComponent(id);},' +
    'input:function(i){if(framed)window.parent.postMessage({deskInput:i},"*");else console.log("desk-input:"+JSON.stringify(i));}};})();</scr' + 'ipt>';

  function closePluginView() {
    if (!pluginView) return;
    pluginView = null;
    post({ type: 'pluginClose' });
    post({ type: 'pageClose' });
  }

  /* Requests, keeps or destroys the sandbox so that it matches what is on screen. */
  function syncPluginView() {
    var page = currentPage();
    var wanted = !hidden && page && page.plugin && state.link.pc === 'online' && $('overlay').hidden ? page.id : null;
    if (pluginView && pluginView.page !== wanted) closePluginView();
    if (wanted && !pluginView) {
      pluginView = { page: wanted };
      post({ type: 'pluginPage', page: wanted });
    }
  }

  function showPluginPage(message) {
    if (!pluginView || pluginView.page !== message.page) return;
    if (!message.html) {
      toast(message.error || t('Plugin-Seite nicht verfügbar'));
      return;
    }
    // A page that takes touches itself is only left by a swipe that starts at the edge.
    var swipe = state.folders.length ? '' : pluginPage(message.page).input ? 'edge' : 'all';
    var html = sandboxDocument(message.html, swipe);
    post({ type: 'pluginView', page: message.page, html: html, rect: rectOf($('view')) });
  }

  // The sandbox covers the swipe area, so on a swipe page it has to report the swipes itself.
  function swipeShim(mode) {
    return '<style>html,body{touch-action:none}</style><script>(function(){var x,y,id=null;' +
      'addEventListener("touchstart",function(e){var t=e.changedTouches[0],w=innerWidth;id=null;' +
      'if(e.touches.length>1' + (mode === 'edge' ? '||(t.clientX>w*0.08&&t.clientX<w*0.92)' : '') + ')return;' +
      'id=t.identifier;x=t.clientX;y=t.clientY;},true);' +
      'addEventListener("touchend",function(e){var t=e.changedTouches[0];if(t.identifier!==id)return;id=null;' +
      'var dx=t.clientX-x,dy=t.clientY-y;if(Math.abs(dx)<innerWidth*0.18||Math.abs(dx)<Math.abs(dy)*1.5)return;' +
      'e.preventDefault();var s=dx<0?1:-1;' +
      'if(window.parent!==window)window.parent.postMessage({deskSwipe:s},"*");else location.href="deskpanel-swipe:"+s;},true);' +
      '})();</scr' + 'ipt>';
  }

  function sandboxDocument(html, swipe) {
    var doctype = /^\s*<!doctype[^>]*>/i.exec(html);
    // The accent colour of the panel; a plugin reads it with var(--accent, <its own>).
    var accent = state.config && /^#[0-9a-f]{6}$/i.test(state.config.accent) ? '<style>:root{--accent:' + state.config.accent + '}</style>' : '';
    return '<!doctype html>' + PLUGIN_SHIM + accent + (swipe ? swipeShim(swipe) : '') + (doctype ? html.slice(doctype[0].length) : html);
  }

  function rectOf(node) {
    var box = node.getBoundingClientRect();
    return { x: box.left, y: box.top, width: box.width, height: box.height };
  }

  /* ---------- widgets ---------- */

  // After layout and the slide animation, so that the cells are where they will stay.
  function scheduleWidgets() {
    clearTimeout(widgetTimer);
    widgetTimer = setTimeout(syncWidgets, 200);
  }

  function widgetsAllowed() {
    var page = currentPage();
    return Boolean(!hidden && page && !page.plugin && state.link.pc === 'online' && $('overlay').hidden && !(gesture && gesture.swiping));
  }

  /* Creates and destroys the sandboxes so that they match what is on screen. */
  function syncWidgets() {
    clearTimeout(widgetTimer);
    var wanted = {};
    if (widgetsAllowed()) {
      Array.prototype.forEach.call($('grid').querySelectorAll('.widget'), function (node) {
        wanted[node.dataset.id] = { widget: node.dataset.widget, rect: rectOf(node) };
      });
    }
    Object.keys(widgetViews).forEach(function (key) {
      var view = widgetViews[key];
      var next = wanted[key];
      if (next && next.widget === view.widget && JSON.stringify(next.rect) === JSON.stringify(view.rect)) return;
      delete widgetViews[key];
      post({ type: 'widgetClose', key: key });
    });
    Object.keys(wanted).forEach(function (key) {
      if (widgetViews[key]) return;
      var next = wanted[key];
      var doc = widgetDocs[next.widget];
      if (doc === undefined) {
        widgetDocs[next.widget] = null; // asked once
        post({ type: 'widgetHtml', widget: next.widget });
      }
      if (!doc) return;
      widgetViews[key] = next;
      post({ type: 'widgetView', key: key, widget: next.widget, html: doc, rect: next.rect });
    });
    var visible = Object.keys(widgetViews).map(function (key) { return widgetViews[key].widget; })
      .filter(function (id, i, all) { return all.indexOf(id) === i; }).sort();
    if (visible.join() !== widgetsReported) {
      widgetsReported = visible.join();
      post({ type: 'widgetsVisible', widgets: visible });
    }
  }

  function toast(text) {
    var box = $('toast');
    box.textContent = text;
    box.hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function () { box.hidden = true; }, 2500);
  }

  function tileById(id) {
    return Array.prototype.filter.call($('grid').children, function (n) { return n.dataset.id === id; })[0] || null;
  }

  function flash(id, className) {
    var node = tileById(id);
    if (!node) return;
    node.classList.add(className);
    setTimeout(function () { node.classList.remove(className); }, className === 'ok' ? 250 : 900);
  }

  function activate(id) {
    var page = currentPage();
    var button = page && page.buttons.filter(function (b) { return b.id === id; })[0];
    if (!button) return;
    if (button.target) { state.autoPage = null; openPage(button.target); return; }
    if (state.link.pc !== 'online') { toast(t('PC offline: nichts ausgeführt')); return; }
    var number = ++seq;
    // Generous: multi actions may contain pauses.
    pending.set(number, setTimeout(function () {
      pending.delete(number);
      flash(id, 'failed');
      toast(t('Keine Antwort vom PC'));
    }, 15000));
    post({ type: 'press', id: id, seq: number });
  }

  function onAck(message) {
    if (!pending.has(message.seq)) return;
    clearTimeout(pending.get(message.seq));
    pending.delete(message.seq);
    flash(message.id, message.ok ? 'ok' : 'failed');
    if (!message.ok) toast(message.error || t('Aktion fehlgeschlagen'));
  }

  /* Press feedback starts on touch down; the press itself is sent on release,
     so that a swipe never triggers an action. */
  function cancelGesture() {
    if (gesture && gesture.tile) gesture.tile.classList.remove('down');
    gesture = null;
  }

  function onDown(event) {
    if (gesture) return;
    var node = event.target.closest('.tile');
    gesture = { pointer: event.pointerId, x: event.clientX, y: event.clientY, tile: node, swiping: false, moved: false };
    try { $('view').setPointerCapture(event.pointerId); } catch { /* synthetic events in the preview */ }
    if (node) {
      node.classList.add('down');
      post({ type: 'haptic' });
    }
  }

  function canSwipe() { return !state.folders.length && swipePages().length > 1; }

  function onMove(event) {
    if (!gesture || event.pointerId !== gesture.pointer) return;
    var dx = event.clientX - gesture.x;
    var dy = event.clientY - gesture.y;
    var slop = window.innerWidth * 0.025;
    if (!gesture.moved && (Math.abs(dx) > slop || Math.abs(dy) > slop)) {
      gesture.moved = true;
      gesture.swiping = Math.abs(dx) > Math.abs(dy) && canSwipe();
      if (gesture.swiping) syncWidgets(); // they do not move with the grid
      if (gesture.tile) gesture.tile.classList.remove('down');
    }
    if (gesture.swiping) {
      var list = swipePages();
      var index = indexOfCurrent(list);
      var atEnd = (dx > 0 && index === 0) || (dx < 0 && index === list.length - 1);
      $('grid').style.transition = 'none';
      $('grid').style.transform = 'translateX(' + (atEnd ? dx * 0.25 : dx) + 'px)';
    }
  }

  function slide(grid, from) {
    grid.style.transition = 'none';
    grid.style.transform = 'translateX(' + from + ')';
    void grid.offsetWidth; // apply the start position before animating
    grid.style.transition = 'transform 160ms ease-out';
    grid.style.transform = 'translateX(0)';
  }

  function onUp(event) {
    if (!gesture || event.pointerId !== gesture.pointer) return;
    var done = gesture;
    var dx = event.clientX - done.x;
    cancelGesture();
    if (done.swiping) scheduleWidgets();
    if (done.swiping) {
      if (!(Math.abs(dx) > $('view').offsetWidth * 0.18 && swipeTo(dx < 0 ? 1 : -1))) {
        slide($('grid'), $('grid').style.transform.replace(/^translateX\((.*)\)$/, '$1') || '0');
      }
      return;
    }
    if (!done.moved && done.tile) activate(done.tile.dataset.id);
  }

  /* ---------- hidden exit ---------- */

  var cornerTaps = [];
  var wrongTries = 0;
  var lockedUntil = 0;
  var overlayTimer = null;

  function closeOverlay() {
    clearTimeout(overlayTimer);
    $('overlay').hidden = true;
    clear($('overlay'));
    syncPluginView();
    scheduleWidgets();
  }

  function showOverlay(content, closeAfterMs) {
    var overlay = $('overlay');
    clear(overlay);
    overlay.appendChild(content);
    overlay.hidden = false;
    syncPluginView(); // it would lie on top of the PIN pad
    syncWidgets();
    clearTimeout(overlayTimer);
    if (closeAfterMs) overlayTimer = setTimeout(closeOverlay, closeAfterMs);
  }

  function button(className, text, onTap) {
    var node = el('button', className, text);
    node.type = 'button';
    node.addEventListener('click', onTap);
    return node;
  }

  function openExit() {
    cornerTaps = [];
    // Never paired means no PIN yet; the menu is needed to enter the pairing data.
    if (state.config && state.config.pin) showPin(); else showMenu();
  }

  // Fallback: holding the clock for 3 s does the same as five taps.
  var holdTimer = null;
  function endHold() { clearTimeout(holdTimer); }
  function startHold() {
    endHold();
    holdTimer = setTimeout(openExit, 3000);
  }

  function onCornerTap() {
    startHold();
    var now = Date.now();
    cornerTaps = cornerTaps.filter(function (t) { return now - t < 3000; });
    cornerTaps.push(now);
    if (cornerTaps.length < 5) return;
    endHold();
    openExit();
  }

  function showPin() {
    var pin = String(state.config.pin);
    var typed = '';
    var box = el('div', 'pin');
    var left = el('div');
    var marks = el('div', 'marks');
    var message = el('div', 'message');
    var keys = el('div', 'keys');

    function paint() {
      clear(marks);
      for (var i = 0; i < pin.length; i++) marks.appendChild(el('i', i < typed.length ? 'on' : ''));
    }

    function press(key) {
      showOverlayTimeout();
      if (Date.now() < lockedUntil) {
        message.textContent = t('Gesperrt, bitte kurz warten');
        return;
      }
      if (key === 'delete') typed = typed.slice(0, -1);
      else if (typed.length < pin.length) typed += key;
      message.textContent = '';
      paint();
      if (typed.length < pin.length) return;
      if (typed === pin) {
        wrongTries = 0;
        showMenu();
        return;
      }
      typed = '';
      wrongTries++;
      message.textContent = t('Falsche PIN');
      if (wrongTries >= 5) {
        wrongTries = 0;
        lockedUntil = Date.now() + 30000;
        message.textContent = t('30 Sekunden gesperrt');
      }
      box.classList.remove('shake');
      void box.offsetWidth;
      box.classList.add('shake');
      paint();
    }

    function showOverlayTimeout() {
      clearTimeout(overlayTimer);
      overlayTimer = setTimeout(closeOverlay, 20000);
    }

    ['1', '2', '3', '4', '5', '6', '7', '8', '9', 'cancel', '0', 'delete'].forEach(function (key) {
      var node = button('', key.length === 1 ? key : null, function () {
        if (key === 'cancel') closeOverlay(); else press(key);
      });
      node.dataset.key = key;
      if (key.length > 1) {
        node.appendChild(icon(key === 'cancel' ? 'x' : 'delete'));
        node.setAttribute('aria-label', key === 'cancel' ? t('Abbrechen') : t('Löschen'));
      }
      keys.appendChild(node);
    });

    left.appendChild(el('h2', null, t('PIN eingeben')));
    left.appendChild(marks);
    left.appendChild(message);
    box.appendChild(left);
    box.appendChild(keys);
    paint();
    showOverlay(box, 20000);
  }

  function showMenu() {
    var box = el('div', 'menu');
    var choices = el('div', 'choices');
    [
      ['house', t('Android-Launcher'), function () { closeOverlay(); post({ type: 'openLauncher' }); }],
      ['settings', t('Einstellungen'), showSettings],
      ['power', t('App schließen'), function () { post({ type: 'closeApp' }); }],
    ].forEach(function (entry) {
      var node = button('', null, entry[2]);
      node.appendChild(icon(entry[0]));
      node.appendChild(document.createTextNode(entry[1]));
      choices.appendChild(node);
    });
    box.appendChild(el('h2', null, t('Menü')));
    if (state.path && state.link.pc === 'online') {
      box.appendChild(el('p', null, t('Verbunden über {0}', pathName())));
      if (betterWay()) box.appendChild(el('p', null, t('Der PC-Hotspot ist an. Dieses Handy damit verbinden.')));
    }
    box.appendChild(choices);
    box.appendChild(button('plain', t('Zurück zum Panel'), closeOverlay));
    showOverlay(box, 30000);
  }

  // The phone is on the home Wi-Fi although the PC offers its hotspot; which network is joined is Android's choice.
  function pathName() { return { hotspot: 'Hotspot', usb: 'USB' }[state.path.path] || 'WLAN'; }

  function betterWay() { return Boolean(state.path && state.path.path === 'wlan' && state.path.hotspot); }

  var pairStatus = null;
  var updateLine = null;
  var pairButton = null;
  var pairErrors = {
    not_found: t('PC nicht gefunden. Adresse eintragen.'),
    unreachable: t('PC nicht erreichbar.'),
    closed: t('Am PC erst „Kopplung starten“.'),
    no_pin: t('Am PC erst eine PIN setzen.'),
    wrong_code: t('Falscher Code.'),
    bad_server: t('Gegenstelle ist nicht dein PC.'),
    bad_qr: t('Das ist kein DeskPanel-Code.'),
    no_camera: t('Ohne Kamera-Erlaubnis bitte den Code eintippen.'),
  };

  function showPairStatus(text) { if (pairStatus) pairStatus.textContent = text; }

  function showSettings() {
    var s = state.settings;
    var box = el('div', 'settings');
    var fields = el('div', 'fields');
    var inputs = {};

    function field(key, label, value, type, placeholder) {
      var wrap = el('label', null, label);
      var input = el('input');
      input.type = type;
      input.value = value === undefined || value === null ? '' : value;
      input.placeholder = placeholder || '';
      input.autocomplete = 'off';
      input.spellcheck = false;
      wrap.appendChild(input);
      fields.appendChild(wrap);
      inputs[key] = input;
    }

    field('agentHost', t('PC-Adresse'), s.agentHost, 'text', t('leer = automatisch suchen'));
    field('agentPort', t('PC-Port'), s.agentPort || 8765, 'number');
    field('code', t('Kopplungs-Code'), '', 'tel', s.hasAgentToken ? t('gekoppelt (neu: Code vom PC)') : t('6 Ziffern aus dem PC-Editor'));
    inputs.code.maxLength = 6;
    var pairing = el('div', 'pairing');
    pairButton = button('plain', t('Koppeln'), function () {
      var code = inputs.code.value.trim();
      if (!/^\d{6}$/.test(code)) { showPairStatus(t('Der Code hat 6 Ziffern.')); return; }
      pairButton.disabled = true;
      showPairStatus(t('Kopple …'));
      post({ type: 'pair', host: inputs.agentHost.value.trim(), port: Number(inputs.agentPort.value) || 8765, code: code });
    });
    pairStatus = el('span', 'status');
    pairStatus.setAttribute('role', 'status');
    pairing.appendChild(pairButton);
    pairing.appendChild(button('plain', t('QR-Code scannen'), function () {
      showPairStatus('');
      post({ type: 'scanQr' });
    }));
    pairing.appendChild(pairStatus);
    fields.appendChild(pairing);
    var languageSelect = el('select');
    languageSelect.setAttribute('aria-label', t('Sprache'));
    [['auto', t('Automatisch')], ['de', 'Deutsch'], ['en', 'English']].forEach(function (entry) {
      var option = el('option', null, entry[1]);
      option.value = entry[0];
      languageSelect.appendChild(option);
    });
    languageSelect.value = window.DeskLang.setting();
    // Applied by reloading: the PC sends the layout again as soon as the page says it is ready.
    languageSelect.addEventListener('change', function () {
      window.DeskLang.choose(languageSelect.value);
      window.location.reload();
    });
    field('chefUrl', t('Server-URL (optional)'), s.chefUrl, 'url', 'https://…/panel.json');
    field('chefToken', t('Server-Token'), '', 'password', s.hasChefToken ? t('gespeichert (leer = behalten)') : '');

    var actions = el('div', 'actions');
    actions.appendChild(button('plain', t('Abbrechen'), closeOverlay));
    actions.appendChild(button('plain primary', t('Speichern'), function () {
      var message = {
        type: 'saveSettings',
        agentHost: inputs.agentHost.value.trim(),
        agentPort: Number(inputs.agentPort.value) || 8765,
        chefUrl: inputs.chefUrl.value.trim(),
      };
      if (inputs.chefToken.value) message.chefToken = inputs.chefToken.value.trim();
      post(message);
      closeOverlay();
    }));

    // The language sits beside the title: one more field row would push the buttons off a 640x320 screen.
    var head = el('div', 'head');
    head.appendChild(el('h2', null, t('Einstellungen')));
    head.appendChild(languageSelect);
    box.appendChild(head);
    box.appendChild(fields);
    var hint = el('p', 'hint', t('Die PIN änderst du im Editor am PC.'));
    updateLine = el('span', 'status');
    updateLine.setAttribute('role', 'status');
    var update = button('plain update', t('App aktualisieren'), function () {
      updateLine.textContent = '';
      post({ type: 'update' });
    });
    actions.insertBefore(updateLine, actions.firstChild);
    actions.insertBefore(update, actions.firstChild);
    var line = el('div', 'hint-line');
    line.appendChild(hint);
    if (s.adminActive === false) {
      // Android shows its own dialog with the explanation.
      line.appendChild(button('plain admin', t('Display-Automatik erlauben'), function () {
        closeOverlay();
        post({ type: 'requestAdmin' });
      }));
    }
    box.appendChild(line);
    box.appendChild(actions);
    showOverlay(box, 0);
  }

  /* ---------- messages from the native side ---------- */

  function applyAccent(color) {
    if (!/^#[0-9a-f]{6}$/i.test(color || '')) return;
    var channel = function (at) {
      var c = parseInt(color.slice(at, at + 2), 16) / 255;
      return c <= 0.03928 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4);
    };
    var light = 0.2126 * channel(1) + 0.7152 * channel(3) + 0.0722 * channel(5);
    var root = document.documentElement.style;
    root.setProperty('--accent', color);
    root.setProperty('--on-accent', light > 0.18 ? '#06100b' : '#ffffff');
  }

  var handlers = {
    path: function (m) {
      var before = betterWay();
      state.path = m;
      renderBar();
      if (betterWay() && !before) toast(t('Der PC-Hotspot ist an. Dieses Handy damit verbinden.'));
    },
    link: function (m) {
      var wasOnline = state.link.pc === 'online';
      state.link = { pc: m.pc, server: m.server, unauthorized: Boolean(m.unauthorized) };
      if (m.pc !== 'online') {
        state.path = null;
        state.stats = null;
        state.mic = {};
        state.plugins = {};
        state.looks = {};
        state.slot = null;
        shownState = '';
        setBrightness(null);
        pending.forEach(clearTimeout);
        pending.clear();
      }
      // Images that were requested but never arrived may be asked for again.
      if (m.pc === 'online' && !wasOnline) {
        Object.keys(state.icons).forEach(function (ref) { if (!state.icons[ref]) delete state.icons[ref]; });
      }
      renderWeather();
      renderEvents();
      renderLoad();
      renderPad();
    },
    config: function (m) {
      var first = !state.config;
      state.config = m;
      widgetDocs = {}; // a changed plugin may have a new widget
      applyAccent(m.accent);
      state.folders = state.folders.filter(function (id) { return findPage(id) || pluginPage(id); });
      if (first || !(findPage(state.pageId) || isSwipePage(state.pageId))) state.pageId = m.startPage;
      renderPad();
    },
    state: function (m) {
      state.mic = m.buttons || {};
      state.plugins = m.plugins || {};
      state.looks = m.looks || {};
      state.slot = m.slot || null;
      setBrightness(isNumber(m.brightness) ? m.brightness : null);
      // Redrawing the pad cancels a touch, so only when a tile changed.
      var next = JSON.stringify([state.mic, state.plugins, state.looks]);
      if (next === shownState) renderBar();
      else renderPad();
      shownState = next;
    },
    command: runCommand,
    stats: function (m) {
      state.stats = m;
      if (state.tab === 'pc') renderLoad();
    },
    panel: function (m) {
      state.panel = m.data;
      state.fetchedAt = m.fetchedAt;
      renderWeather();
      renderEvents();
      renderLoad();
    },
    ack: onAck,
    navigate: function (m) { state.autoPage = null; openPage(m.page); },
    app: function (m) { showApp(m.page); },
    pluginPage: showPluginPage,
    swipe: function (m) {
      if (pluginView && $('overlay').hidden && (m.dir === 1 || m.dir === -1)) swipeTo(m.dir);
    },
    widget: function (m) {
      widgetDocs[m.widget] = m.html ? sandboxDocument(m.html) : false;
      scheduleWidgets();
    },
    updateStatus: function (m) { if (updateLine) updateLine.textContent = m.text || ''; },
    pageError: function (m) { toast(m.error || t('Aktion fehlgeschlagen')); },
    icon: function (m) {
      state.icons[m.ref] = 'data:image/png;base64,' + m.png;
      renderPad();
    },
    device: function (m) {
      state.keep = Boolean(m.keepScreenOn);
      renderBar();
    },
    settings: function (m) { state.settings = m; applyServer(); },
    pairResult: function (m) {
      if (pairButton) pairButton.disabled = false;
      if (m.ok) {
        showPairStatus(t('Gekoppelt.'));
        setTimeout(closeOverlay, 1200);
      } else {
        showPairStatus(pairErrors[m.error] || t('Kopplung fehlgeschlagen.'));
      }
    },
    // The native side detected the long press itself.
    exit: function () { if ($('overlay').hidden) openExit(); },
    visible: function (m) {
      hidden = !m.on;
      if (hidden) widgetViews = {};
      syncPluginView();
      syncWidgets();
    },
    home: function () {
      closeOverlay();
      state.folders = [];
      if (state.config) state.pageId = state.config.startPage;
      renderPad();
    },
  };

  window.Panel = {
    receive: function (json) {
      var message = JSON.parse(json);
      if (Object.prototype.hasOwnProperty.call(handlers, message.type)) handlers[message.type](message);
    },
  };

  /* ---------- start ---------- */

  $('view').addEventListener('pointerdown', onDown);
  $('view').addEventListener('pointermove', onMove);
  $('view').addEventListener('pointerup', onUp);
  $('view').addEventListener('pointercancel', function () {
    cancelGesture();
    $('grid').style.transform = '';
  });
  $('hotspot').addEventListener('pointerdown', onCornerTap);
  ['pointerup', 'pointercancel', 'pointerleave'].forEach(function (type) {
    $('hotspot').addEventListener(type, endHold);
  });
  $('back').appendChild(icon('arrow-left'));
  $('back').appendChild(document.createTextNode(t('Zurück')));
  $('back').addEventListener('click', goBack);
  $('keep').addEventListener('click', function () {
    state.keep = !state.keep;
    renderBar();
    post({ type: 'keepScreenOn', on: state.keep });
  });
  Array.prototype.forEach.call($('tabs').children, function (tab) {
    tab.addEventListener('click', function () {
      if (state.tab !== tab.dataset.tab) {
        state.tab = tab.dataset.tab;
        state.stats = null; // old values must not flash up before the next ones arrive
        // The PC only measures and sends while its values are on the screen.
        post({ type: 'statsWanted', on: state.tab === 'pc' });
      }
      renderLoad();
    });
  });
  document.addEventListener('contextmenu', function (e) { e.preventDefault(); });

  tick();
  setInterval(tick, 1000);
  renderWeather();
  renderLoad();
  renderPad();
  // Native texts (notifications, update messages) follow the same choice.
  post({ type: 'setLanguage', language: window.DeskLang.setting() });
  post({ type: 'statsWanted', on: state.tab === 'pc' });
  post({ type: 'ready' });
})();
