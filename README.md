# DeskPanel

Turn an old Android phone into a desk panel for your Windows PC: clock, load and (optionally) weather,
appointments and server status on the left, a macro pad on the right.

![Main screen with clock, status column and macro pad](phone/preview/screenshots/01-main.png)

| PC values and muted microphone | Plugin widget | Settings |
|---|---|---|
| ![PC load values](phone/preview/screenshots/05-pc-values-mic-muted.png) | ![Widget](phone/preview/screenshots/17-widget.png) | ![Settings](phone/preview/screenshots/10-settings.png) |

*The screenshots come from the browser preview with invented data.*

**The user interface of the app and the PC editor is German.** This README names the German labels so
you can find them.

- Macro pad with pages and folders: hotkeys, media keys, volume, microphone mute with live state, start or
  toggle programs, open URLs, type text, run commands, multi-step actions
- Pages that follow the program in front
- PC load (CPU, GPU, RAM, VRAM, disks)
- Plugins in any language, with their own pages and widgets: [PLUGINS.md](PLUGINS.md). Included: example,
  OBS, Discord, screen mirroring with touch
- Local network only, no account, no cloud
- Optional [status server](docs/status-server.md) for weather, calendar and server load

## What has been tested

This is a hobby project made for one PC and one phone. Please read this before you rely on it.

| What | State |
|---|---|
| Phone: Huawei P Smart (FIG-LX1), Android 9, EMUI 9, System WebView 79 | app 1.1 (hidden exit after a reboot, server disk rows) and 1.2 (plugin pages) confirmed on the device |
| Features added in app 1.3 – 1.7 (in-app update, automatic display on/off, mirroring touch, pages following programs, widgets, plugin commands) | automated tests only, not confirmed on the device |
| The published build, 1.8 | automated tests only; not yet installed on a phone or PC |
| PC agent | automated tests on Windows 11; earlier versions installed and used on one PC |
| OBS and Discord plugins | tested against stand-ins, not confirmed with the real programs |
| Phone UI layout | browser checks at 640×320 up to 823×411 CSS pixels |
| `uninstall-deskpanel.ps1` and the setup's uninstaller | run for real on Windows 11 (custom folder, upgrade, uninstall) |
| Autostart and CPU temperature after a PC reboot | not verified |
| Other phones, other Android versions, Windows 10 | not tested |

## Requirements

**PC:** Windows 11, 64 bit (Windows 10 may work but is untested), an administrator account you are logged in with, a network marked as
*Private* in Windows, and a private IPv4 address (`10.x`, `172.16–31.x` or `192.168.x`). Optional: the
[PawnIO](https://pawnio.eu) driver for CPU temperature and clock (`winget install namazso.PawnIO`).

**Phone:** Android 8.0 or newer with Android System WebView 79 or newer, in the same local network as
the PC. A charger: the panel is meant to stay plugged in.

## Install on the PC

1. From [Releases](../../releases), download `DeskPanel-1.8-windows.zip` and unpack it to a folder you keep.
2. Double-click `install.cmd` and confirm the administrator prompt. The files are not code-signed, so
   Windows SmartScreen may warn you; you can [build them yourself](#build-it-yourself) instead.
3. The agent now starts at every logon and shows a tray icon.
4. Tray icon → **Editor öffnen** (open editor). Enter a **PIN** (4–8 digits, required for pairing) and
   **Speichern** (save).

To update later, unpack the new release and run `install.cmd` again. Your configuration and your own
plugins stay.

**Uninstalling:** if *Apps → Installed apps → DeskPanel → Uninstall* does not work, run the fallback
script from the repository (or from the install folder). It asks for administrator rights, stops the
agent and its helpers, removes the scheduled task, autostart entries, firewall rules, shortcuts and the
*Apps & features* entry, and deletes the program folder. Locked files are removed on the next reboot.
Your data (`config.json`, plugins, logs) is kept unless you answer yes or pass `-RemoveData`.

```powershell
powershell -ExecutionPolicy Bypass -File .\uninstall-deskpanel.ps1            # asks about your data
powershell -ExecutionPolicy Bypass -File .\uninstall-deskpanel.ps1 -WhatIf    # only list what would be removed
```

The log is written to `%TEMP%\DeskPanel-uninstall.log`.

| Location | Content |
|---|---|
| `C:\Program Files\DeskPanel` | agent and `DeskPanel.apk` |
| `C:\ProgramData\DeskPanel\config.json` | pages, buttons, PIN, tokens, plugin settings (administrators only) |
| `C:\ProgramData\DeskPanel\backups` | the last 10 versions of the configuration |
| `C:\ProgramData\DeskPanel\plugins` | plugins (only administrators can write) |
| `C:\ProgramData\DeskPanel\logs\agent.log` | log |

| Port | Purpose | Reachable from |
|---|---|---|
| TCP 8765 | phone connection, pairing, app download | local subnet, private addresses only |
| UDP 8766 | the phone searches for the PC | local subnet |
| TCP 8767 | editor | this PC only (`127.0.0.1`) |

## Install on the phone

1. PC editor → **Kopplung starten** (start pairing). It shows a 6-digit code and a download address, open
   for 10 minutes.
2. On the phone, open `http://<PC address>:8765/app` in the browser, download and install the APK. Android
   asks to allow installing from the browser: allow it for this once.
3. Open DeskPanel. Tap the **clock 5 times** → **Einstellungen** (settings) → enter the code →
   **Koppeln** (pair). Leave *PC-Adresse* empty to search automatically.
4. When the app asks for **device administrator**, allow it if you want the display to switch off when the
   PC is off. The app only uses "lock screen".

You can also download `DeskPanel-1.8.apk` from the release page.

### Phone settings

Names are from EMUI 9 (Huawei); other phones have equivalents.

| Setting | Value | Why |
|---|---|---|
| Apps → Default apps → Home app | DeskPanel | the panel is the home screen and starts after a reboot |
| Battery → App launch → DeskPanel | manage manually, all three switches on | EMUI otherwise kills the app |
| Battery optimisation → DeskPanel | don't optimise | keeps the connection |
| Security → Screen lock | none | the panel should show at once. **Read the security limits below** |
| Permission to install apps → DeskPanel | allow, when asked at the first update | in-app update |

**Leaving the panel:** tap the clock 5 times (or hold it for 3 seconds) → PIN → menu with the other
launcher, settings and close.

**App updates:** after updating the PC, on the phone: 5 taps → PIN → *Einstellungen* → **App
aktualisieren** → confirm Android's dialog. Pairing and settings stay. Don't uninstall first.

**Uninstalling:** switch DeskPanel off under *Device administrators* first, choose your old launcher as home
app, then uninstall.

## Pairing

Pairing uses SRP-6a: the code is never sent over the network and cannot be guessed offline. Afterwards
phone and PC authenticate each other with a challenge-response; the long-term token is not sent. To pair
again (new phone, or the phone says *Neu koppeln*): editor → **Token neu erzeugen** (new token, which
disconnects the old phone) → **Kopplung starten**.

## Buttons

Editor → click an empty cell → label, icon, action → **Speichern**. The phone updates at once.

- **Mikrofon stumm** (mute microphone): choose the device. Chat programs often use the Windows default
  *communications* device.
- **Programm / Datei starten** (start program or file) toggles: start, bring to front, or minimise. This is imperfect for
  programs with several windows, Store apps, launchers that start another program, and tray-only programs.
- **Apps** on a page: while that `.exe` is in front, the panel shows the page.
- See [`examples/config.example.json`](examples/config.example.json) for the file format. You normally never
  edit it; the agent creates the real file with a random token.

## Plugins

Editor → **Plugins verwalten** → tick **Aktiv**, fill in the settings, tick permissions → **Speichern**.
Your own plugins: copy the folder to `C:\ProgramData\DeskPanel\plugins` → **Plugins neu laden**. Writing
them is described in [PLUGINS.md](PLUGINS.md).

| Plugin | Setup |
|---|---|
| OBS | OBS: *Tools → WebSocket Server Settings* → enable, copy the password into the plugin (port 4455) |
| Discord | In Discord, add key bindings for *toggle mute* (`Ctrl+Shift+F9`) and *toggle deafen* (`Ctrl+Shift+F10`); the plugin settings must match. For messages, enter a channel webhook URL. Discord reports no state back |
| Bildschirm spiegeln (screen mirroring) | enable, add a button *Seite / Ordner öffnen → Plugin-Seite: Bildschirm …*. Touch is off until you switch it on on the page |
| Beispiel (example) | starting point for your own |

**Optional virtual second monitor:** install the
[Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) yourself; mirroring shows it
under *Virtuell*. DeskPanel does not ship it. `agent\scripts\install-display.ps1 -Source <folder>` installs
exactly release 25.7.23 (it checks the file hashes) as a 1392×880 monitor.

## Status server (optional)

Enter URL and token in the editor or on the phone. Format and rules: [docs/status-server.md](docs/status-server.md).
`https://` works with any address; `http://` only with private network addresses, and **then the token is
sent unencrypted**.

## Dock

[`hardware/Huawei_PSmart_Dock_komplett.stl`](hardware/Huawei_PSmart_Dock_komplett.stl) is a desk dock
**designed for the Huawei P Smart (FIG-LX1)**. Other phones need other dimensions. The file contains five
separate bodies, laid out together on about 201 × 154 × 78 mm.

I printed it in black PLA and the phone slides in. A test print confirmed that the plug fits and charging
works. The cable is not yet mounted in the final dock, and the push-out button is untested.

## Troubleshooting

| Problem | Check |
|---|---|
| *PC offline* | Is the tray icon there? Same network? Windows network set to *Private*? Guest Wi-Fi often blocks devices from each other. Enter the PC address on the phone under *Einstellungen* |
| Pairing refused | A PIN must be set in the editor, and the pairing window must be open |
| *Neu koppeln* | The token changed: pair again |
| *Server offline* | Is the URL reachable from the phone? `http://` only works for private addresses. Right token? |
| No CPU temperature | PawnIO installed? Agent started by its scheduled task (it needs administrator rights)? |
| A button does nothing | `agent.log`; **Testen** in the editor |
| Plugin shows an error | status under *Plugins verwalten*, details in `agent.log` |
| PIN pad does not open | 5 taps on the clock, or hold it for 3 seconds |
| App does not start after reboot | home app, app launch switches and battery optimisation |
| In-app update says there is no valid update | the APK must be signed with the certificate the agent trusts, see [Build it yourself](#build-it-yourself) |

## Security limits

Use DeskPanel only in a network you trust.

- **The connection between phone and PC is not encrypted.** Pairing and login do not reveal the token, but
  everything else can be read in your network, **including the panel PIN**, plugin data and mirrored screen
  images. Messages are not individually signed: someone who can modify your network traffic can act as your
  phone after it has logged in.
- **Whoever holds the phone can press the buttons.** Without a screen lock, the PIN only protects the app's
  menu and settings, not the buttons.
- With **mirroring touch** switched on, the person holding the phone (or having the pairing token) can do
  anything on the PC that you can do without administrator rights. Password managers, banking and chats are
  not detected or blanked. The DeskPanel editor window is recognised by its title and blanked; a fast-moving
  window may be visible for a single frame.
- The agent **runs with administrator rights** (for the sensors). Programs started by buttons run without
  them unless you choose otherwise. The phone only sends button and plugin action ids; what they do is
  stored on the PC in a file only administrators can write.
- **Plugins are programs.** They run without administrator rights but can do whatever your user account can.
  Programs running under your account can also read a running plugin's secrets.
- **Status server over `http://`:** token and data travel unencrypted. Android's network setting allows
  cleartext HTTP for the app; the restriction to private addresses is enforced by the app itself.
- The app targets Android 9 (`targetSdk 28`) and is sideloaded; the Windows files are not code-signed.
- There has been no independent security review.

## Uninstall on the PC

In PowerShell as administrator, in the unpacked folder:

```powershell
.\agent\scripts\uninstall.ps1 -WhatIf       # only shows what would happen
.\agent\scripts\uninstall.ps1               # keeps your configuration
.\agent\scripts\uninstall.ps1 -RemoveData   # removes everything
```

If PowerShell refuses to run scripts, use
`powershell -ExecutionPolicy Bypass -File .\agent\scripts\uninstall.ps1`. `-RemoveDisplay` also removes the
Virtual Display Driver, whoever installed it. Remove the sensor driver with `winget uninstall namazso.PawnIO`.

## Build it yourself

You need the .NET 10 SDK, JDK 17, the Android SDK (platform 35; set `ANDROID_HOME`) and, for the UI checks,
Node.js.

**1. Create your own signing key** (once). Keep it and its passwords outside the repository and back them up:
without them you cannot update the installed app.

```powershell
keytool -genkeypair -keystore $HOME\deskpanel.jks -alias deskpanel -keyalg RSA -keysize 4096 -validity 10000
```

Create `$HOME\deskpanel-signing.properties` (forward slashes):

```properties
storeFile=C:/Users/YOU/deskpanel.jks
storePassword=...
keyAlias=deskpanel
keyPassword=...
```

**2. Build and test**

```powershell
cd android
.\gradlew.bat :core:test :app:assembleRelease "-Pdeskpanel.signing=$HOME\deskpanel-signing.properties"
cd ..
dotnet test agent/DeckAgent.Tests
dotnet publish agent/DeckAgent -c Release -r win-x64 --self-contained -p:DebugType=none -p:DebugSymbols=false -o dist/agent
copy android\app\build\outputs\apk\release\app-release.apk dist\agent\DeskPanel.apk
```

Two tests of the in-app update are skipped unless the APK is signed with the published certificate.

**3. Tell the agent about your certificate**, otherwise it refuses to offer your APK as an update. Take the
value of the `SHA256:` line:

```powershell
keytool -list -v -keystore $HOME\deskpanel.jks -alias deskpanel
Set-Content dist\agent\apk-cert.sha256 "<SHA256 value>"
.\install.cmd
```

A phone with the published app cannot be updated with your build: uninstall it there and pair again.

**Phone UI** (runs in a desktop browser with invented data; must stay compatible with Chrome 79):

```powershell
cd phone; npm ci; npm run check; npm run preview                  # http://127.0.0.1:8790
node tools/run-browser.js "C:\Program Files\Google\Chrome\Application\chrome.exe"   # in a second window
```

Raise `versionCode` in `android/app/build.gradle.kts` for every app update. The bridge between the app and
its web UI is described in [phone/BRIDGE.md](phone/BRIDGE.md).

## License

[MIT](LICENSE). Third-party libraries, fonts and icons keep their own licenses:
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Made with the help of AI.
