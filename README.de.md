<p align="center"><a href="README.md">English</a> · <b>Deutsch</b></p>

<h1 align="center">DeskPanel</h1>

<p align="center"><b>Aus einem alten Android-Handy ein Makropad und Status-Panel für den PC machen.</b></p>

<p align="center">
  <a href="#download">Download</a> ·
  <a href="#auf-dem-pc-installieren">Installation</a> ·
  <a href="#auf-dem-handy-installieren">Android-App</a> ·
  <a href="#plugins">Plugins</a> ·
  <a href="#auf-dem-pc-deinstallieren">Deinstallation</a> ·
  <a href="#fehlersuche">Fehlersuche</a> ·
  <a href="#so-funktioniert-es">So funktioniert es</a>
</p>

<p align="center">
  <a href="https://github.com/teamnils/DeskPanel/releases/latest"><img alt="Neueste Version" src="https://img.shields.io/github/v/release/teamnils/DeskPanel"></a>
  <a href="https://github.com/teamnils/DeskPanel/releases"><img alt="Downloads" src="https://img.shields.io/github/downloads/teamnils/DeskPanel/total"></a>
  <a href="LICENSE"><img alt="Lizenz: MIT" src="https://img.shields.io/github/license/teamnils/DeskPanel"></a>
  <img alt="Plattformen: Windows, Linux und Android" src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20Android-blue">
</p>

Links auf dem Handy Uhr, Last und (optional) Wetter, Termine und Serverstatus, rechts ein Makropad.

<p align="center"><img alt="Hauptbildschirm mit Uhr, Statusspalte und Makropad" src="phone/preview/screenshots/01-main.png"></p>

## Download

Die Windows-Dateien und `DeskPanel.apk` gibt es im [neuesten Release](https://github.com/teamnils/DeskPanel/releases/latest).
Die Dateien sind nicht code-signiert (kein bezahltes Zertifikat, dies ist ein Hobbyprojekt). Deshalb zeigt Windows
SmartScreen eventuell *Der Computer wurde durch Windows geschützt* / „Unbekannter Herausgeber“: **Weitere Informationen →
Trotzdem ausführen**. Der Quellcode ist öffentlich, du kannst alles [selbst bauen](#selbst-bauen). Ob eine Datei
unverändert ist, prüfst du mit dem SHA-256-Hash:

```powershell
Get-FileHash .\DeskPanel-Setup-2.0.2.exe -Algorithm SHA256
```

| Datei (Release v2.0.2, Vorabversion) | SHA-256 |
|---|---|
| `DeskPanel-Setup-2.0.2.exe` (Windows-Setup mit Installationsort, Optionen und Deinstallation) | `c2498dcf7e6b7cb37e4ef0338895e3878d0a4092730a2da9b91c3e858101a3f9` |
| `DeskPanel-2.0.2-x86_64.AppImage` (Linux) | `a069e4a1483b931a322b49628e77b723643617f80245ef60fe12c49e5dea98a8` |
| `DeskPanel-2.0.2.apk` (Android-App, Deutsch und Englisch) | `9a08833ebc1363ce6f148cfb615468e1b08317f2c27b3f328f3457fa6f9af328` |

Release v2.0.2 ist als Vorabversion markiert (Setup und Deinstallation sind noch nicht auf einem echten System getestet). Öffne es über die [Releases-Seite](https://github.com/teamnils/DeskPanel/releases/tag/v2.0.2); *latest* zeigt weiter auf 2.0.1.

Alle Hashes stehen auch in `SHA256SUMS.txt` im Release. Unter Linux die Datei neben das AppImage legen und
`sha256sum -c SHA256SUMS.txt --ignore-missing` ausführen.

### Linux

Die Linux-Version ist derselbe Agent ohne Tray-Symbol und **weniger getestet als die Windows-Version** (siehe unten).
Der SmartScreen-Hinweis gilt nur für Windows; unter Linux muss das AppImage nur ausführbar sein.

```bash
chmod +x DeskPanel-2.0.2-x86_64.AppImage
./DeskPanel-2.0.2-x86_64.AppImage                   # startet den Agent, zeigt den Editor-Link, öffnet den Browser
./DeskPanel-2.0.2-x86_64.AppImage --autostart on    # beim Login starten (~/.config/autostart/deskpanel.desktop)
./DeskPanel-2.0.2-x86_64.AppImage --lang de         # Sprache festlegen: auto, de oder en
```

Für die passenden Buttons werden `xdotool` (Tasten, Text), `wmctrl` (Fenster nach vorn) und `pactl` (Lautstärke,
Mikrofon) gebraucht; Tastatur-Buttons funktionieren nur unter X11. Die Konfiguration liegt in `~/.config/deskpanel`.
Vorerst nur unter Windows: virtueller Bildschirm, Bildschirmspiegelung mit Touch, Icons aus Programmen und eigene
Icon-Bilder, CPU-Temperatur, GPU-Werte. Starten AppImages nicht (kein FUSE), hilft `--appimage-extract-and-run`.

**Deinstallation unter Linux:** Das AppImage braucht keine Installation, also einfach die Datei löschen. Um vorher
auch Konfiguration und Autostart-Eintrag zu entfernen, `./DeskPanel-2.0.2-x86_64.AppImage --uninstall` ausführen
(mit `--yes` ohne Rückfrage). Das löscht `~/.config/deskpanel` und `~/.config/autostart/deskpanel.desktop`.

## Sprache

App und PC-Editor gibt es auf Deutsch und Englisch. Sie folgen der Systemsprache (Deutsch bei deutschen Systemen,
sonst Englisch). Umstellen: *Sprache* in den Editor-Einstellungen (PC, gilt sofort) und in den Handy-Einstellungen
(5× auf die Uhr tippen → PIN → *Einstellungen*; die Seite lädt dabei neu). Plugins können ihre Namen und Beschriftungen
selbst übersetzen, siehe [PLUGINS.md](PLUGINS.md).

## Was getestet wurde

Dies ist ein Hobbyprojekt für einen PC und ein Handy. Bitte vor dem Verlass darauf lesen.

| Was | Stand |
|---|---|
| Handy: Huawei P Smart (FIG-LX1), Android 9, EMUI 9, System WebView 79 | App 1.1 und 1.2 auf dem Gerät bestätigt |
| Funktionen ab App 1.3 (In-App-Update, Display automatisch an/aus, Spiegel-Touch, Seiten nach Programm, Widgets, Plugin-Befehle) | nur automatische Tests, nicht auf dem Gerät bestätigt |
| PC-Agent | automatische Tests unter Windows 11; frühere Versionen auf einem PC installiert und benutzt |
| OBS-Plugin | gegen eine Attrappe getestet, nicht mit dem echten Programm |
| Discord-Plugin 2.0.0 | Tests decken nur das Verhalten ohne Anwendungs-ID und die Webhook-Nachricht ab |
| Spotify-Plugin | Datenfluss mit der Windows-Mediensteuerung getestet; das Widget noch nicht auf dem Handy bestätigt |
| `uninstall-deskpanel.ps1` und die Deinstallation des Setups | bis 2.0.1 unter Windows 11 real ausgeführt (eigener Ordner, Upgrade, Deinstallation). Ab 2.0.2 entfernen sie nur Dateien, die DeskPanel selbst installiert hat (in Testordnern mit Fremddateien geprüft, nicht auf einem echten System) |
| Deutsche und englische Texte | alle PC- und Handy-Texte stammen aus Übersetzungstabellen, die Unit-Tests prüfen; die PC-App lief in beiden Sprachen und wurde zur Laufzeit umgestellt. Handy-Layout auf Englisch: nur Textlängen verglichen, weder auf einem Bildschirm noch auf dem Handy angesehen |
| Linux-AppImage | unter WSL (Ubuntu 24.04) gebaut und gestartet: Editor antwortet, Plugins kopiert, Autostart und `--uninstall` funktionieren. Nicht getestet auf einem echten Desktop, mit Wayland, Audio oder Fensteraktionen |
| Andere Handys, andere Android-Versionen, Windows 10 | nicht getestet |

## Voraussetzungen

**PC:** Windows 11, 64 Bit (Windows 10 geht vielleicht, ist aber ungetestet), ein Administratorkonto, ein in Windows als
*Privat* markiertes Netzwerk und eine private IPv4-Adresse (`10.x`, `172.16–31.x` oder `192.168.x`). Optional: der
Treiber [PawnIO](https://pawnio.eu) für CPU-Temperatur und -Takt (`winget install namazso.PawnIO`).

**Handy:** Android 8.0 oder neuer mit Android System WebView 79 oder neuer, im selben lokalen Netz wie der PC.
Ein Ladegerät: Das Panel soll dauerhaft am Strom hängen.

## Auf dem PC installieren

1. Unter [Releases](../../releases) `DeskPanel-Setup-2.0.2.exe` herunterladen und starten (zur SmartScreen-Warnung siehe
   [Download](#download)).
2. Installationsort und Optionen wählen: Desktop-Verknüpfung, Startmenü-Eintrag, Start mit Windows, DeskPanel nach der
   Installation starten. Ohne Administratorrechte installiert das Setup in einen Benutzerordner.
3. Der Agent startet danach bei jeder Anmeldung und zeigt ein Tray-Symbol (ab 2.0.0 das der Desktop-App).
4. Tray-Symbol → **Öffnen** (bis 1.11: **Editor öffnen**). Eine **PIN** (4–8 Ziffern, für die Kopplung nötig) eingeben und **Speichern**.

Ein Update ist dasselbe Setup noch einmal: Der laufende Agent wird beendet, Konfiguration und eigene Plugins bleiben.

**Deinstallieren:** Funktioniert *Apps → Installierte Apps → DeskPanel → Deinstallieren* nicht, hilft das Ersatzskript aus
dem Repository (oder aus dem Installationsordner). Es fragt nach Administratorrechten, beendet Agent und Helfer, entfernt
geplante Aufgabe, Autostart-Einträge, Firewall-Regeln, Verknüpfungen und den *Apps & Features*-Eintrag und löscht den
Programmordner. Gesperrte Dateien werden beim nächsten Neustart entfernt. Deine Daten (`config.json`, Plugins, Logs)
bleiben, außer du antwortest mit Ja oder übergibst `-RemoveData`.

```powershell
powershell -ExecutionPolicy Bypass -File .\uninstall-deskpanel.ps1            # fragt nach deinen Daten
powershell -ExecutionPolicy Bypass -File .\uninstall-deskpanel.ps1 -WhatIf    # zeigt nur, was entfernt würde
```

Es werden nur Dateien entfernt, die DeskPanel installiert hat. Andere Dateien im Installationsordner bleiben, und der Ordner wird nur entfernt, wenn er danach leer ist.

Das Protokoll steht in `%TEMP%\DeskPanel-uninstall.log`.

| Ort | Inhalt |
|---|---|
| `C:\Program Files\DeskPanel` | Agent und `DeskPanel.apk` |
| `C:\ProgramData\DeskPanel\config.json` | Seiten, Buttons, PIN, Tokens, Plugin-Einstellungen (nur Administratoren) |
| `C:\ProgramData\DeskPanel\backups` | die letzten 10 Versionen der Konfiguration |
| `C:\ProgramData\DeskPanel\plugins` | Plugins (nur Administratoren dürfen schreiben) |
| `C:\ProgramData\DeskPanel\logs\agent.log` | Protokoll |
| `C:\ProgramData\DeskPanel\logs\phone.log` | was die Handy-App über sich meldet: Absturz-Stacktraces, Neustart-Gründe, ein abgestürzter WebView (wird beim Verbinden gesendet) |
| `C:\ProgramData\DeskPanel\logs\crash.log` | ein Fehler, der den Agent beendet oder fast beendet hat; nach einem Absturz startet er sich sofort selbst neu |

| Port | Zweck | Erreichbar von |
|---|---|---|
| TCP 8765 | Handy-Verbindung, Kopplung, App-Download | lokales Subnetz, nur private Adressen |
| UDP 8766 | das Handy sucht den PC | lokales Subnetz |
| zufälliger TCP-Port | Editor (Linux: 8767) | nur dieser PC (`127.0.0.1`) |

## Desktop-App

*Die Desktop-App kommt mit Version 2.0.0.* `DeskPanel.exe` ist ein Fenster mit Editor, Einstellungen,
Plugin-Seiten, Diagnose und Einrichtungsassistent, dazu ein Symbol im Infobereich (Öffnen, Status, Agent neu
starten, Beenden). Ein Browser ist nicht nötig. Der Agent versorgt das Handy auch ohne die App; **Beenden**
schließt nur die App. Schließen blendet das Fenster aus (im Editor unter **App** abschaltbar). Die App läuft
nie mit Administratorrechten. Fehlt Microsoft WebView2, sagt DeskPanel das und öffnet sich im Browser.

Einmal täglich fragt der Editor bei GitHub nach einer neueren Version und zeigt einen Link; heruntergeladen
wird nichts. Unter **App** abschaltbar.

### USB-Kabel (optional)

WLAN ist der normale Weg. Für zusätzlich ein Kabel: im Setup **USB-Kabel-Unterstützung** ankreuzen (lädt Googles `adb` von dl.google.com) und einmal **USB-Debugging** am Handy einschalten: Einstellungen → Über das Telefon → siebenmal auf *Build-Nummer* tippen → Entwickleroptionen → USB-Debugging, dann diesen PC am Handy erlauben. Wird das Kabel gezogen, wechselt das Handy selbst zu WLAN zurück. USB wurde nur gegen einen simulierten adb-Server getestet, **noch nicht mit einem echten Handy**.

## Auf dem Handy installieren

1. PC-Editor → **Kopplung starten**. Er zeigt einen 6-stelligen Code und eine Download-Adresse, 10 Minuten offen.
2. Auf dem Handy im Browser `http://<PC-Adresse>:8765/app` öffnen, die APK laden und installieren. Android fragt, ob der
   Browser Apps installieren darf: dieses eine Mal erlauben.
3. DeskPanel öffnen. **5× auf die Uhr tippen** → **Einstellungen** → Code eingeben → **Koppeln**. *PC-Adresse* leer
   lassen, dann wird automatisch gesucht.
4. Fragt die App nach **Geräteadministrator**, erlaube es, wenn sich das Display mit dem PC ausschalten soll. Die App
   nutzt nur „Bildschirm sperren“.

Die APK `DeskPanel-2.0.2.apk` gibt es auch auf der Release-Seite.

### Handy-Einstellungen

Namen nach EMUI 9 (Huawei); andere Handys haben Entsprechungen.

| Einstellung | Wert | Warum |
|---|---|---|
| Apps → Standard-Apps → Start-App | DeskPanel | das Panel ist der Startbildschirm und startet nach einem Neustart |
| Akku → App-Start → DeskPanel | manuell verwalten, alle drei Schalter an | EMUI beendet die App sonst |
| Akku-Optimierung → DeskPanel | nicht optimieren | hält die Verbindung |
| Sicherheit → Bildschirmsperre | keine | das Panel soll sofort zu sehen sein. **Die Sicherheitsgrenzen unten lesen** |
| Berechtigung zum Installieren von Apps → DeskPanel | erlauben, wenn beim ersten Update gefragt | In-App-Update |

**Das Panel verlassen:** 5× auf die Uhr tippen (oder 3 Sekunden halten) → PIN → Menü mit anderem Launcher, Einstellungen
und Beenden.

**App-Updates:** Nach dem Update des PCs auf dem Handy: 5 Taps → PIN → *Einstellungen* → **App aktualisieren** → Android-Dialog
bestätigen. Kopplung und Einstellungen bleiben. Nicht vorher deinstallieren.

**Deinstallieren:** Zuerst DeskPanel unter *Geräteadministratoren* ausschalten, den alten Launcher als Start-App wählen,
dann deinstallieren.

## Kopplung

Die Kopplung nutzt SRP-6a: Der Code wird nie über das Netz gesendet und lässt sich offline nicht erraten. Danach
authentifizieren sich Handy und PC gegenseitig per Challenge-Response; das Langzeit-Token wird nicht gesendet. Neu koppeln
(neues Handy, oder das Handy sagt *Neu koppeln*): Editor → **Token neu erzeugen** (trennt das alte Handy) → **Kopplung starten**.

## PC-Hotspot (Windows, optional)

Neu in 1.10.0, aus, bis du ihn einschaltest, und noch nicht mit echter Hardware bestätigt.

Der PC kann ein eigenes WLAN für das Handy öffnen. Das Handy spricht dann direkt mit dem PC und bekommt über
ihn auch Internet. Ohne Hotspot läuft alles wie bisher über das Heimnetz.

**Am PC, einmalig:** Editor öffnen, Abschnitt **Hotspot**: Netzwerkname und Passwort (8–63 Zeichen) eintragen,
*Hotspot automatisch starten* ankreuzen, speichern. Der Agent startet den Hotspot mit sich, prüft ihn alle
30 Sekunden und schaltet ihn beim Beenden wieder aus, aber nur, wenn er ihn selbst gestartet hat. Ein schon
laufender Hotspot bleibt, wie er ist.

**Am Handy, einmalig:** In den WLAN-Einstellungen mit diesem Netz verbinden und *automatisch verbinden*
aktiviert lassen. Welches gespeicherte Netz Android wählt, entscheidet Android; DeskPanel erzwingt nichts.
Hängt das Handy im Heim-WLAN, obwohl der Hotspot an ist, weist die App darauf hin; notfalls das Heimnetz auf
dem Panel-Handy „entfernen“. Die Kopplung gilt in jedem Netz.

Gut zu wissen:

- Nötig ist ein WLAN-Adapter, dessen Treiber den mobilen Hotspot kann (viele USB-Adapter können es nicht).
  Windows wählt den Adapter; bei zweien den unerwünschten in den Netzwerkeinstellungen deaktivieren.
- Das Band ist fest auf 2,4 GHz, damit auch Handys ohne 5 GHz verbinden können.
- Name und Passwort **ersetzen** die unter Windows *Einstellungen → Netzwerk → Mobiler Hotspot* gesetzten.
- Solange DeskPanel den Hotspot betreibt, ist Windows' *Ausschalten, wenn kein Gerät verbunden ist* aus.
- Windows stuft den Hotspot als *öffentliches* Netz ein. Das Setup legt Firewall-Regeln für die Ports 8765 und
  8766 an, die nur für die Hotspot-Adressen (192.168.137.x) gelten. Eine Installation nur für den Benutzer kann
  das nicht.

Das App-Menü zeigt, wie das Handy verbunden ist (*Hotspot* oder *WLAN*), Editor und Tray-Symbol ebenfalls.

## Buttons

Zeigt ein PC-Wert einen Strich, nennt ein Tipp auf die Zeile den Grund. Im Editor gibt es **Diagnose → Diagnose kopieren** (Versionen, Sensorzustände, nichts Persönliches) für eine Fehlermeldung.

Editor → leeres Feld anklicken → Beschriftung, Icon, Aktion → **Speichern**. Das Handy aktualisiert sich sofort.

- **Mikrofon stumm:** das Gerät wählen. Chatprogramme nutzen oft das Windows-*Kommunikationsgerät*.
- **Programm / Datei starten** schaltet um: starten, nach vorn holen oder minimieren. Das ist bei Programmen mit mehreren
  Fenstern, Store-Apps, Launchern, die ein anderes Programm starten, und reinen Tray-Programmen unvollkommen.
- **Apps** auf einer Seite: Solange diese `.exe` vorn ist, zeigt das Panel die Seite.
- Das Dateiformat zeigt [`examples/config.example.json`](examples/config.example.json). Normalerweise bearbeitest du sie nie;
  der Agent erzeugt die echte Datei mit einem zufälligen Token.

## Plugins

Editor → **Plugins verwalten** → **Aktiv** ankreuzen, Einstellungen ausfüllen, Berechtigungen ankreuzen → **Speichern**.
Eigene Plugins: Ordner nach `C:\ProgramData\DeskPanel\plugins` kopieren → **Plugins neu laden**. Wie man sie schreibt,
steht in [PLUGINS.md](PLUGINS.md) (englisch).

| Plugin | Einrichtung |
|---|---|
| OBS | OBS: *Tools → WebSocket-Servereinstellungen* → aktivieren, Passwort ins Plugin kopieren (Port 4455) |
| Discord | Einmal die eigene Discord-Anwendungs-ID eintragen (siehe unten), dann in Discord auf *Autorisieren* klicken. Für Nachrichten die Webhook-URL eines Kanals eintragen |
| Spotify | aktivieren; Player-Seite oder Widget hinzufügen. Liest und steuert Spotify über die Windows-Mediensteuerung: kein Konto, kein Schlüssel |
| Bildschirm spiegeln | aktivieren, Button *Seite / Ordner öffnen → Plugin-Seite: Bildschirm …* anlegen. Touch ist aus, bis du ihn auf der Seite einschaltest |
| Beispiel | Ausgangspunkt für eigene Plugins |

**Discord-Anwendungs-ID:** Im [Discord-Entwicklerportal](https://discord.com/developers/applications) eine Anwendung
anlegen, unter *OAuth2* **Public Client** einschalten und die Weiterleitung `http://127.0.0.1` eintragen, dann die
*Application ID* in die Plugin-Einstellungen kopieren. Discord erlaubt diesen Sprachzugriff dem Besitzer und den
Testern einer Anwendung, deshalb nutzt jeder seine eigene.

Plugin-Updates ersetzen nie eine neuere installierte Version und löschen keine Dateien in deinen Plugin-Ordnern.

**Optionaler virtueller zweiter Monitor:** den
[Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) selbst installieren; die Spiegelung zeigt
ihn unter *Virtuell*. DeskPanel liefert ihn nicht mit. `agent\scripts\install-display.ps1 -Source <Ordner>` installiert genau
Release 25.7.23 (prüft die Datei-Hashes) als 1392×880-Monitor.

## Statusserver (optional)

URL und Token im Editor oder auf dem Handy eintragen. Format und Regeln: [docs/status-server.md](docs/status-server.md).
`https://` geht mit jeder Adresse; `http://` nur mit Adressen des privaten Netzes, und **dann geht das Token unverschlüsselt durch
das Netz**.

## Dock

[`hardware/Huawei_PSmart_Dock_komplett.stl`](hardware/Huawei_PSmart_Dock_komplett.stl) ist ein Tischdock,
**entworfen für das Huawei P Smart (FIG-LX1)**. Andere Handys brauchen andere Maße. Die Datei enthält fünf getrennte Körper,
zusammen auf etwa 201 × 154 × 78 mm angeordnet.

Ich habe es in schwarzem PLA gedruckt, das Handy gleitet hinein. Ein Testdruck bestätigte, dass der Stecker passt und das
Laden funktioniert. Das Kabel ist im fertigen Dock noch nicht verlegt, der Auswurf-Knopf ist ungetestet.

## Fehlersuche

| Problem | Prüfen |
|---|---|
| *PC offline* | Ist das Tray-Symbol da? Gleiches Netz? Windows-Netz auf *Privat*? Gast-WLAN trennt Geräte oft voneinander. PC-Adresse auf dem Handy unter *Einstellungen* eintragen |
| Kopplung abgelehnt | Im Editor muss eine PIN gesetzt und das Kopplungsfenster offen sein |
| *Neu koppeln* | Das Token hat sich geändert: neu koppeln |
| *Server offline* | Ist die URL vom Handy erreichbar? `http://` geht nur mit privaten Adressen. Richtiges Token? |
| Keine CPU-Temperatur | PawnIO installiert? Agent über seine geplante Aufgabe gestartet (braucht Administratorrechte)? |
| Ein Button tut nichts | `agent.log`; im Editor **Testen** |
| Das Update in der App hängt oder scheitert | Die App zeigt einen Link (`http://<PC>:8765/app`): im Handy-Browser öffnen, er gilt 10 Minuten nach der Update-Anfrage |
| Plugin zeigt Fehler | Status unter *Plugins verwalten*, Details in `agent.log` |
| PIN-Feld öffnet sich nicht | 5 Taps auf die Uhr oder 3 Sekunden halten |
| App startet nach Neustart nicht | Start-App, App-Start-Schalter und Akku-Optimierung |
| In-App-Update meldet kein gültiges Update | Die APK muss mit dem Zertifikat signiert sein, dem der Agent vertraut, siehe [Selbst bauen](#selbst-bauen) |
| Das Handy findet den PC nicht | Gleiches WLAN und Subnetz? „Client-Isolation“ im Router oder ein Gastnetz blockiert es. PC-Adresse unter *Einstellungen* eintragen; der PC braucht eine private IPv4-Adresse |
| Windows-Firewall-Abfrage | Nur für *Private* Netzwerke erlauben. Das Setup legt schon Regeln für TCP 8765 und UDP 8766 im lokalen Subnetz an; wurde die Abfrage abgelehnt, `DeckAgent.exe` unter *Windows-Sicherheit → Firewall → Zugelassene Apps* erlauben |
| „Der Computer wurde durch Windows geschützt“ (SmartScreen) | Die Dateien sind nicht code-signiert. **Weitere Informationen → Trotzdem ausführen** und den SHA-256-Hash mit den Release-Notizen vergleichen (siehe [Download](#download)) |
| USB oder WLAN? | Das Kabel ist optional, siehe [USB-Kabel](#usb-kabel-optional). Das Handy erreicht den PC dann über `adb reverse` und wechselt zu WLAN zurück, wenn das Kabel gezogen wird. USB-Tethering geht auch, wenn du auf dem Handy die PC-Adresse in diesem Tethering-Netz einträgst |

## So funktioniert es

- Der **PC-Agent** (`DeckAgent`) läuft im Tray. Er bedient das Handy per WebSocket auf TCP 8765, beantwortet die Suche auf
  UDP 8766 und stellt den **Editor** auf `127.0.0.1` bereit (nur dieser PC).
- Die **Handy-App** ist ein dünnes WebView, das das Panel zeigt. Sie findet den PC per Suche oder über die eingetragene
  Adresse, koppelt einmal mit einer PIN (siehe [Kopplung](#kopplung)) und sendet danach nur Tastendrücke und empfängt Zustände.
- Ein Tastendruck läuft auf dem PC: ein Hotkey, ein Programm, ein Befehl oder eine [Plugin](#plugins)-Aktion. Plugins sind
  eigene Prozesse, die mit dem Agent in JSON-Zeilen sprechen.
- Alles bleibt in deinem lokalen Netz. Kein Konto, keine Cloud. Grenzen: [Sicherheitsgrenzen](#sicherheitsgrenzen).

## Sicherheitsgrenzen

DeskPanel nur in einem Netz verwenden, dem du vertraust.

- **Die Verbindung zwischen Handy und PC ist nicht verschlüsselt.** Kopplung und Anmeldung verraten das Token nicht, aber alles
  andere ist im Netz lesbar, **auch die Panel-PIN**, Plugin-Daten und gespiegelte Bilder. Nachrichten sind nicht einzeln
  signiert: Wer deinen Netzverkehr verändern kann, kann sich nach der Anmeldung als dein Handy ausgeben.
- **Wer das Handy hat, kann die Buttons drücken.** Ohne Bildschirmsperre schützt die PIN nur Menü und Einstellungen der App,
  nicht die Buttons.
- Bei eingeschaltetem **Spiegel-Touch** kann, wer das Handy hält (oder das Kopplungs-Token hat), am PC alles tun, was du ohne
  Administratorrechte tun kannst. Passwortmanager, Banking und Chats werden nicht erkannt oder geschwärzt. Das Fenster des
  DeskPanel-Editors wird am Titel erkannt und geschwärzt; ein schnell bewegtes Fenster kann für ein Bild sichtbar sein.
- Der Agent **läuft mit Administratorrechten** (für die Sensoren). Von Buttons gestartete Programme laufen ohne sie, außer du
  wählst es anders. Das Handy sendet nur IDs von Buttons und Plugin-Aktionen; was sie tun, steht auf dem PC in einer Datei,
  die nur Administratoren schreiben dürfen.
- **Plugins sind Programme.** Sie laufen ohne Administratorrechte, können aber alles, was dein Benutzerkonto kann. Programme
  unter deinem Konto können auch die Geheimnisse eines laufenden Plugins lesen.
- **Statusserver über `http://`:** Token und Daten gehen unverschlüsselt durchs Netz. Die Netzwerkeinstellung von Android
  erlaubt unverschlüsseltes HTTP für die App; die Beschränkung auf private Adressen erzwingt die App selbst.
- Die App zielt auf Android 9 (`targetSdk 28`) und wird von Hand installiert; die Windows-Dateien sind nicht code-signiert.
- Es gab keine unabhängige Sicherheitsprüfung.

## Auf dem PC deinstallieren

In PowerShell als Administrator, im entpackten Ordner:

```powershell
.\agent\scripts\uninstall.ps1 -WhatIf       # zeigt nur, was passieren würde
.\agent\scripts\uninstall.ps1               # behält deine Konfiguration
.\agent\scripts\uninstall.ps1 -RemoveData   # entfernt alles
```

Verweigert PowerShell Skripte, hilft `powershell -ExecutionPolicy Bypass -File .\agent\scripts\uninstall.ps1`.
`-RemoveDisplay` entfernt auch den Virtual Display Driver, egal wer ihn installiert hat. Den Sensortreiber entfernst du mit
`winget uninstall namazso.PawnIO`.

## Selbst bauen

Gebraucht werden das .NET-10-SDK, JDK 17, das Android SDK (Plattform 35; `ANDROID_HOME` setzen) und für die UI-Prüfungen
Node.js. Die ausführliche Anleitung (eigener Signaturschlüssel, Build, Test, Zertifikat dem Agent mitteilen, Handy-UI,
`build-windows.ps1`, `build-linux.sh`) steht in der [englischen README](README.md#build-it-yourself); die Befehle sind dieselben.

Für jedes App-Update `versionCode` in `android/app/build.gradle.kts` erhöhen. Die Brücke zwischen App und Web-UI beschreibt
[phone/BRIDGE.md](phone/BRIDGE.md).

## Lizenz

[MIT](LICENSE). Bibliotheken, Schriften und Icons Dritter behalten ihre eigenen Lizenzen:
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Mit Hilfe von KI entstanden.
