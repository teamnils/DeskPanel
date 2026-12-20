'use strict';

const actions = () => ({
  hotkey: t('Tastenkombination'), launch: t('Programm / Datei starten'), url: t('Webseite öffnen'), media: t('Medien'),
  volume: t('Lautstärke'), mic: t('Mikrofon stumm (mit Anzeige)'), text: t('Text tippen'), command: t('PowerShell-Befehl (unsichtbar)'),
  page: t('Seite / Ordner öffnen'), lock: t('PC sperren'), multi: t('Mehrfachaktion'),
});
const MAX_ICONS_SHOWN = 300;

// ---------- language: German is the key, the server sends the English table ----------
let lang = 'de';
let table = {};

// t('Text') or t`Text ${value}`; in English every text must be in the table (a missing one is logged, never silently German).
function t(first, ...args) {
  const key = Array.isArray(first) ? first.reduce((text, part, i) => text + (i ? '{' + (i - 1) + '}' : '') + part, '') : first;
  let text = key;
  if (lang !== 'de') {
    text = table[key];
    if (text === undefined) { console.error('missing translation: ' + key); text = key; }
  }
  return text.replace(/\{(\d+)\}/g, (m, i) => (args[i] ?? m));
}

function applyStatic() {
  document.documentElement.lang = lang;
  for (const node of document.querySelectorAll('[data-i18n]')) {
    node.dataset.de ??= node.textContent.trim();
    node.textContent = t(node.dataset.de);
  }
  for (const attr of ['placeholder', 'aria-label']) {
    for (const node of document.querySelectorAll('[data-i18n-' + attr + ']')) {
      node.dataset['de_' + attr.replace('-', '_')] ??= node.getAttribute(attr);
      node.setAttribute(attr, t(node.dataset['de_' + attr.replace('-', '_')]));
    }
  }
  document.title = t('DeskPanel Editor');
}

function useLanguage(info) {
  lang = info.language;
  table = info.table || {};
  $('lang').value = info.setting;
  applyStatic();
}


let config = null;      // working copy
let iconSet = {};       // name -> svg inner markup
let pageId = null;
let selectedId = null;
let dirty = false;
let dragId = null;
let pickIcon = null;

const $ = (id) => document.getElementById(id);

function el(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props)) {
    if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
    else if (key in node && !key.includes('-')) node[key] = value;
    else node.setAttribute(key, value);
  }
  node.append(...children.filter((c) => c !== null && c !== undefined));
  return node;
}

function iconNode(ref) {
  if (!ref) return null;
  if (ref.startsWith('img:')) return el('img', { src: '/icons/img/' + ref.slice(4), alt: '', draggable: false });
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  const attrs = { viewBox: '0 0 24 24', fill: 'none', stroke: 'currentColor', 'stroke-width': '2',
    'stroke-linecap': 'round', 'stroke-linejoin': 'round', 'aria-hidden': 'true' };
  for (const [k, v] of Object.entries(attrs)) svg.setAttribute(k, v);
  svg.innerHTML = iconSet[ref.slice(4)] || '';
  return svg;
}

const newId = (prefix) => prefix + Array.from(crypto.getRandomValues(new Uint8Array(5)), (b) => b.toString(16).padStart(2, '0')).join('');
const page = () => config.pages.find((p) => p.id === pageId) || config.pages[0];
const selected = () => page().buttons.find((b) => b.id === selectedId) || null;
// Buttons take one cell, widgets w x h.
const spanOf = (b) => (b.widget ? [b.w || 1, b.h || 1] : [1, 1]);

function cellsOf(p, b, pos = b.pos) {
  const [w, h] = spanOf(b);
  const list = [];
  for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) list.push(pos + y * p.cols + x);
  return list;
}

function fits(p, b, pos, except = b) {
  const [w, h] = spanOf(b);
  if (pos < 0 || (pos % p.cols) + w > p.cols || Math.floor(pos / p.cols) + h > p.rows) return false;
  const used = new Set(p.buttons.filter((x) => x !== except).flatMap((x) => cellsOf(p, x)));
  return cellsOf(p, b, pos).every((cell) => !used.has(cell));
}

const freeCell = (p, b = {}) => [...Array(p.cols * p.rows).keys()].find((i) => fits(p, b, i, null));

function say(text) { $('status').textContent = text; }

function showErrors(list) {
  $('errors').hidden = !list.length;
  $('errors').textContent = list.join('\n');
}

function changed() {
  dirty = true;
  $('save').disabled = false;
  say(t('Nicht gespeicherte Änderungen'));
}

function clean(text) {
  dirty = false;
  $('save').disabled = true;
  say(text);
}

async function api(path, method = 'GET', body) {
  const response = await fetch(path, {
    method,
    headers: method === 'GET' ? {} : { 'Content-Type': 'application/json' },
    body: method === 'GET' ? undefined : JSON.stringify(body ?? {}),
  });
  if (response.status === 401) throw new Error(t('Sitzung abgelaufen. Bitte den Editor über das Tray-Symbol neu öffnen.'));
  const data = await response.json().catch(() => ({}));
  if (!response.ok) throw new Error((data.errors || [t`Fehler ${response.status}`]).join('\n'));
  return data;
}

// Runs a request and shows whatever goes wrong.
async function attempt(work) {
  try {
    showErrors([]);
    await work();
  } catch (error) {
    showErrors(error.message.split('\n'));
  }
}

const load = () => attempt(async () => {
  config = await api('/api/config');
  await loadPlugins();
  microphones = await api('/api/mics');
  if (!config.pages.some((p) => p.id === pageId)) {
    pageId = config.startPage;
    selectedId = null;
  }
  clean(t('Geladen'));
  render();
});

const save = () => attempt(async () => {
  const sent = JSON.stringify(config);
  const result = await api('/api/config', 'PUT', config);
  const editedMeanwhile = JSON.stringify(config) !== sent;
  config.revision = result.revision;
  if (!editedMeanwhile) clean(t`Gespeichert ${new Date().toLocaleTimeString(lang === 'de' ? 'de-DE' : 'en-GB')} (an das Handy übertragen)`);
});

/* ---------- pages ---------- */

function renderPages() {
  $('pages').replaceChildren(...config.pages.map((p) => {
    const button = el('button', {
      type: 'button',
      'aria-current': String(p.id === page().id),
      onclick: () => { pageId = p.id; selectedId = null; render(); },
      ondragover: (e) => { if (dragId && p.id !== page().id) { e.preventDefault(); button.classList.add('drop'); } },
      ondragleave: () => button.classList.remove('drop'),
      ondrop: (e) => { e.preventDefault(); moveToPage(dragId, p); },
    }, iconNode(p.folder ? 'set:folder' : 'set:layout-grid'), p.name + (p.id === config.startPage ? t(' (Start)') : ''));
    return el('li', {}, button);
  }));
}

function addPage(folder) {
  const id = newId('p');
  config.pages.push({ id, name: folder ? t('Neuer Ordner') : t('Neue Seite'), folder, cols: 4, rows: 3, buttons: [] });
  pageId = id;
  selectedId = null;
  changed();
  render();
}

// Destructive buttons need a second click instead of a blocking browser dialog.
function twoClick(label, confirmLabel, action) {
  let armed = false;
  const button = el('button', { type: 'button', className: 'danger' }, label);
  button.addEventListener('click', () => {
    if (armed) { action(); return; }
    armed = true;
    button.textContent = confirmLabel;
    setTimeout(() => { armed = false; button.textContent = label; }, 3000);
  });
  return button;
}

function resize(p, cols, rows) {
  if (!(Number.isInteger(cols) && Number.isInteger(rows) && cols >= 1 && cols <= 8 && rows >= 1 && rows <= 6)) {
    render();
    return;
  }
  const cells = p.buttons.map((b) => ({ b, row: Math.floor(b.pos / p.cols), col: b.pos % p.cols }));
  const outside = cells.filter((c) => c.row + spanOf(c.b)[1] > rows || c.col + spanOf(c.b)[0] > cols);
  if (outside.length) {
    showErrors([t`Erst verschieben oder löschen, sonst passen sie nicht ins Raster: ${outside.map((c) => c.b.label || t('(ohne Name)')).join(', ')}`]);
    render();
    return;
  }
  showErrors([]);
  for (const c of cells) c.b.pos = c.row * cols + c.col; // buttons keep their row and column
  p.cols = cols;
  p.rows = rows;
  changed();
  render();
}

// "Show automatically while this app is in front": exe names, picked with the file dialog.
function appLinks(p, rerender = renderPageSettings) {
  const chips = (p.apps || []).map((app) => el('button', {
    type: 'button', title: t`${app} entfernen`,
    onclick: () => {
      p.apps = p.apps.filter((x) => x !== app);
      if (!p.apps.length) delete p.apps;
      changed();
      rerender();
    },
  }, app + '  ✕'));
  const add = el('button', {
    type: 'button',
    onclick: () => attempt(async () => {
      say(t('Dateiauswahl am PC geöffnet …'));
      const result = await api('/api/browse', 'POST');
      say('');
      if (!result.path) return;
      const name = result.path.split(/[\\/]/).pop();
      if (!/\.exe$/i.test(name)) throw new Error(t('Bitte die .exe des Programms wählen (keine Verknüpfung).'));
      p.apps ??= [];
      if (!p.apps.some((x) => x.toLowerCase() === name.toLowerCase())) p.apps.push(name);
      changed();
      rerender();
    }),
  }, t('App hinzufügen …'));
  return el('div', { className: 'row apps' },
    el('span', { className: 'hint' }, t('Automatisch zeigen, wenn diese App vorne ist:')), ...chips, add);
}

function renderPageSettings() {
  const p = page();
  const index = config.pages.indexOf(p);
  const swap = (other) => {
    [config.pages[index], config.pages[other]] = [config.pages[other], config.pages[index]];
    changed();
    render();
  };
  const number = (label, value, max, apply) => el('label', {}, label,
    el('input', { type: 'number', min: 1, max, value, onchange: (e) => apply(Number(e.target.value)) }));

  const controls = [
    el('label', {}, p.folder ? t('Ordnername') : t('Seitenname'), el('input', {
      value: p.name, maxLength: 40, oninput: (e) => { p.name = e.target.value; changed(); renderPages(); },
    })),
    number(t('Spalten'), p.cols, 8, (v) => resize(p, v, p.rows)),
    number(t('Zeilen'), p.rows, 6, (v) => resize(p, p.cols, v)),
    el('button', { type: 'button', disabled: index === 0, title: t('Seite nach oben'), onclick: () => swap(index - 1) }, '↑'),
    el('button', { type: 'button', disabled: index === config.pages.length - 1, title: t('Seite nach unten'), onclick: () => swap(index + 1) }, '↓'),
    p.folder || p.id === config.startPage ? null
      : el('button', { type: 'button', onclick: () => { config.startPage = p.id; changed(); render(); } }, t('Als Startseite')),
    p.id === config.startPage ? null : twoClick(t('Seite löschen'), t`Wirklich? (${p.buttons.length} Buttons)`, () => {
      config.pages.splice(index, 1);
      pageId = config.startPage;
      selectedId = null;
      changed();
      render();
    }),
  ];
  $('page-settings').replaceChildren(...controls.filter(Boolean), appLinks(p));
}

/* ---------- grid ---------- */

function moveToPage(id, target) {
  const source = page();
  const button = source.buttons.find((b) => b.id === id);
  if (!button || target.id === source.id) return;
  const free = freeCell(target, button);
  if (free === undefined) { showErrors([t`Auf „${target.name}“ ist nicht genug Platz.`]); return; }
  source.buttons.splice(source.buttons.indexOf(button), 1);
  button.pos = free;
  target.buttons.push(button);
  selectedId = null;
  dragId = null;
  changed();
  render();
}

function moveToCell(id, pos) {
  const p = page();
  const button = p.buttons.find((b) => b.id === id);
  if (!button || button.pos === pos) return;
  const other = p.buttons.find((b) => b !== button && cellsOf(p, b).includes(pos));
  if (other && !other.widget && !button.widget) {
    other.pos = button.pos; // two buttons swap
  } else if (!fits(p, button, pos)) {
    showErrors([t('Dort ist nicht genug freier Platz.')]);
    return;
  }
  showErrors([]);
  button.pos = pos;
  dragId = null;
  changed();
  render();
}

function createButton(pos) {
  const button = { id: newId('b'), pos, label: t('Neu'), icon: 'set:square', action: { type: 'hotkey', keys: '' } };
  page().buttons.push(button);
  selectedId = button.id;
  changed();
  render();
}

function renderGrid() {
  const p = page();
  const grid = $('grid');
  grid.style.gridTemplateColumns = `repeat(${p.cols}, minmax(0, 1fr))`;
  grid.style.gridTemplateRows = `repeat(${p.rows}, minmax(96px, auto))`; // empty rows under a widget keep their height
  const covered = new Set(p.buttons.flatMap((b) => cellsOf(p, b).slice(1)));
  grid.replaceChildren(...[...Array(p.cols * p.rows).keys()].filter((pos) => !covered.has(pos)).map((pos) => {
    const b = p.buttons.find((x) => x.pos === pos);
    const cell = el('button', {
      type: 'button',
      className: b ? 'cell' : 'cell empty',
      'data-pos': pos,
      onclick: () => { if (b) { selectedId = b.id; render(); } else createButton(pos); },
      ondragover: (e) => { if (dragId) { e.preventDefault(); cell.classList.add('drop'); } },
      ondragleave: () => cell.classList.remove('drop'),
      ondrop: (e) => { e.preventDefault(); moveToCell(dragId, pos); },
    });
    const [width, height] = b ? spanOf(b) : [1, 1];
    cell.style.gridColumn = (pos % p.cols) + 1 + ' / span ' + width;
    cell.style.gridRow = Math.floor(pos / p.cols) + 1 + ' / span ' + height;
    if (b) {
      cell.draggable = true;
      cell.setAttribute('aria-pressed', String(b.id === selectedId));
      cell.addEventListener('dragstart', (e) => { dragId = b.id; e.dataTransfer.setData('text/plain', b.id); });
      cell.addEventListener('dragend', () => { dragId = null; });
      if (b.widget) {
        cell.classList.add('widget');
        cell.append(el('span', {}, t`Widget: ${widgetName(b.widget)}`), el('span', { className: 'hint' }, width + ' × ' + height));
      } else {
        if (b.color) cell.style.color = b.color;
        cell.append(...[iconNode(b.icon), el('span', {}, b.label)].filter(Boolean));
      }
    } else {
      cell.append('+');
      cell.setAttribute('aria-label', t`Neuer Button auf Feld ${pos + 1}`);
    }
    return cell;
  }));
}

/* ---------- action forms ---------- */

function select(label, value, options, apply) {
  const node = el('select', { onchange: (e) => apply(e.target.value) },
    ...Object.entries(options).map(([v, text]) => el('option', { value: v }, text)));
  node.value = value ?? '';
  return el('label', {}, label, node);
}

function field(label, target, key, props = {}, tag = 'input') {
  const node = el(tag, { ...props, oninput: (e) => { target[key] = e.target.value; changed(); } });
  node.value = target[key] ?? '';
  return el('label', {}, label, node);
}

// Turns a key press into the "ctrl+shift+a" form the PC understands.
function comboFrom(e) {
  const named = { Enter: 'enter', Escape: 'esc', Tab: 'tab', ' ': 'space', Backspace: 'backspace', Insert: 'insert', Delete: 'delete',
    Home: 'home', End: 'end', PageUp: 'pageup', PageDown: 'pagedown', ArrowLeft: 'left', ArrowUp: 'up', ArrowRight: 'right',
    ArrowDown: 'down', Pause: 'pause', PrintScreen: 'printscreen', ContextMenu: 'apps', '+': 'plus', ',': 'comma', '-': 'minus', '.': 'period' };
  let key = named[e.key];
  if (!key && /^F\d{1,2}$/.test(e.key)) key = e.key.toLowerCase();
  if (!key && /^(Key[A-Z]|Digit\d)$/.test(e.code)) key = /^[a-z0-9]$/i.test(e.key) ? e.key.toLowerCase() : e.code.slice(-1).toLowerCase();
  if (!key) return null;
  return [e.ctrlKey && 'ctrl', e.altKey && 'alt', e.shiftKey && 'shift', e.metaKey && 'win', key].filter(Boolean).join('+');
}

function hotkeyField(a) {
  const input = el('input', { value: a.keys ?? '', placeholder: t('z. B. ctrl+shift+esc'), oninput: (e) => { a.keys = e.target.value; changed(); } });
  const record = el('button', { type: 'button' }, t('Aufnehmen'));
  record.addEventListener('click', () => {
    record.textContent = t('Jetzt drücken …');
    const onKey = (e) => {
      e.preventDefault();
      e.stopPropagation();
      const combo = comboFrom(e);
      if (!combo) return;
      a.keys = input.value = combo;
      changed();
      stop();
    };
    const stop = () => { removeEventListener('keydown', onKey, true); record.textContent = t('Aufnehmen'); };
    addEventListener('keydown', onKey, true);
    record.addEventListener('blur', stop, { once: true });
  });
  return el('div', {}, el('label', {}, t('Tasten'), input), record,
    el('p', { className: 'hint' }, t('Kombinationen mit der Windows-Taste fängt Windows ab: bitte eintippen (win+d).')));
}

function defaultsFor(a, type) {
  for (const key of Object.keys(a)) if (key !== 'delayMs') delete a[key];
  a.type = type;
  if (type === 'media') a.op = 'playpause';
  if (type === 'volume') a.op = 'up';
  if (type === 'multi') a.steps = [{ type: 'hotkey', keys: '' }];
  if (type === 'page') a.page = config.pages[0].id;
}

function launchFields(a, rerender) {
  return [
    field(t('Programm oder Datei'), a, 'path', { placeholder: 'C:\\…\\programm.exe' }),
    el('button', {
      type: 'button',
      onclick: () => attempt(async () => {
        say(t('Dateiauswahl am PC geöffnet …'));
        const result = await api('/api/browse', 'POST');
        say('');
        if (result.path) { a.path = result.path; changed(); rerender(); }
      }),
    }, t('Durchsuchen …')),
    field(t('Argumente (optional)'), a, 'args'),
  ];
}

function volumeFields(a, rerender) {
  const parts = [select(t('Befehl'), a.op, { up: t('Lauter'), down: t('Leiser'), mute: t('Stumm an/aus'), set: t('Auf Wert setzen') }, (v) => {
    a.op = v;
    if (v === 'set') a.level ??= 30; else delete a.level;
    changed();
    rerender();
  })];
  if (a.op === 'set') {
    parts.push(el('label', {}, t('Lautstärke (0–100)'),
      el('input', { type: 'number', min: 0, max: 100, value: a.level ?? 30, oninput: (e) => { a.level = Number(e.target.value); changed(); } })));
  }
  return parts;
}

function multiFields(a, rerender) {
  const steps = a.steps.map((step, i) => el('div', { className: 'step' },
    el('label', {}, t`Schritt ${i + 1}: Pause davor (ms)`,
      el('input', { type: 'number', min: 0, max: 30000, step: 100, value: step.delayMs ?? 0, oninput: (e) => { step.delayMs = Number(e.target.value); changed(); } })),
    actionForm(step, true, rerender),
    el('div', { className: 'row' },
      el('button', { type: 'button', disabled: i === 0, title: t('Schritt nach oben'), onclick: () => { a.steps.splice(i - 1, 0, ...a.steps.splice(i, 1)); changed(); rerender(); } }, '↑'),
      el('button', { type: 'button', className: 'danger', disabled: a.steps.length === 1, onclick: () => { a.steps.splice(i, 1); changed(); rerender(); } }, t('Schritt entfernen'))),
  ));
  const add = el('button', { type: 'button', onclick: () => { a.steps.push({ type: 'hotkey', keys: '' }); changed(); rerender(); } }, t('+ Schritt'));
  return [...steps, add];
}

/* ---------- plugins ---------- */

let plugins = [];
let microphones = [];

const pluginSettings = (id) => {
  config.plugins ??= {};
  const entry = (config.plugins[id] ??= { enabled: false, values: {} });
  entry.values ??= {};
  return entry;
};

// One input for a manifest field, writing into target[field.key] as a string.
function pluginField(spec, target, placeholder, loadOptions) {
  const set = (value) => { target[spec.key] = value; changed(); };
  const initial = target[spec.key] ?? (spec.default === undefined || spec.default === null ? '' : String(spec.default));
  if (spec.type === 'bool') {
    const box = el('input', { type: 'checkbox', checked: initial === 'true', onchange: (e) => set(String(e.target.checked)) });
    return el('label', { className: 'check' }, box, spec.label);
  }
  if (spec.type === 'select') {
    const node = el('select', { onchange: (e) => set(e.target.value) });
    const fill = (options) => {
      const known = options.some((o) => o.value === initial);
      node.replaceChildren(el('option', { value: '' }, t('– wählen –')),
        ...options.map((o) => el('option', { value: o.value }, o.label || o.value)),
        ...(initial && !known ? [el('option', { value: initial }, initial)] : []));
      node.value = initial;
    };
    fill(spec.options || []);
    if (spec.dynamic && loadOptions) loadOptions(spec.key).then(fill, (error) => showErrors([error.message]));
    return el('label', {}, spec.label, node);
  }
  const node = el('input', {
    type: spec.type === 'secret' ? 'password' : spec.type === 'number' ? 'number' : 'text',
    maxLength: 2000, placeholder: placeholder || '', autocomplete: 'new-password', oninput: (e) => set(e.target.value),
  });
  node.value = initial;
  return el('label', {}, spec.label, node);
}

function pluginActionFields(a, rerender) {
  const plugin = plugins.find((p) => p.id === a.plugin);
  const spec = plugin?.actions.find((x) => x.id === a.pluginAction);
  if (!spec) return [el('p', { className: 'bad' }, t('Dieses Plugin ist nicht installiert.'))];
  a.params ??= {};
  const options = async (field) => (await api('/api/plugins/options', 'POST', { plugin: a.plugin, action: a.pluginAction, field })).options;
  return [
    ...(spec.fields || []).map((f) => pluginField(f, a.params, '', options)),
    plugin.enabled ? null : el('p', { className: 'bad' }, t('Das Plugin ist deaktiviert: unter „Plugins verwalten“ einschalten und speichern.')),
  ].filter(Boolean);
}

// How a plugin page is shown: by button only (not listed in config.swipePages) or also by swiping.
function pageViewSettings(page) {
  config.swipePages ??= [];
  const entry = config.swipePages.find((s) => s.page === page.id);
  const mode = select(t('Anzeige'), entry ? 'swipe' : 'button', { button: t('Nur über Button'), swipe: t('Als eigene Seite (wischen)') }, (value) => {
    config.swipePages = config.swipePages.filter((s) => s.page !== page.id);
    if (value === 'swipe') config.swipePages.push({ page: page.id });
    changed();
    renderPlugins();
  });
  const position = entry && el('label', {}, t('Position (leer = am Ende)'), el('input', {
    type: 'number', min: 1, max: 100, value: entry.position || '',
    onchange: (e) => {
      const n = Math.round(Number(e.target.value));
      if (n >= 1 && n <= 100) entry.position = n; else delete entry.position;
      changed();
      renderPlugins();
    },
  }));
  return el('div', {}, el('h4', {}, t`Seite: ${page.name}`), mode,
    ...(entry ? [position, appLinks(entry, renderPlugins)] : []));
}

const permissions = () => ({
  pages: t('Seiten wechseln'),
  toast: t('Meldungen anzeigen'),
  buttons: t('Aussehen eigener Buttons ändern'),
  statusbar: t('Eintrag in der Leiste oben'),
  screen: t('Display an/aus schalten'),
  brightness: t('Helligkeit ändern'),
  vibrate: t('Vibrieren'),
  events: t('Erfährt Seite, Verbindung, Display und Akku des Handys'),
  apps: t('Erfährt, welches Programm am PC vorne ist'),
});

function permissionSettings(entry) {
  entry.allow ??= [];
  return el('div', {}, el('h4', {}, t('Berechtigungen')), ...Object.entries(permissions()).map(([key, label]) =>
    el('label', { className: 'check' }, el('input', {
      type: 'checkbox', checked: entry.allow.includes(key),
      onchange: (e) => {
        entry.allow = entry.allow.filter((a) => a !== key);
        if (e.target.checked) entry.allow.push(key);
        changed();
      },
    }), label)));
}

function renderPlugins() {
  const cards = plugins.map((p) => {
    const entry = pluginSettings(p.id);
    return el('div', { className: 'plugin' },
      el('h3', {}, p.name + (p.version ? ' ' + p.version : '')),
      p.errors.length ? el('p', { className: 'bad' }, p.errors.join('\n'))
        : el('p', { className: p.enabled && !p.statusOk ? 'bad' : 'hint' }, t`Status: ${p.status}`),
      p.errors.length || !p.setup ? null : el('p', {}, el('a', { href: '/setup#plugin=' + p.id }, t('Einrichtung öffnen'))),
      p.errors.length ? null : el('label', { className: 'check' },
        el('input', { type: 'checkbox', checked: entry.enabled, onchange: (e) => { entry.enabled = e.target.checked; changed(); renderPlugins(); } }), t('Aktiv')),
      ...(p.settings || []).map((f) => pluginField(f, entry.values,
        p.hasSecret.includes(f.key) ? t('gespeichert (leer = behalten)') : '')),
      ...(entry.enabled && !p.errors.length ? (p.pages || []).map(pageViewSettings) : []),
      entry.enabled && !p.errors.length ? permissionSettings(entry) : null,
    );
  });
  $('plugin-list').replaceChildren(...(cards.length ? cards : [el('p', { className: 'hint' }, t('Keine Plugins gefunden.'))]));
}

async function loadPlugins(path = '/api/plugins', method = 'GET') {
  plugins = await api(path, method);
}

function actionForm(a, isStep, rerender) {
  const choices = { ...actions() };
  for (const p of plugins) for (const x of p.actions) choices['plugin:' + p.id + ':' + x.id] = p.name + ': ' + x.name;
  if (isStep) delete choices.multi;
  const current = a.type === 'plugin' ? 'plugin:' + a.plugin + ':' + a.pluginAction : a.type;
  const parts = [select(t('Aktion'), current, choices, (value) => {
    const [kind, plugin, pluginAction] = value.split(':');
    defaultsFor(a, kind);
    if (kind === 'plugin') Object.assign(a, { plugin, pluginAction, params: {} });
    changed();
    rerender();
  })];
  if (a.type === 'plugin') parts.push(...pluginActionFields(a, rerender));

  if (a.type === 'hotkey') parts.push(hotkeyField(a));
  if (a.type === 'url') parts.push(field(t('Adresse'), a, 'url', { placeholder: 'https://…', type: 'url' }));
  if (a.type === 'text') parts.push(field(t('Text'), a, 'text', { maxLength: 2000 }, 'textarea'));
  if (a.type === 'command') {
    parts.push(field('PowerShell', a, 'command', { maxLength: 4000 }, 'textarea'),
      el('p', { className: 'hint' }, t('Läuft ohne Adminrechte. „Ausgeführt“ heißt nur: gestartet.')));
  }
  if (a.type === 'mic') {
    const choices = { '': t('Windows-Standard') };
    for (const mic of microphones) choices[mic.id] = mic.name;
    if (a.device && !choices[a.device]) choices[a.device] = t('Gewähltes Mikrofon (nicht angeschlossen)');
    parts.push(select(t('Mikrofon'), a.device || '', choices, (v) => { if (v) a.device = v; else delete a.device; changed(); }));
  }
  if (a.type === 'launch') parts.push(...launchFields(a, rerender));
  if (a.type === 'media') {
    parts.push(select(t('Befehl'), a.op, { playpause: t('Play / Pause'), next: t('Nächster Titel'), prev: t('Voriger Titel') }, (v) => { a.op = v; changed(); }));
  }
  if (a.type === 'volume') parts.push(...volumeFields(a, rerender));
  if (a.type === 'page') {
    const targets = Object.fromEntries(config.pages.map((p) => [p.id, (p.folder ? t`Ordner: ${p.name}` : t`Seite: ${p.name}`)]));
    for (const p of plugins) for (const x of p.pages || []) targets[x.id] = t`Plugin-Seite: ${p.name} – ${x.name}`;
    parts.push(select(t('Ziel'), a.page, targets, (v) => { a.page = v; changed(); }));
  }
  if (a.type === 'multi') parts.push(...multiFields(a, rerender));
  return el('div', {}, ...parts);
}

/* ---------- inspector ---------- */

function testButton(b) {
  // Keys and text must not land in this browser tab, so give time to switch windows.
  const needsFocus = (a) => a.type === 'hotkey' || a.type === 'text' || (a.steps || []).some(needsFocus);
  const delayMs = needsFocus(b.action) ? 3000 : 0;
  return el('button', {
    type: 'button',
    onclick: () => attempt(async () => {
      say(delayMs ? t('Test in 3 Sekunden: jetzt ins Zielfenster klicken …') : t('Test läuft …'));
      const result = await api('/api/test', 'POST', { action: b.action, delayMs });
      if (!result.ok) throw new Error(t`Test fehlgeschlagen: ${result.error}`);
      say(t('Test ausgeführt'));
    }),
  }, delayMs ? t('Testen (in 3 s)') : t('Testen'));
}

const readBase64 = (file) => new Promise((resolve, reject) => {
  const reader = new FileReader();
  reader.onload = () => resolve(reader.result.split(',')[1]);
  reader.onerror = () => reject(new Error(t('Datei nicht lesbar.')));
  reader.readAsDataURL(file);
});

function iconSection(b) {
  const redraw = () => { renderGrid(); renderInspector(); };
  const setIcon = (ref) => { b.icon = ref; changed(); redraw(); };

  const upload = el('input', { type: 'file', accept: 'image/png,image/jpeg,image/gif,image/bmp,image/x-icon', hidden: true });
  upload.addEventListener('change', () => attempt(async () => {
    if (!upload.files[0]) return;
    const result = await api('/api/icons/upload', 'POST', { data: await readBase64(upload.files[0]) });
    setIcon(result.icon);
  }));
  const exePath = el('input', {
    value: b.action.type === 'launch' ? (b.action.path ?? '') : '', placeholder: t('Pfad zur .exe'), 'aria-label': t('Programm für das Icon'),
  });

  const preview = el('span', { className: 'preview' });
  if (b.icon) preview.append(iconNode(b.icon));

  return [
    el('h2', {}, t('Icon')),
    el('div', { className: 'row' },
      preview,
      el('button', { type: 'button', onclick: () => openIcons(setIcon) }, t('Bibliothek')),
      el('button', { type: 'button', onclick: () => upload.click() }, t('Bild hochladen')),
      el('button', { type: 'button', onclick: () => { delete b.icon; changed(); redraw(); } }, t('Keins')),
      upload),
    el('div', { className: 'row' }, exePath, el('button', {
      type: 'button',
      onclick: () => attempt(async () => {
        const result = await api('/api/browse', 'POST');
        if (result.path) exePath.value = result.path;
      }),
    }, t('Durchsuchen …')), el('button', {
      type: 'button',
      onclick: () => attempt(async () => setIcon((await api('/api/icons/extract', 'POST', { path: exePath.value })).icon)),
    }, t('Aus .exe'))),
  ];
}

function duplicate(b) {
  const p = page();
  const free = freeCell(p, b);
  if (free === undefined) { showErrors([t('Nicht genug freier Platz auf dieser Seite.')]); return; }
  const copy = { ...structuredClone(b), id: newId('b'), pos: free };
  p.buttons.push(copy);
  selectedId = copy.id;
  changed();
  render();
}

function remove(b) {
  const p = page();
  p.buttons.splice(p.buttons.indexOf(b), 1);
  selectedId = null;
  changed();
  render();
}

/* ---------- widgets ---------- */

const allWidgets = () => plugins.flatMap((p) => (p.widgets || []).map((x) => ({ ...x, label: p.name + ' – ' + x.name })));
const widgetName = (id) => (allWidgets().find((x) => x.id === id) || { label: t('nicht installiert') }).label;

// Turns the entry into a widget (or back into a button) without ever overlapping anything.
function setKind(b, id) {
  const p = page();
  if (!id) {
    delete b.widget;
    delete b.w;
    delete b.h;
    Object.assign(b, { label: t('Neu'), icon: 'set:square', action: { type: 'hotkey', keys: '' } });
  } else {
    const spec = allWidgets().find((x) => x.id === id);
    const next = { widget: id, w: Math.min(spec.w, p.cols), h: Math.min(spec.h, p.rows) };
    const here = [b.pos, b.pos - (b.pos % p.cols)].find((pos) => fits(p, next, pos, b));
    if (here === undefined) {
      showErrors([t`Für „${spec.label}“ (${next.w} × ${next.h}) ist hier nicht genug frei.`]);
      renderInspector();
      return;
    }
    Object.assign(b, next, { pos: here, label: '', action: { type: '' } });
    delete b.icon;
    delete b.color;
  }
  showErrors([]);
  changed();
  render();
}

function kindSelect(b) {
  const widgets = allWidgets();
  if (!widgets.length && !b.widget) return null;
  const choices = { '': t('Button') };
  for (const x of widgets) choices[x.id] = t`Widget: ${x.label}`;
  if (b.widget && !choices[b.widget]) choices[b.widget] = t('Widget (nicht installiert)');
  return select(t('Art'), b.widget || '', choices, (value) => setKind(b, value));
}

function widgetSize(b, key, label, max) {
  const input = el('input', { type: 'number', min: 1, max, value: b[key] || 1, onchange: (e) => {
    const next = { widget: b.widget, w: b.w, h: b.h, [key]: Number(e.target.value) };
    if (Number.isInteger(next[key]) && next[key] >= 1 && fits(page(), next, b.pos, b)) {
      b[key] = next[key];
      showErrors([]);
      changed();
    } else showErrors([t('So groß passt das Widget hier nicht hin.')]);
    render();
  } });
  return el('label', {}, label, input);
}

function renderInspector() {
  const box = $('inspector');
  const b = selected();
  if (!b) {
    box.replaceChildren(el('p', { className: 'hint' }, t('Button im Raster auswählen oder ein leeres Feld anklicken.')));
    return;
  }
  if (b.widget) {
    box.replaceChildren(
      el('h2', {}, t('Widget')),
      kindSelect(b),
      widgetSize(b, 'w', t('Breite (Spalten)'), page().cols),
      widgetSize(b, 'h', t('Höhe (Zeilen)'), page().rows),
      el('p', { className: 'hint' }, t('Ziehen verschiebt das Widget. Die verdeckten Felder sind belegt.')),
      el('div', { className: 'row actions' },
        el('button', { type: 'button', onclick: () => duplicate(b) }, t('Duplizieren')),
        twoClick(t('Löschen'), t('Wirklich löschen?'), () => remove(b))),
    );
    return;
  }
  const color = el('input', { type: 'color', value: b.color || '#e9ebec', oninput: (e) => { b.color = e.target.value; changed(); renderGrid(); } });

  box.replaceChildren(
    el('h2', {}, t('Button')),
    ...[kindSelect(b)].filter(Boolean),
    el('label', {}, t('Beschriftung'), el('input', { id: 'label', value: b.label, maxLength: 40, oninput: (e) => { b.label = e.target.value; changed(); renderGrid(); } })),
    el('label', {}, t('Farbe'), color),
    el('button', { type: 'button', onclick: () => { delete b.color; changed(); renderGrid(); renderInspector(); } }, t('Standardfarbe')),
    ...iconSection(b),
    el('h2', {}, t('Aktion')),
    actionForm(b.action, false, renderInspector),
    el('div', { className: 'row actions' },
      testButton(b),
      el('button', { type: 'button', onclick: () => duplicate(b) }, t('Duplizieren')),
      twoClick(t('Löschen'), t('Wirklich löschen?'), () => remove(b))),
  );
}

/* ---------- icon library ---------- */

function fillIcons(query) {
  const matches = Object.keys(iconSet).filter((name) => name.includes(query.trim().toLowerCase()));
  $('icon-list').replaceChildren(...matches.slice(0, MAX_ICONS_SHOWN).map((name) => el('button', {
    type: 'button', title: name, 'aria-label': name,
    onclick: () => { $('icons').close(); pickIcon('set:' + name); },
  }, iconNode('set:' + name))));
  $('icon-count').textContent = matches.length > MAX_ICONS_SHOWN
    ? t`${MAX_ICONS_SHOWN} von ${matches.length} angezeigt, Suche verfeinern.` : t`${matches.length} Icons`;
}

function openIcons(pick) {
  pickIcon = pick;
  $('icon-search').value = '';
  fillIcons('');
  $('icons').showModal();
}

/* ---------- start ---------- */

function applyAccent() {
  // The phone's colour belongs to the preview of its grid; the app itself stays orange.
  $('grid').style.setProperty('--accent', config.accent);
}

function render() {
  renderPages();
  renderPageSettings();
  renderGrid();
  renderInspector();
  $('accent').value = config.accent;
  $('pin').value = config.pin;
  $('chef-url').value = config.chefUrl || '';
  $('chef-token').value = config.chefToken || '';
  $('chef-token').placeholder = config.hasChefToken ? t('gespeichert (leer = behalten)') : t('vom Server');
  $('usb-enabled').checked = config.usb;
  $('close-to-tray').checked = config.closeToTray;
  $('update-check').checked = config.updateCheck;
  $('hs-enabled').checked = config.hotspot.enabled;
  $('hs-ssid').value = config.hotspot.ssid;
  $('hs-password').value = config.hotspot.password || '';
  $('hs-password').placeholder = config.hotspot.hasPassword ? t('gespeichert (leer = behalten)') : t('mindestens 8 Zeichen');
  applyAccent();
}

/* ---------- USB ---------- */

function usbText(u) {
  if (u.phones.includes('usb')) return t('Handy per USB verbunden.');
  return {
    off: t('Aus.'),
    noadb: t('adb ist nicht installiert. WLAN funktioniert wie gewohnt.'),
    nodevice: t('Kein Handy per USB. Am Handy einmal „USB-Debugging“ einschalten und das Kabel anstecken.'),
    unauthorized: t('Am Handy „USB-Debugging erlauben“ bestätigen.'),
    offline: t('Handy antwortet nicht. Kabel neu anstecken.'),
    error: t('USB geht gerade nicht (siehe Log). WLAN funktioniert wie gewohnt.'),
    ready: t('USB bereit, warte auf die App.'),
  }[u.state] || '';
}

async function watchUsb() {
  try {
    $('usb-status').textContent = usbText(await api('/api/usb'));
  } catch {
    $('usb-status').textContent = '';
  }
  setTimeout(watchUsb, 3000);
}
$('usb-enabled').addEventListener('change', (e) => { config.usb = e.target.checked; changed(); });
$('close-to-tray').addEventListener('change', (e) => { config.closeToTray = e.target.checked; changed(); });
$('update-check').addEventListener('change', (e) => { config.updateCheck = e.target.checked; changed(); });

// Only a note with a link: nothing is downloaded from here.
async function showUpdate() {
  const update = await api('/api/update');
  $('app-settings').hidden = !update.app;
  if (!update.url) return;
  $('update').replaceChildren(t`Neue Version ${update.version} verfügbar. `,
    el('a', { href: update.url, target: '_blank', rel: 'noreferrer' }, t('Release-Seite öffnen')));
  $('update').hidden = false;
}

/* ---------- hotspot ---------- */

let hotspotTimer = null;
let hotspotRunning = false;

function showHotspot(h) {
  $('hotspot').hidden = !h.supported;
  if (!h.supported) return;
  hotspotRunning = h.running;
  const phones = h.phones.map((p) => (p === 'hotspot' ? 'Hotspot' : 'WLAN')).join(', ');
  const lines = [h.running ? t`Läuft, verbundene Geräte: ${h.clients}` : t('Aus')];
  if (h.error) lines.push(h.error);
  if (phones) lines.push(t`Handy verbunden über: ${phones}`);
  $('hs-status').replaceChildren(...lines.map((line) => el('span', { className: line === h.error ? 'line bad' : 'line' }, line)));
  $('hs-switch').textContent = h.running ? t('Hotspot jetzt stoppen') : t('Hotspot jetzt starten');
}

// Asks again every few seconds; one timer, also after a button press.
async function watchHotspot(request) {
  clearTimeout(hotspotTimer);
  try {
    showHotspot(await (request || api('/api/hotspot')));
  } catch (error) {
    if (request) showErrors(error.message.split('\n'));
  }
  clearTimeout(hotspotTimer);
  hotspotTimer = setTimeout(watchHotspot, 5000);
}

$('hs-switch').addEventListener('click', () => {
  if (dirty) { showErrors([t('Erst speichern oder verwerfen.')]); return; }
  showErrors([]);
  $('hs-status').textContent = t('Schaltet …');
  watchHotspot(api('/api/hotspot', 'POST', { on: !hotspotRunning }));
});
$('hs-enabled').addEventListener('change', (e) => { config.hotspot.enabled = e.target.checked; changed(); });
$('hs-ssid').addEventListener('input', (e) => { config.hotspot.ssid = e.target.value; changed(); });
$('hs-password').addEventListener('input', (e) => { config.hotspot.password = e.target.value; changed(); });

/* ---------- pairing ---------- */

let pairingTimer = null;
let pairingOpen = false;

function showPairing(p) {
  pairingOpen = p.open;
  $('pair').textContent = p.open ? t('Kopplung abbrechen') : t('Kopplung starten');
  const box = $('pairing');
  clearTimeout(pairingTimer);
  if (!p.open) {
    box.replaceChildren(el('p', { class: 'hint' }, p.paired ? t('Handy wurde gekoppelt.') : p.pinSet ? '' : t('Erst eine PIN setzen und speichern.')));
    return;
  }
  const minutes = Math.floor(p.secondsLeft / 60);
  const seconds = String(p.secondsLeft % 60).padStart(2, '0');
  box.replaceChildren(
    ...(p.qr ? [el('p', { class: 'hint' }, t('In der App „QR-Code scannen“:')), el('img', { class: 'qr', src: p.qr, alt: t('QR-Code zum Koppeln') })] : []),
    el('p', { class: 'hint' }, t('Code für das Handy:')),
    el('p', { class: 'code' }, p.code),
    el('p', { class: 'hint' }, t`Noch ${minutes}:${seconds} gültig, höchstens 3 Fehlversuche.`),
    el('p', { class: 'hint' }, p.apk ? t('App im Handy-Browser laden:') : t('Die App-Datei (APK) fehlt auf diesem PC.')),
    ...(p.apk ? p.urls.map((url) => el('p', { class: 'url' }, url)) : []),
    ...(p.appQr ? [el('img', { class: 'qr', src: p.appQr, alt: t('QR-Code zum Laden der App') })] : []),
  );
  pairingTimer = setTimeout(() => attempt(async () => showPairing(await api('/api/pairing'))), 1000);
}

$('pair').addEventListener('click', () => attempt(async () => {
  if (dirty) throw new Error(t('Erst speichern oder verwerfen.'));
  showPairing(await api('/api/pairing', 'POST', { open: !pairingOpen }));
}));

$('diagnose').addEventListener('click', () => attempt(async () => {
  $('diagnostics').textContent = (await api('/api/diagnostics')).text;
  $('diagnostics').hidden = $('diagnose-copy').hidden = false;
}));
$('diagnose-copy').addEventListener('click', () => attempt(async () => {
  await navigator.clipboard.writeText($('diagnostics').textContent);
  $('diagnose-copy').textContent = t('Kopiert');
}));
$('save').addEventListener('click', save);
$('reload').addEventListener('click', load);
$('plugins-open').addEventListener('click', () => attempt(async () => {
  await loadPlugins();
  renderPlugins();
  $('plugin-dialog').showModal();
}));
$('plugins-close').addEventListener('click', () => { $('plugin-dialog').close(); renderInspector(); });
$('plugins-reload').addEventListener('click', () => attempt(async () => {
  await loadPlugins('/api/plugins/reload', 'POST');
  renderPlugins();
  say(t('Plugins neu geladen'));
}));
$('add-page').addEventListener('click', () => addPage(false));
$('add-folder').addEventListener('click', () => addPage(true));
$('accent').addEventListener('input', (e) => { config.accent = e.target.value; applyAccent(); changed(); });
$('pin').addEventListener('input', (e) => { config.pin = e.target.value; changed(); });
$('chef-url').addEventListener('input', (e) => { config.chefUrl = e.target.value.trim(); changed(); });
$('chef-token').addEventListener('input', (e) => { config.chefToken = e.target.value.trim(); changed(); });
$('icon-search').addEventListener('input', (e) => fillIcons(e.target.value));
$('icon-close').addEventListener('click', () => $('icons').close());

const tokenLabel = () => t('Token neu erzeugen');
let tokenTimer = null;
$('token').addEventListener('click', () => attempt(async () => {
  if (dirty) throw new Error(t('Erst speichern oder verwerfen.'));
  if (!tokenTimer) {
    $('token').textContent = t('Wirklich? Handy wird getrennt');
    tokenTimer = setTimeout(() => { tokenTimer = null; $('token').textContent = tokenLabel(); }, 4000);
    return;
  }
  clearTimeout(tokenTimer);
  tokenTimer = null;
  $('token').textContent = tokenLabel();
  await api('/api/token', 'POST');
  await load();
  say(t('Neues Token erzeugt'));
}));

$('lang').addEventListener('change', (e) => attempt(async () => {
  useLanguage(await api('/api/language', 'PUT', { setting: e.target.value }));
  render();
  renderPlugins();
  watchHotspot();
  if (pairingOpen) showPairing(await api('/api/pairing'));
  if (dirty) say(t('Nicht gespeicherte Änderungen')); else say(t('Geladen'));
}));

addEventListener('beforeunload', (e) => { if (dirty) e.preventDefault(); });
addEventListener('keydown', (e) => {
  if ((e.ctrlKey || e.metaKey) && e.key === 's') {
    e.preventDefault();
    if (dirty) save();
  }
});

(async () => {
  await attempt(async () => { useLanguage(await api('/api/language')); });
  await attempt(async () => { iconSet = await (await fetch('/icons.json')).json(); });
  await load();
  attempt(showUpdate);
  watchHotspot();
  watchUsb();
})();
