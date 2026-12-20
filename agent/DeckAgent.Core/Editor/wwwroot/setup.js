'use strict';

// The setup assistant. It only uses what the editor uses: the settings, the pairing window, the plugin list.
// German is the key, the server sends the English table (as in editor.js).
let lang = 'de';
let table = {};
function t(first, ...args) {
  const key = Array.isArray(first) ? first.reduce((text, part, i) => text + (i ? '{' + (i - 1) + '}' : '') + part, '') : first;
  let text = key;
  if (lang !== 'de') {
    text = table[key];
    if (text === undefined) { console.error('missing translation: ' + key); text = key; }
  }
  return text.replace(/\{(\d+)\}/g, (m, i) => (args[i] ?? m));
}

const $ = (id) => document.getElementById(id);

function el(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props)) {
    if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
    else if (key in node && !key.includes('-')) node[key] = value;
    else node.setAttribute(key, value);
  }
  node.append(...children.filter((c) => c !== null && c !== undefined && c !== false));
  return node;
}

async function api(path, method = 'GET', body) {
  const response = await fetch(path, {
    method,
    headers: method === 'GET' ? {} : { 'Content-Type': 'application/json' },
    body: method === 'GET' ? undefined : JSON.stringify(body ?? {}),
  });
  if (response.status === 401) throw new Error(t('Sitzung abgelaufen. Bitte den Editor über das Tray-Symbol neu öffnen.'));
  const data = await response.json().catch(() => ({}));
  if (!response.ok) throw new Error((data.errors || [String(response.status)]).join('\n'));
  return data;
}

function showError(text) {
  $('errors').textContent = text;
  $('errors').hidden = !text;
}

async function attempt(work) {
  showError('');
  try { await work(); return true; } catch (e) { showError(e.message); return false; }
}

// ---------- settings ----------
// Read again before every change, so that nothing saved elsewhere is overwritten.
async function change(edit) {
  const config = await api('/api/config');
  edit(config);
  await api('/api/config', 'PUT', config);
}

async function setPlugin(id, edit) {
  await change((config) => {
    config.plugins ??= {};
    const entry = config.plugins[id] ??= { enabled: false, values: {} };
    entry.values ??= {};
    edit(entry);
  });
}

// ---------- timers of the page that is shown ----------
let timers = [];
let turn = 0;
function every(ms, work) {
  const mine = turn;
  const run = async () => {
    try { await work(); } catch { /* the next run tries again */ }
    if (mine === turn) timers.push(setTimeout(run, ms));
  };
  run();
}

// ---------- pages ----------
let info = null;
let chosenPlugin = null; // opened for one plugin only, from the editor

function welcome(body) {
  const select = el('select', { id: 'lang' },
    el('option', { value: 'auto' }, t('Wie das System')),
    el('option', { value: 'de' }, 'Deutsch'),
    el('option', { value: 'en' }, 'English'));
  select.value = info.language.setting;
  select.addEventListener('change', () => attempt(async () => {
    useLanguage(await api('/api/language', 'PUT', { setting: select.value }));
    await show(current);
  }));
  body.append(
    el('p', {}, t('DeskPanel macht aus einem alten Handy ein Bedienfeld für diesen PC. Dieser Assistent richtet alles in wenigen Schritten ein. Du kannst ihn jederzeit erneut starten.')),
    el('label', {}, t('Sprache'), select),
    el('p', { className: 'hint' }, t`Installiert in: ${info.folder}`));
}

async function permissions(body) {
  const config = await api('/api/config');
  body.append(el('p', {}, info.admin
    ? t('DeskPanel läuft mit Administratorrechten. Die braucht es nur, um Temperaturen und Auslastung zu lesen. Gefragt wurde einmal bei der Installation.')
    : t('DeskPanel läuft ohne Administratorrechte. Alles funktioniert, nur manche Sensorwerte (vor allem Temperaturen) fehlen.')));
  if (info.autostart !== null && info.autostart !== undefined) {
    const box = el('input', { type: 'checkbox', checked: info.autostart });
    box.addEventListener('change', () => attempt(async () => {
      const result = await api('/api/setup/autostart', 'POST', { on: box.checked });
      info.autostart = result.autostart;
      box.checked = Boolean(result.autostart);
      if (!result.ok) throw new Error(t('Der Autostart konnte nicht geändert werden.'));
    }));
    body.append(el('label', { className: 'check' }, box, t('DeskPanel mit Windows starten')));
  }
  if (info.firewall !== null && info.firewall !== undefined) {
    body.append(el('p', { className: info.firewall ? 'ok' : 'hint' }, info.firewall
      ? t('Firewall: Freigabe fürs eigene Netz ist angelegt.')
      : t('Firewall: keine Freigabe angelegt. Falls Windows fragt, „Private Netzwerke“ erlauben.')));
  }
  body.append(el('label', {}, config.pin ? t('PIN fürs Handy') : t('Lege eine PIN fürs Handy fest (4–8 Ziffern)'),
    el('input', { id: 'pin', inputMode: 'numeric', maxLength: 8, value: config.pin || '', autocomplete: 'off' })));
}

async function savePin() {
  const pin = $('pin').value.trim();
  if (!/^[0-9]{4,8}$/.test(pin)) throw new Error(t('Bitte eine PIN aus 4 bis 8 Ziffern eingeben.'));
  const config = await api('/api/config');
  if (config.pin !== pin) await change((c) => { c.pin = pin; });
}

function pairing(body) {
  const box = el('div', { className: 'card' });
  const live = el('p', { role: 'status' });
  body.append(
    el('p', {}, t('Handy und PC müssen im selben WLAN sein. Auf dem Handy die DeskPanel-App öffnen.')),
    el('button', { type: 'button', className: 'primary', onclick: () => attempt(async () => { await api('/api/pairing', 'POST', { open: true }); }) }, t('Kopplung starten')),
    box, live);
  let shown = '';
  every(1500, async () => {
    const p = await api('/api/pairing');
    const usb = await api('/api/usb');
    const connected = usb.phones.length > 0;
    live.className = connected || p.paired ? 'ok' : 'hint';
    live.textContent = connected ? t('Verbunden.') : p.paired ? t('Gekoppelt. Warte auf die Verbindung …') : p.open ? t`Warte auf das Handy … noch ${p.secondsLeft} s` : '';
    const key = p.open ? p.code + p.urls.join() : '';
    if (key === shown) return;
    shown = key;
    box.replaceChildren(...(!p.open ? [el('p', { className: 'hint' }, t('Der Code gilt 10 Minuten und nur einmal.'))] : [
      p.apk && el('p', {}, t('1. Noch keine App? Diesen Code mit der Handykamera scannen und die App installieren:')),
      p.appQr && el('img', { className: 'qr', src: p.appQr, alt: t('QR-Code zum Laden der App') }),
      ...(p.apk ? p.urls.map((url) => el('p', { className: 'url' }, url)) : []),
      el('p', {}, t('2. In der App „QR-Code scannen“ und diesen Code scannen:')),
      p.qr && el('img', { className: 'qr', src: p.qr, alt: t('QR-Code zum Koppeln') }),
      el('p', {}, t`Ohne Kamera: diesen Code eintippen: ${p.code}`),
    ]).filter(Boolean));
  });
}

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

async function connection(body) {
  const config = await api('/api/config');
  const box = el('input', { type: 'checkbox', checked: config.usb !== false });
  box.addEventListener('change', () => attempt(() => change((c) => { c.usb = box.checked; })));
  const state = el('p', { role: 'status' });
  const result = el('p', { role: 'status' });
  const install = el('button', { type: 'button', hidden: true }, t('App über USB installieren'));
  install.addEventListener('click', () => attempt(async () => {
    install.disabled = true;
    result.textContent = t('Installiere …');
    try {
      const answer = await api('/api/setup/install-app', 'POST');
      result.className = answer.ok ? 'ok' : 'bad';
      result.textContent = answer.message;
    } finally { install.disabled = false; }
  }));
  const test = el('p', { role: 'status' });
  body.append(
    el('p', {}, t('WLAN ist der normale Weg und funktioniert immer. Ein USB-Kabel ist eine Zugabe: Steckt es, wird es bevorzugt.')),
    el('div', { className: 'card' },
      el('label', { className: 'check' }, box, t('USB nutzen, wenn ein Kabel steckt (freiwillig)')),
      el('p', { className: 'hint' }, t('Nur für USB, einmalig am Handy: Einstellungen → Über das Telefon → sieben Mal auf „Build-Nummer“ tippen, dann in den Entwickleroptionen „USB-Debugging“ einschalten.')),
      state, install, result),
    el('button', { type: 'button', onclick: () => attempt(async () => {
      const usb = await api('/api/usb');
      test.className = usb.phones.length ? 'ok' : 'bad';
      test.textContent = usb.phones.length
        ? t`Verbindung steht: ${usb.phones.map((p) => ({ usb: 'USB', hotspot: 'Hotspot' }[p] || 'WLAN')).join(', ')}`
        : t('Kein Handy verbunden. Ist die App offen, gekoppelt und im selben WLAN wie der PC?');
    }) }, t('Verbindung testen')),
    test);
  every(2000, async () => {
    const usb = await api('/api/usb');
    state.textContent = usbText(usb);
    install.hidden = usb.state !== 'ready';
  });
}

async function selection(body) {
  const plugins = await api('/api/plugins');
  body.append(el('p', {}, t('Nur was du ankreuzt, wird eingeschaltet. Alles lässt sich später im Editor ändern.')));
  for (const p of plugins) {
    const box = el('input', { type: 'checkbox', checked: p.enabled, disabled: p.errors.length > 0 });
    box.addEventListener('change', () => attempt(() => setPlugin(p.id, (entry) => { entry.enabled = box.checked; })));
    body.append(el('div', { className: 'card' },
      el('label', { className: 'check' }, box, p.name),
      el('p', { className: 'hint' }, p.errors.length ? p.errors.join(' ') : p.setup?.steps?.[0]?.text || '')));
  }
  if (!plugins.length) body.append(el('p', { className: 'hint' }, t('Keine Plugins gefunden.')));
}

function setupFields(plugin) {
  return (plugin.setup.fields || []).map((key) => {
    const f = plugin.settings.find((x) => x.key === key);
    const value = plugin.values[key] ?? '';
    let input;
    if (f.type === 'select') {
      input = el('select', {}, ...(f.options || []).map((o) => el('option', { value: o.value }, o.label)));
      input.value = value;
    } else if (f.type === 'bool') {
      input = el('input', { type: 'checkbox', checked: value === 'true' });
    } else {
      const stored = plugin.hasSecret.includes(key);
      input = el('input', { type: f.type === 'secret' ? 'password' : f.type === 'number' ? 'number' : 'text', value,
        autocomplete: f.type === 'secret' ? 'new-password' : 'off', placeholder: stored ? t('gespeichert – leer lassen zum Behalten') : '' });
    }
    input.dataset.key = key;
    return el('label', { className: f.type === 'bool' ? 'check' : '' }, f.label, input);
  });
}

async function onePlugin(body, id) {
  const plugin = (await api('/api/plugins')).find((p) => p.id === id);
  if (!plugin?.setup) { body.append(el('p', {}, t('Für dieses Plugin ist nichts einzurichten.'))); return; }
  const result = el('p', { role: 'status' });
  const fields = el('div', {}, ...setupFields(plugin));
  const test = el('button', { type: 'button', className: 'primary' }, t('Speichern und Verbindung testen'));
  test.addEventListener('click', () => attempt(async () => {
    test.disabled = true;
    result.className = 'hint';
    result.textContent = t('Teste …');
    try {
      await savePlugin(id, fields);
      const answer = await api('/api/plugins/test', 'POST', { plugin: id });
      result.className = answer.ok ? 'ok' : 'bad';
      result.textContent = answer.message;
    } catch (e) {
      result.textContent = '';
      throw e;
    } finally { test.disabled = false; }
  }));
  body.append(
    el('ol', { className: 'steps' }, ...plugin.setup.steps.map((step) => el('li', {}, step.text,
      step.link && el('div', {}, el('a', { href: step.link, target: '_blank', rel: 'noreferrer' }, step.link)),
      step.copy && el('div', {}, el('code', {}, step.copy), ' ', el('button', { type: 'button', onclick: (e) => attempt(async () => {
        await navigator.clipboard.writeText(step.copy);
        e.target.textContent = t('Kopiert');
      }) }, t('Kopieren')))))),
    fields, plugin.setup.test && test, result);
}

async function savePlugin(id, fields) {
  await setPlugin(id, (entry) => {
    entry.enabled = true;
    for (const input of fields.querySelectorAll('[data-key]')) {
      entry.values[input.dataset.key] = input.type === 'checkbox' ? String(input.checked) : input.value.trim();
    }
  });
}

const SENSORS = () => ({ cpu: t('CPU-Auslastung'), cpuTemp: t('CPU-Temperatur'), gpu: t('GPU-Auslastung'), gpuTemp: t('GPU-Temperatur'),
  vram: t('Grafikspeicher'), ram: t('Arbeitsspeicher'), ssd: 'SSD', hdd: 'HDD' });
const REASONS = () => ({ noAdmin: t('Agent läuft ohne Administratorrechte'), noDriver: t('Sensortreiber PawnIO fehlt am PC'),
  noSensor: t('Sensor nicht verfügbar'), noGpu: t('Keine unterstützte Grafikkarte'), nvidiaOnly: t('Nur bei NVIDIA-Grafikkarten'),
  noDisk: t('Kein Laufwerk dieser Art'), unsupported: t('Auf diesem System nicht unterstützt'), wait: t('Sensor antwortet noch nicht'),
  error: t('Sensorfehler, siehe Log'), noValues: t('Noch keine Werte') });

async function sensors(body) {
  const wait = el('p', { className: 'hint' }, t('Lese die Sensoren …'));
  body.append(wait);
  const list = await api('/api/sensors');
  wait.remove();
  body.append(el('table', {}, el('tbody', {}, ...list.map((s) => el('tr', {},
    el('td', {}, SENSORS()[s.id] || s.id),
    el('td', { className: s.ok ? 'ok' : 'bad' }, s.ok ? 'OK' : t`nicht verfügbar: ${REASONS()[s.reason] || s.reason}`))))),
  el('p', { className: 'hint' }, t('Fehlende Werte sind kein Fehler der Einrichtung: Nicht jeder PC hat jeden Sensor.')));
}

async function finish(body) {
  const [plugins, usb] = await Promise.all([api('/api/plugins'), api('/api/usb')]);
  const on = plugins.filter((p) => p.enabled).map((p) => p.name);
  body.append(
    el('p', {}, usb.phones.length ? t('Das Handy ist verbunden.') : t('Noch kein Handy verbunden. Die Kopplung lässt sich jederzeit nachholen.')),
    el('p', {}, on.length ? t`Aktive Plugins: ${on.join(', ')}` : t('Keine Plugins eingeschaltet.')),
    el('p', {}, t('DeskPanel läuft bereits im Infobereich. Dort findest du den Editor und diese Einrichtung wieder.')));
}

async function steps() {
  if (chosenPlugin) return [{ title: t('Plugin einrichten'), draw: (b) => onePlugin(b, chosenPlugin) }];
  const list = [
    { title: t('Willkommen'), draw: welcome },
    { title: t('Rechte und PIN'), draw: permissions, leave: savePin, noSkip: true },
    { title: t('Handy koppeln'), draw: pairing },
    { title: t('Verbindung'), draw: connection },
    { title: t('Plugins auswählen'), draw: selection },
  ];
  for (const p of await api('/api/plugins')) {
    if (p.enabled && p.setup) list.push({ title: p.setup.title, draw: (b) => onePlugin(b, p.id) });
  }
  list.push({ title: t('Diagnose'), draw: sensors }, { title: t('Fertig'), draw: finish });
  return list;
}

let current = 0;
let pages = [];

async function show(index) {
  turn++;
  timers.forEach(clearTimeout);
  timers = [];
  showError('');
  pages = await steps();
  current = Math.max(0, Math.min(index, pages.length - 1));
  const page = pages[current];
  const last = current === pages.length - 1;
  $('title').textContent = page.title;
  $('status').textContent = chosenPlugin ? '' : t`Schritt ${current + 1} von ${pages.length}`;
  $('progress').max = pages.length;
  $('progress').value = current + 1;
  $('back').textContent = t('Zurück');
  $('back').hidden = current === 0;
  $('skip').textContent = t('Überspringen');
  $('skip').hidden = last || page.noSkip === true;
  $('next').textContent = last ? t('Fertig, Editor öffnen') : t('Weiter');
  const body = el('div');
  $('body').replaceChildren(body);
  await attempt(() => Promise.resolve(page.draw(body)));
}

function useLanguage(answer) {
  lang = answer.language;
  table = answer.table || {};
  info.language = answer;
  document.documentElement.lang = lang;
  document.title = 'DeskPanel Setup';
}

$('back').addEventListener('click', () => show(current - 1));
$('skip').addEventListener('click', () => show(current + 1));
$('next').addEventListener('click', () => attempt(async () => {
  if (pages[current].leave) await pages[current].leave();
  if (current < pages.length - 1) { await show(current + 1); return; }
  if (!chosenPlugin) await api('/api/setup/done', 'POST');
  location.href = '/';
}));

attempt(async () => {
  chosenPlugin = new URLSearchParams(location.hash.slice(1)).get('plugin');
  info = await api('/api/setup');
  useLanguage(await api('/api/language'));
  await show(0);
});
