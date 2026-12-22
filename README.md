<p align="center"><b>English</b> · <a href="README.de.md">Deutsch</a></p>

<!-- LOGO: none in the repo yet. Add e.g. <img src="docs/logo.png" width="96"> above the title. -->
<h1 align="center">DeskPanel</h1>

<p align="center"><b>Turn an old Android phone into a macro pad and status panel for your PC.</b></p>

<p align="center">
  <a href="#download">Download</a> ·
  <a href="#install-on-the-pc">Install</a> ·
  <a href="#install-on-the-phone">Android app</a> ·
  <a href="#plugins">Plugins</a> ·
  <a href="#uninstall-on-the-pc">Uninstall</a> ·
  <a href="#troubleshooting">Troubleshooting</a> ·
  <a href="#how-it-works">How it works</a>
</p>

<p align="center">
  <a href="https://github.com/teamnils/DeskPanel/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/teamnils/DeskPanel"></a>
  <a href="https://github.com/teamnils/DeskPanel/releases"><img alt="Total downloads" src="https://img.shields.io/github/downloads/teamnils/DeskPanel/total"></a>
  <a href="LICENSE"><img alt="License: MIT" src="https://img.shields.io/github/license/teamnils/DeskPanel"></a>
  <img alt="Platforms: Windows and Android" src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20Android-blue">
</p>

<!-- No CI badge: the repo has no GitHub Actions workflow. -->

Clock, load and (optionally) weather, appointments and server status on the left of the phone, a macro pad
on the right.

<p align="center"><img alt="Main screen with clock, status column and macro pad" src="phone/preview/screenshots/01-main.png"></p>

## Download

Get the Windows files and `DeskPanel.apk` from the [latest release](https://github.com/teamnils/DeskPanel/releases/latest).
The files are not code-signed (no paid certificate, this is a hobby project), so Windows SmartScreen may show
*Windows protected your PC*: choose **More info → Run anyway**. The source code is public, and you can
[build it yourself](#build-it-yourself). To check a download, compare its SHA-256 hash with the one in the
release notes:

```powershell
Get-FileHash .\DeskPanel-Setup-2.0.2.exe -Algorithm SHA256
```

| File (release v2.0.2, pre-release) | SHA-256 |
|---|---|
| `DeskPanel-Setup-2.0.2.exe` (Windows setup, install location and options, uninstaller included) | `c2498dcf7e6b7cb37e4ef0338895e3878d0a4092730a2da9b91c3e858101a3f9` |
| `DeskPanel-2.0.2-x86_64.AppImage` (Linux) | `a069e4a1483b931a322b49628e77b723643617f80245ef60fe12c49e5dea98a8` |
| `DeskPanel-2.0.2.apk` (Android app, English and German) | `9a08833ebc1363ce6f148cfb615468e1b08317f2c27b3f328f3457fa6f9af328` |

Release v2.0.2 is marked as a pre-release (its setup and uninstaller are not yet tested on a real system), so open it from the [Releases](https://github.com/teamnils/DeskPanel/releases/tag/v2.0.2) page; *latest* still points to 2.0.1.

All hashes are also in `SHA256SUMS.txt` in the release. On Linux, download it next to the AppImage and run
`sha256sum -c SHA256SUMS.txt --ignore-missing`.

### Linux

The Linux version is the same agent without a tray icon, and **less tested than the Windows one**
(see below). The SmartScreen note above is Windows only; on Linux the AppImage just needs to be executable.

```bash
chmod +x DeskPanel-2.0.2-x86_64.AppImage
./DeskPanel-2.0.2-x86_64.AppImage            # starts the agent, prints the editor link, opens your browser
./DeskPanel-2.0.2-x86_64.AppImage --autostart on     # start at login (~/.config/autostart/deskpanel.desktop)
```

Needs `xdotool` (keys, text), `wmctrl` (raise windows) and `pactl` (volume, microphone) for the matching buttons;
keyboard buttons work on X11 only. The configuration lives in `~/.config/deskpanel`. Windows-only for now: virtual
display, screen mirroring with touch, icons taken from programs and custom icon images, CPU temperature, GPU values.
If AppImages do not start (no FUSE), use `--appimage-extract-and-run`.

**Uninstall on Linux:** the AppImage needs no installation, so delete the file. To also remove the configuration
and the autostart entry first, run `./DeskPanel-2.0.2-x86_64.AppImage --uninstall` (add `--yes` to skip the
question), which deletes `~/.config/deskpanel` and `~/.config/autostart/deskpanel.desktop`.

| PC values and muted microphone | Plugin widget | Settings |
|---|---|---|
| ![PC load values](phone/preview/screenshots/05-pc-values-mic-muted.png) | ![Widget](phone/preview/screenshots/17-widget.png) | ![Settings](phone/preview/screenshots/10-settings.png) |

*The screenshots come from the browser preview with invented data.*

**The app and the PC editor speak English and German.** They follow the system language (German for German
systems, English for everything else). To switch: *Language* in the editor settings (PC) and in the phone
settings (tap the clock 5 times → PIN → *Settings*). The PC changes at once; the phone reloads its page. This README quotes the
German labels with the English ones in brackets or in this table:

| German | English |
|---|---|
| Editor öffnen | Open editor |
| Speichern / Verwerfen | Save / Discard |
| Kopplung starten | Start pairing |
| Token neu erzeugen | Regenerate token |
| Plugins verwalten / Plugins neu laden | Manage plugins / Reload plugins |
| Aktiv | Active |
| Einstellungen | Settings |
| Koppeln | Pair |
| App aktualisieren | Update app |
| Neu koppeln | Pair again |
| Testen | Test |

Plugins can translate their own names and labels, see [PLUGINS.md](PLUGINS.md).

- Macro pad with pages and folders: hotkeys, media keys, volume, microphone mute with live state, start or
  toggle programs, open URLs, type text, run commands, multi-step actions
- Pages that follow the program in front
- PC load (CPU, GPU, RAM, VRAM, disks)
- Plugins in any language, with their own pages and widgets: [PLUGINS.md](PLUGINS.md). Included: example,
  OBS, Discord, Spotify, screen mirroring with touch
- Local network only, no account, no cloud
- Optional [status server](docs/status-server.md) for weather, calendar and server load

## What has been tested

This is a hobby project made for one PC and one phone. Please read this before you rely on it.

| What | State |
|---|---|
| Phone: Huawei P Smart (FIG-LX1), Android 9, EMUI 9, System WebView 79 | app 1.1 (hidden exit after a reboot, server disk rows) and 1.2 (plugin pages) confirmed on the device |
| Features added in app 1.3 – 1.7 (in-app update, automatic display on/off, mirroring touch, pages following programs, widgets, plugin commands) | automated tests only, not confirmed on the device |
| Setup and uninstaller 1.9.1 | upgraded over an existing install on Windows 11 and started; the per-user mode (no administrator) is untested |
| PC agent | automated tests on Windows 11; earlier versions installed and used on one PC |
| OBS plugin | tested against a stand-in, not confirmed with the real program |
| Discord plugin 2.0.0 | only its behaviour without an application ID and its webhook message are covered by tests |
| Spotify plugin | data flow covered by tests with the Windows media controls; the widget not yet confirmed on the phone |
| Phone UI layout | browser checks at 640×320 up to 823×411 CSS pixels |
| `uninstall-deskpanel.ps1` and the setup's uninstaller | up to 2.0.1 run for real on Windows 11 (custom folder, upgrade, uninstall). Since 2.0.2 they remove only the files DeskPanel installed (checked in scratch folders with foreign files, not on a real system) |
| Autostart and CPU temperature after a PC reboot | not verified |
| English and German texts | all PC and phone texts come from translation tables checked by unit tests; the PC app was run in both languages and switched at run time. Phone layout in English: string lengths compared only, not looked at on a screen or on the phone |
| Linux AppImage | built and started under WSL (Ubuntu 24.04): editor answers, plugins copied, autostart entry and `--uninstall` work; platform helpers covered by unit tests. Not tested on a real desktop, Wayland, audio, or window actions |
| Other phones, other Android versions, Windows 10 | not tested |

## Requirements

**PC:** Windows 11, 64 bit (Windows 10 may work but is untested), an administrator account you are logged in with, a network marked as
*Private* in Windows, and a private IPv4 address (`10.x`, `172.16–31.x` or `192.168.x`). Optional: the
[PawnIO](https://pawnio.eu) driver for CPU temperature and clock (`winget install namazso.PawnIO`).

**Phone:** Android 8.0 or newer with Android System WebView 79 or newer, in the same local network as
the PC. A charger: the panel is meant to stay plugged in.

## Install on the PC

1. From [Releases](../../releases), download `DeskPanel-Setup-2.0.2.exe` and run it (for the SmartScreen warning see
   [Download](#download)).
2. Choose the install folder and the options: desktop shortcut, Start menu entry, start with Windows, start DeskPanel
   after the install. Without administrator rights the setup installs into your user folder.
3. The agent now starts at every logon and shows a tray icon (from 2.0.0 it is the icon of the desktop app).
4. Tray icon → **Open** (up to 1.11: **Editor öffnen**, open editor). Enter a **PIN** (4–8 digits, required for pairing) and
   **Speichern** (save).

To update later, run the newer setup. It stops the running agent; your configuration and your own plugins stay.

**Uninstalling:** if *Apps → Installed apps → DeskPanel → Uninstall* does not work, run the fallback
script from the repository (or from the install folder). It asks for administrator rights, stops the
agent and its helpers, removes the scheduled task, autostart entries, firewall rules, shortcuts and the
*Apps & features* entry, and deletes the program folder. Locked files are removed on the next reboot.
Your data (`config.json`, plugins, logs) is kept unless you answer yes or pass `-RemoveData`.

```powershell
powershell -ExecutionPolicy Bypass -File .\uninstall-deskpanel.ps1            # asks about your data
powershell -ExecutionPolicy Bypass -File .\uninstall-deskpanel.ps1 -WhatIf    # only list what would be removed
```

Only files that DeskPanel installed are removed; other files in the install folder stay, and the folder is removed only if it is empty afterwards.

The log is written to `%TEMP%\DeskPanel-uninstall.log`.

| Location | Content |
|---|---|
| `C:\Program Files\DeskPanel` | agent and `DeskPanel.apk` |
| `C:\ProgramData\DeskPanel\config.json` | pages, buttons, PIN, tokens, plugin settings (administrators only) |
| `C:\ProgramData\DeskPanel\backups` | the last 10 versions of the configuration |
| `C:\ProgramData\DeskPanel\plugins` | plugins (only administrators can write) |
| `C:\ProgramData\DeskPanel\logs\agent.log` | log |
| `C:\ProgramData\DeskPanel\logs\phone.log` | what the phone app reports about itself: crash stack traces, why it restarted, a dying WebView (sent when the phone connects) |
| `C:\ProgramData\DeskPanel\logs\crash.log` | an error that stopped or nearly stopped the agent; after a crash the agent starts itself again at once |

| Port | Purpose | Reachable from |
|---|---|---|
| TCP 8765 | phone connection, pairing, app download | local subnet, private addresses only |
| UDP 8766 | the phone searches for the PC | local subnet |
| random TCP port | editor (Linux: 8767) | this PC only (`127.0.0.1`) |

## Install on the phone

1. PC editor → **Kopplung starten** (start pairing). It shows a 6-digit code and a download address, open
   for 10 minutes.
2. On the phone, open `http://<PC address>:8765/app` in the browser, download and install the APK. Android
   asks to allow installing from the browser: allow it for this once.
3. Open DeskPanel. Tap the **clock 5 times** → **Einstellungen** (settings) → enter the code →
   **Koppeln** (pair). Leave *PC-Adresse* empty to search automatically.
4. When the app asks for **device administrator**, allow it if you want the display to switch off when the
   PC is off. The app only uses "lock screen".

You can also download `DeskPanel-2.0.2.apk` from the release page.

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

## Desktop app and setup assistant

*The desktop app comes with version 2.0.0.* `DeskPanel.exe` is one window with the editor, settings, plugin
pages, diagnostics and the setup assistant, plus a tray icon (open, status, restart agent, quit). It needs no
browser. The agent keeps serving the phone without it; **Quit** closes the app only. Closing the window hides
it (can be switched off under **App** in the editor). The app never runs with administrator rights.

After a first installation the setup assistant opens (language, PIN, phone pairing by QR code, USB, plugins with
their own guided pages, sensor check). Later: the editor's **Setup** link. If Microsoft WebView2 is missing,
DeskPanel says so and opens in the default browser; `DeckAgent.exe --setup-browser` forces the browser.

Once a day the editor asks GitHub whether a newer version exists and shows a link; nothing is downloaded. This
can be switched off under **App**.

### USB cable (optional)

Wi-Fi is the normal way. To use a cable as well, tick **USB cable support** in the setup (it downloads
Google's `adb` from dl.google.com) and switch on **USB debugging** on the phone once: Settings → About phone →
tap *Build number* seven times → Developer options → USB debugging, then allow this PC when the phone asks.
USB has been tested against a simulated adb server only, **not yet with a real phone**.

## Pairing

Pairing uses SRP-6a: the code is never sent over the network and cannot be guessed offline. Afterwards
phone and PC authenticate each other with a challenge-response; the long-term token is not sent. To pair
again (new phone, or the phone says *Neu koppeln*): editor → **Token neu erzeugen** (new token, which
disconnects the old phone) → **Kopplung starten**.

## PC hotspot (Windows, optional)

New in 1.10.0, off until you switch it on, and not yet confirmed on real hardware.

The PC can open its own Wi-Fi for the phone. The phone then talks to the PC directly and gets internet
through it. Without it everything works over the home network as before.

**On the PC, once:** open the editor, section **Hotspot**: enter a network name and a password (8–63
characters), tick *Start hotspot automatically*, save. The agent starts the hotspot with itself, checks it
every 30 seconds and switches it off again when it ends, but only if it had started it. A hotspot that is
already on is left as it is.

**On the phone, once:** join that network in the Wi-Fi settings and leave *connect automatically* on. Which
saved network Android joins is Android's decision; DeskPanel does not force it. If the phone ends up on the
home Wi-Fi while the hotspot is on, the app says so; "forget" the home network on the panel phone if it keeps
winning. The pairing stays valid on every network.

Things to know:

- It needs a Wi-Fi adapter whose driver can do Mobile Hotspot (many USB adapters cannot). Windows chooses
  the adapter; if there are two, disable the one you do not want in the network settings.
- The band is fixed to 2.4 GHz, so that single-band phones can join.
- The name and password **replace** the ones set under Windows *Settings → Network → Mobile hotspot*.
- While DeskPanel runs the hotspot, Windows' *turn off when no device is connected* is switched off.
- Windows puts the hotspot in the *public* network profile. The setup adds firewall rules for ports 8765 and
  8766 that apply only to the hotspot's addresses (192.168.137.x). A per-user installation cannot add them.

The app menu shows how the phone is connected (*Hotspot* or *WLAN*), the editor and the tray icon do too.

## Buttons

If a PC value shows a dash, tap its row for the reason. The editor has **Diagnostics → Copy diagnostics** (versions, sensor states, no personal data) for a bug report.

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
| Discord | Enter your own Discord application ID once (see below), then click *Authorize* in Discord. For messages, enter a channel webhook URL |
| Spotify | enable; add the player page or the widget. It reads and controls Spotify through the Windows media controls: no account, no key |
| Bildschirm spiegeln (screen mirroring) | enable, add a button *Seite / Ordner öffnen → Plugin-Seite: Bildschirm …*. Touch is off until you switch it on on the page |
| Beispiel (example) | starting point for your own |

**Discord application ID:** in the [Discord developer portal](https://discord.com/developers/applications) create
an application, under *OAuth2* switch on **Public Client** and add the redirect `http://127.0.0.1`, then copy the
*Application ID* into the plugin settings. Discord allows this voice access to the owner and testers of an
application, so everybody uses their own.

Plugin updates never replace a newer installed version and never delete files in your plugin folders.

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
| The in-app update hangs or fails | The phone shows a link (`http://<PC>:8765/app`): open it in the phone browser, it works for 10 minutes after the update was requested |
| In-app update says there is no valid update | the APK must be signed with the certificate the agent trusts, see [Build it yourself](#build-it-yourself) |
| The phone cannot find the PC | Same Wi-Fi and same subnet? Router "client isolation" or a guest network blocks it. Enter the PC address under *Einstellungen*; the PC needs a private IPv4 address |
| Windows Firewall prompt | Allow it for *Private* networks only. The installer already adds rules for TCP 8765 and UDP 8766 on the local subnet; if you denied the prompt, allow `DeckAgent.exe` under *Windows Security → Firewall → Allowed apps* |
| "Windows protected your PC" (SmartScreen) | The files are not code-signed. **More info → Run anyway**, and compare the SHA-256 hash with the release notes (see [Download](#download)) |
| USB or Wi-Fi? | The cable is optional, see [USB cable](#usb-cable-optional). The phone then reaches the PC through `adb reverse` and falls back to Wi-Fi when the cable is pulled. USB tethering also works if you enter the PC's address on that tethering network |

## How it works

- The **PC agent** (`DeckAgent`) runs in the tray. It serves the phone over WebSocket on TCP 8765, answers
  discovery on UDP 8766, and serves the **editor** on `127.0.0.1` (this PC only).
- The **phone app** is a thin WebView that shows the panel. It finds the PC by discovery or by the address you
  enter, pairs once with a PIN (see [Pairing](#pairing)), and then only sends button presses and receives state.
- A button press runs on the PC: a hotkey, a program, a command, or a [plugin](#plugins) action. Plugins are
  separate processes that talk to the agent in JSON lines.
- Everything stays in your local network. There is no account and no cloud. Limits: [Security limits](#security-limits).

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

Made with the help of AI and Smaragdstern.
