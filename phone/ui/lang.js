/* DeskPanel phone texts. German is the key, English the translation (the same idea as the PC side).
   t('Text') or t('Text {0}', value). The choice is kept in localStorage: "auto" follows the phone, or "de" / "en".
   ES2019 only: runs in Android System WebView 79. */
(function () {
  'use strict';

  var EN = {
    'Klar': 'Clear',
    'Meist klar': 'Mostly clear',
    'Teils bewölkt': 'Partly cloudy',
    'Bedeckt': 'Overcast',
    'Nebel': 'Fog',
    'Nieselregen': 'Drizzle',
    'Regen': 'Rain',
    'Schnee': 'Snow',
    'Schauer': 'Showers',
    'Schneeschauer': 'Snow showers',
    'Gewitter': 'Thunderstorm',
    'Keine Wetterdaten': 'No weather data',
    'QR-Code scannen': 'Scan QR code',
    'Das ist kein DeskPanel-Code.': 'That is not a DeskPanel code.',
    'Ohne Kamera-Erlaubnis bitte den Code eintippen.': 'Without camera permission, please type the code.',
    'App aktualisieren': 'Update the app',
    'PC-Agent aktualisieren': 'Update the PC agent',
    'Agent läuft ohne Administratorrechte': 'PC agent runs without administrator rights',
    'Sensortreiber PawnIO fehlt am PC': 'PawnIO sensor driver is missing on the PC',
    'Sensor nicht verfügbar': 'Sensor not available',
    'Keine unterstützte Grafikkarte': 'No supported graphics card',
    'Kein Laufwerk dieser Art': 'No drive of this kind',
    'Auf diesem System nicht unterstützt': 'Not supported on this system',
    'Sensor antwortet noch nicht': 'Sensor does not answer yet',
    'Sensorfehler, siehe Diagnose am PC': 'Sensor error, see diagnostics on the PC',
    'Noch keine Werte vom PC': 'No values from the PC yet',
    'PC-Agent ist veraltet, bitte am PC aktualisieren': 'The PC agent is outdated, please update it on the PC',
    'Diese App ist veraltet, bitte aktualisieren': 'This app is outdated, please update it',
    'Temperatur': 'Temperature',
    'Wetter …': 'Weather …',
    '{0}° bis {1}°': '{0}° to {1}°',
    'Kein Kalender': 'No calendar',
    'Keine Termine': 'No events',
    'Heute': 'Today',
    'Morgen': 'Tomorrow',
    'Dienste': 'Services',
    '{0} offline': '{0} offline',
    ' · Stand {0}': ' · as of {0}',
    'Verbinde …': 'Connecting …',
    'Ausgefallen: {0}': 'Down: {0}',
    'STUMM': 'MUTED',
    'AN': 'ON',
    'Neu koppeln': 'Pair again',
    'PC offline': 'PC offline',
    'Bildschirm anlassen': 'Keep screen on',
    'Noch nicht gekoppelt.': 'Not paired yet.',
    'Tippe 5× oben links, um die Einstellungen zu öffnen.': 'Tap 5× at the top left to open settings.',
    'Lädt …': 'Loading …',
    'Widget: PC offline': 'Widget: PC offline',
    'Plugin-Seite nicht verfügbar': 'Plugin page not available',
    'PC offline: nichts ausgeführt': 'PC offline: nothing ran',
    'Keine Antwort vom PC': 'No answer from the PC',
    'Aktion fehlgeschlagen': 'Action failed',
    'Verbunden über {0}': 'Connected over {0}',
    'Der PC-Hotspot ist an. Dieses Handy damit verbinden.': 'The PC hotspot is on. Connect this phone to it.',
    'Gesperrt, bitte kurz warten': 'Locked, please wait',
    'Falsche PIN': 'Wrong PIN',
    '30 Sekunden gesperrt': 'Locked for 30 seconds',
    'Abbrechen': 'Cancel',
    'Löschen': 'Delete',
    'PIN eingeben': 'Enter PIN',
    'Android-Launcher': 'Android launcher',
    'Einstellungen': 'Settings',
    'App schließen': 'Close app',
    'Menü': 'Menu',
    'Zurück zum Panel': 'Back to panel',
    'PC nicht gefunden. Adresse eintragen.': 'PC not found. Enter the address.',
    'PC nicht erreichbar.': 'PC not reachable.',
    'Am PC erst „Kopplung starten“.': 'On the PC, start pairing first.',
    'Am PC erst eine PIN setzen.': 'Set a PIN on the PC first.',
    'Falscher Code.': 'Wrong code.',
    'Gegenstelle ist nicht dein PC.': 'The other side is not your PC.',
    'PC-Adresse': 'PC address',
    'leer = automatisch suchen': 'empty = search automatically',
    'PC-Port': 'PC port',
    'Kopplungs-Code': 'Pairing code',
    'gekoppelt (neu: Code vom PC)': 'paired (new: code from PC)',
    '6 Ziffern aus dem PC-Editor': '6 digits from the PC editor',
    'Koppeln': 'Pair',
    'Der Code hat 6 Ziffern.': 'The code has 6 digits.',
    'Kopple …': 'Pairing …',
    'Server-URL (optional)': 'Server URL (optional)',
    'Server-Token': 'Server token',
    'gespeichert (leer = behalten)': 'saved (empty = keep)',
    'Speichern': 'Save',
    'Die PIN änderst du im Editor am PC.': 'Change the PIN in the editor on the PC.',
    'App aktualisieren': 'Update app',
    'Display-Automatik erlauben': 'Allow display control',
    'Gekoppelt.': 'Paired.',
    'Kopplung fehlgeschlagen.': 'Pairing failed.',
    'Zurück': 'Back',
    'Sprache': 'Language',
    'Automatisch': 'Automatic',
  };

  var KEY = 'deskpanel.lang';

  // The app keeps the choice natively: WebView storage is switched off there, so localStorage alone loses it.
  function setting() {
    try {
      var stored = window.DeskNative && window.DeskNative.language && window.DeskNative.language();
      if (stored === "auto" || stored === "de" || stored === "en") return stored;
    } catch (e) { /* no bridge */ }
    try { var saved = window.localStorage.getItem(KEY); if (saved === 'de' || saved === 'en') return saved; } catch (e) { /* no storage */ }
    return 'auto';
  }

  function resolve(value) {
    if (value === 'de' || value === 'en') return value;
    var system = navigator.language || '';
    try { if (window.DeskNative && window.DeskNative.systemLanguage) system = window.DeskNative.systemLanguage() || system; } catch (e) { /* no bridge */ }
    return /^de/i.test(system) ? 'de' : 'en';
  }

  var language = resolve(setting());

  function t(key) {
    var text = key;
    if (language !== 'de') {
      text = Object.prototype.hasOwnProperty.call(EN, key) ? EN[key] : undefined;
      // Never fall back to German silently: log it, and show the key only as the last resort.
      if (text === undefined) { if (window.console) console.error('missing translation: ' + key); text = key; }
    }
    var args = arguments;
    return text.replace(/\{(\d+)\}/g, function (m, i) { return args[+i + 1] === undefined ? m : args[+i + 1]; });
  }

  window.DeskLang = {
    t: t,
    language: function () { return language; },
    setting: setting,
    locale: function () { return language === 'de' ? 'de-DE' : 'en-GB'; },
    /** Saves the choice; the caller reloads the page to apply it. */
    choose: function (value) {
      try { window.localStorage.setItem(KEY, value); } catch (e) { /* no storage */ }
      if (window.DeskNative) window.DeskNative.post(JSON.stringify({ type: 'setLanguage', language: value }));
    },
    table: EN,
  };
  document.documentElement.lang = language;
})();
