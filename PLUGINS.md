# Writing DeskPanel plugins

A plugin is a folder with `plugin.json` and a program. It needs no rebuild of DeskPanel. New features
should need **only a plugin**, never a change of the app or the agent. What the protocol cannot do is
listed under *Only in the app*. The app speaks German and English, so give labels and messages in both
(see the manifest section).

```
C:\ProgramData\DeskPanel\plugins\<id>\
    plugin.json     manifest (required)
    plugin.ps1      program (default: Windows PowerShell 5.1)
    page.html       optional: own page on the phone
```

**Install:** copy the folder there (Windows asks for administrator rights) → editor → *Plugins verwalten*
(manage plugins) → *Plugins neu laden* (reload) → tick *Aktiv* (active), fill in the settings, tick
*Berechtigungen* (permissions) → **Speichern** (save). New plugins are always disabled and have no
permissions, so tell your users which ones to tick.

**Change:** replace the files, then *Plugins neu laden* (restarts all plugins).

## Manifest (`schema` 1)

Unknown or misspelled fields are an error. Comments and trailing commas are allowed. Save as UTF-8.

| Field | Required | Content |
|---|---|---|
| `schema` | yes | `1` |
| `id` | yes | 1–32 characters `a-z 0-9 -`, **equal to the folder name** |
| `name` | yes | display name, at most 40 characters (text, or one text per language, see below) |
| `version` | yes | text, at most 20 characters |
| `icon` | yes | name from [Lucide](https://lucide.dev/icons), e.g. `puzzle`, `video` |
| `run` | yes | exactly one of `{"file":"plugin.ps1"}` (file in the folder) or `{"command":"node","args":["main.js"]}` (program from PATH) |
| `settings` | no | list of fields, at most 20 |
| `actions` | no | list of actions, at most 50 |
| `pages` | no | list of pages, at most 8 |
| `widgets` | no | list of widgets, at most 8 |

**Languages.** Every `name` and `label` (plugin, action, field, option, page, widget) is either a plain
string or an object with one text per language: `"name": {"de": "Szene wechseln", "en": "Switch scene"}`.
The agent picks the language of the PC app (settings in the editor); if it is missing it uses `en`, then any
text. Plain strings keep working unchanged. Changing the language reloads the plugins. The language
is also passed to the plugin process as the environment variable `DESKPANEL_LANG` (`de` or `en`), so a plugin
can answer in it (status text, errors, `text` of a state). `plugins/beispiel` shows all of this, including
pages that read `d.lang` from the data the plugin sends. Texts that a plugin sends at run time are not
translated by the agent.

**Field** (in `settings` and in `actions[].fields`):

| Field | Content |
|---|---|
| `key` | `A-Z a-z 0-9 _ -`, at most 40 |
| `type` | `text`, `number`, `bool`, `select`; only in `settings` also `secret` |
| `label` | label in the editor (text, or one text per language, see below) |
| `default` | optional |
| `options` | for `select`: `[{"value":"a","label":"A"}]` |
| `dynamic` | `true`: the running plugin supplies the choices (message `options`) |

**Action:** `id`, `name`, optional `icon`, optional `fields`, optional `state` (`true` = the button shows
a live state).

**Page:** `id`, `name`, `file` (one HTML file, at most 256 KB), `actions` (list of action ids this page may
trigger, otherwise none), optional `input: true` (the page may report touch positions).

**Widget:** `id` (unique together with the page ids), `name`, `file` (one HTML file, same rules as pages),
`w` and `h` (default size in grid cells, 1–8 and 1–6), `actions` (the actions it may trigger). In the
editor it is placed on a cell like a button (*Art: Widget*); width and height can be changed there. At
most 4 widgets per page.

A page is reached with a button using the action *Seite / Ordner öffnen* (open page or folder) → *Plugin-Seite: …*.

**As a page of its own:** under *Plugins verwalten* every page of an active plugin has the choice
*Anzeige*: *Nur über Button* (only by button, default) or *Als eigene Seite (wischen)* (own page, swipe),
optionally with *Position* (1 = first page, empty = at the end) and apps for which it appears
automatically. Stored in `config.json` (`swipePages`), not in the plugin folder. The plugin receives
`page … open: true|false` just as when opened by button. A disabled or missing plugin's page is skipped.
A horizontal swipe of 18 % of the width or more turns the page, so the page must not use that gesture
itself; on pages with `input: true` only swipes starting at the edge (outer 8 %) turn it.

## Protocol

One **JSON message per line**, UTF-8, over stdin (agent → plugin) and stdout (plugin → agent). Lines that
are not JSON are ignored. At most 256 KB per line. The working directory is the plugin folder. stderr is
not read.

### Agent → plugin

```jsonc
{"type":"init","protocol":1,"settings":{"host":"localhost","port":4455,"password":"…","loud":true}}
{"type":"buttons","buttons":[{"button":"b1a2","action":"record","params":{"scene":"Game"}}]}
{"type":"action","id":7,"action":"record","params":{"scene":"Game"}}
{"type":"options","id":8,"action":"switch","field":"scene"}
{"type":"page","page":"main","open":true}
{"type":"input","page":"main","kind":"tap","x":0.25,"y":0.5,"dy":0}  // only pages with input: true
```

`kind` is `tap`, `right`, `down`, `move`, `up` or `scroll`; `x`/`y` are between 0 and 1, `dy` (scroll
steps) between -10 and 10. The page sends this with `DeskPlugin.input({kind, x, y, dy})`. A plugin that
creates input on the PC from it needs its own visible on/off switch, off by default.

- `init` comes first. `number` is a number (or `null`), `bool` a boolean, everything else text. `params`
  are always text.
- `buttons` names all buttons that use an action of this plugin; it follows `ready` and every change in
  the editor.
- Actions triggered by a **page** have no `params`: always provide defaults.
- When settings change, the agent restarts the plugin.
- When the agent closes stdin, **the plugin must exit**.

### Plugin → agent

```jsonc
{"type":"ready"}                                            // within 20 s after init
{"type":"result","id":7,"ok":true}                          // within 10 s
{"type":"result","id":7,"ok":false,"error":"OBS läuft nicht"}
{"type":"options","id":8,"options":[{"value":"Game","label":"Game"}]}
{"type":"state","button":"b1a2","active":true,"text":"REC"} // active: true colours it red; text at most 12 characters
{"type":"data","page":"main","data":{"rpm":1800}}           // at most 64 KB, at most 20 per second
{"type":"status","ok":false,"message":"Passwort falsch"}    // visible in the editor
{"type":"log","message":"connected"}                        // goes to the agent log
```

Send `ready` even if the service is not (yet) reachable: then send `status` with `ok:false` and keep
trying in the background. A plugin that exits counts as failed and is restarted with growing pauses
(1 s to 60 s).

## Permissions, commands, events

Own buttons (`state`), pages, widgets and their data need no permission. Everything else the user ticks in
the editor per plugin (stored in `config.json`, `plugins.<id>.allow`).

After `ready` and after every change comes:

```json
{"type":"permissions","allow":["toast","events"]}
```

### Commands (plugin → agent)

| Permission | Message | Effect | Limit |
|---|---|---|---|
| `pages` | `{"type":"show","page":"main"}` | show a macro pad page (id or name), folder or **own** plugin page (`id` or `plugin:<plugin>:<id>`) | 2 per 2 s (shared with `back`) |
| `pages` | `{"type":"back"}` | close a folder or a page opened by button | |
| `toast` | `{"type":"toast","text":"Fertig"}` | message on top of everything for 3 s, at most 120 characters | 1 per 3 s |
| `vibrate` | `{"type":"vibrate","ms":40}` | 10 to 500 ms | 1 per 2 s |
| `screen` | `{"type":"screen","on":false}` | wake or switch off the display (switching off needs *Display-Automatik* on the phone) | 1 per 10 s |
| `screen` | `{"type":"keepScreenOn","on":true}` | the switch *Bildschirm anlassen* (keep screen on; stays saved) | 1 per 5 s |
| `brightness` | `{"type":"brightness","level":30}` | 1 to 100, only in the panel; without `level`: the phone's setting | 2 per s |
| `statusbar` | `{"type":"slot","icon":"bell","text":"3 neu"}` | entry in the bar above the macro pad, 24 characters; without both: removed | 2 per s |
| `buttons` | `{"type":"look","button":"b1a2","label":"Live","icon":"video","color":"#ff0000"}` | appearance of an **own** button; only the named fields change, without fields: reset | 20 per s |

- `icon` is always a Lucide name, `color` always `#rrggbb`. `label` at most 24 characters.
- `brightness`, `slot` and `look` are **states**: the agent remembers them and also sends them to phones
  that connect later. They disappear when the plugin ends or the permission is withdrawn. If several
  plugins set `slot` or `brightness`, the last one wins.
- The other commands are **one-off**: they go to the phones connected right now, otherwise they are lost.
- `show` and `back` change nothing while the PIN pad or menu is open or a finger is on the pad.
- Rejected commands are dropped (not retried) and answered:
  `{"type":"denied","command":"toast","reason":"permission"}`, reasons `permission`, `rate`, `invalid`.

### Events (agent → plugin)

| Permission | Message |
|---|---|
| `events` | `{"type":"event","event":"phone","connected":true,"count":1}` |
| `events` | `{"type":"event","event":"page","page":"main","name":"Start"}` (page changed on the phone) |
| `events` | `{"type":"event","event":"screen","on":true}` |
| `events` | `{"type":"event","event":"battery","level":80,"charging":true}` |
| `apps` | `{"type":"event","event":"app","exe":"obs64.exe"}` (program in front on the PC) |

After the start (and after ticking the permission) the last known value of each event arrives. Without a
connected phone there are no `page`, `screen` and `battery` values.

Example *profile per program*: on `app` with `exe` = `obs64.exe` send a `show`. For fixed assignments the
*Apps* setting of a page in the editor is enough, without a plugin.

### Only in the app

No plugin can: handle the PIN, hidden exit, settings, pairing, app update, opening the launcher, closing
the app or granting device administrator; change the left column (clock, weather, appointments, server/PC
values); create the grid, buttons or swipe pages; use the phone's sounds, camera, microphone or sensors.

Screen mirroring with touch is itself a plugin (a page with `input: true`).

## Pages (HTML)

- One file, everything inline (CSS, JavaScript, images as `data:` URLs). No network, no external files.
- Runs in its own sandbox and is destroyed when left: expect an empty state when opened.
- Area: the macro pad, about 480×315 CSS pixels. **Font size at least `3.6vw`** (3 mm on the phone), touch
  targets at least `10vw`. Black background, red only for problems.
- **Chrome 79:** no `?.`, `??`, `||=`, `.at()`, `.replaceAll()`, `structuredClone`; no flexbox `gap`,
  `aspect-ratio`, `inset`, `:is()`, `:focus-visible`, `backdrop-filter`.
- Insert everything that comes from a service with `textContent`, never with `innerHTML`.

```js
DeskPlugin.onData(function (data) { /* what the plugin sent in "data" */ });
DeskPlugin.action('record');   // only ids listed in pages[].actions
```

If the plugin has nothing to show (program missing), it sends `data` with a hint that the page displays.

## Widgets (HTML)

Same rules and the same `DeskPlugin` API as pages (`onData`, `action`). Differences:

- Area = the occupied cells. In a 4 × 3 grid one cell is about 111 × 93 CSS pixels, full width × 2 rows
  about 464 × 193.
- **Font size in `px`, at least `17px`** (not `vw`: the width depends on the space). Touch targets at least
  `48px`.
- Data: `{"type":"data","page":"<widget-id>","data":{…}}` goes to all visible copies.
- When a page with the widget appears or is left,
  `{"type":"page","page":"<widget-id>","open":true|false}` arrives. On `open: true` send **all** data
  again: the widget starts empty each time. The same happens after a restart of the plugin and after the phone
  has reconnected.
- DeskPanel keeps the last `data` of each view and hands it to a view that just opened, so it is not empty
  until your next message. Send fresh data on `open: true` all the same.
- While a phone is slow, only the newest `data` of each view waits for it; older ones are dropped. Do not
  rely on every single message arriving: put heavy, rarely changing content (images) in the message after
  `open: true` and when it changes.
- The panel's accent colour is available as `var(--accent, #F29537)` in pages and widgets.
- On a widget you cannot swipe between pages.

Example: `plugins\beispiel\widget.html` (counter, last greeting, clock, one button).

```json
"widgets": [ { "id": "status", "name": { "de": "Gruß-Zähler", "en": "Greeting counter" }, "file": "widget.html", "w": 4, "h": 2, "actions": [ "gruss" ] } ]
```

## Example

DeskPanel comes with `beispiel`, `obs`, `discord`, `spotify` and `spiegel`. An update of DeskPanel writes one of
them only if it is missing or its `version` is higher than the installed one, and deletes nothing. Raise
`version` with every change.

Included as `plugins\beispiel`: one setting, one action with state, a page and a widget with live data.
With the permissions ticked it also shows `toast`, `vibrate`, `slot` (counter and battery), `look` (check
mark on its own button), `show` (action *Beispiel-Seite zeigen*) and events. PowerShell skeleton:

```powershell
# Save as UTF-8 WITH BOM.
$ErrorActionPreference = 'Stop'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$stdin = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), $utf8)
$stdout = New-Object System.IO.StreamWriter([Console]::OpenStandardOutput(), $utf8)
$stdout.AutoFlush = $true
function Send($message) { $stdout.WriteLine((ConvertTo-Json $message -Compress -Depth 8)) }

$pending = $stdin.ReadLineAsync()
while ($true) {
    if ($pending.Wait(200)) {
        $line = $pending.Result
        if ($null -eq $line) { break }                 # agent closed stdin: exit
        try {
            $m = ConvertFrom-Json $line
            switch ($m.type) {
                'init'   { Send @{ type = 'ready' } }
                'action' {
                    # ... do the work ...
                    Send @{ type = 'result'; id = $m.id; ok = $true }
                }
            }
        }
        catch { Send @{ type = 'log'; message = "Error: $($_.Exception.Message)" } }
        $pending = $stdin.ReadLineAsync()
    }
    # periodic work (poll a service, push state/data) goes here
}
```

PowerShell 5.1 pitfalls:
- `[Console]::In.ReadLineAsync()` blocks; only the `StreamReader` above works.
- Typographic quotes („ “ ‚ ‘) count as normal quotes and break strings: use only `'` and `"` in scripts.
- Any unintended output ends up on stdout; discard return values with `$null = …`.
- Wrap lists in `@(...)`, otherwise one element becomes a single value.
- No `?.`, `??` or ternary operator.
- An action must not block the loop for more than a few seconds.

## Security rules

1. The folder is writable by administrators only. A plugin is executable code: install only plugins whose
   content you know.
2. Plugins run **without administrator rights**. Build nothing that needs them. Commands are fixed words
   with checked values; nothing of them runs as code on the phone.
3. Only button ids and action ids come from the phone. Never execute commands, paths or code from data.
4. Secrets only as `secret` settings. Never write them to files, never output them in `data`, `state`,
   `status` or `log`. (The agent also redacts them; do not rely on it.)
5. Network access only to the service needed. Never download and execute anything.
6. `params` are input: validate them, never insert them into command text.

Remaining risk: programs running under your user account can read running plugin processes and therefore
their secrets. They cannot define or change actions.

## Testing

Without DeskPanel, in the plugin folder (PowerShell). The lines must come back as JSON:

```powershell
$lines = '{"type":"init","protocol":1,"settings":{"name":"Test"}}',
         '{"type":"action","id":1,"action":"gruss","params":{}}'
$lines | powershell -NoProfile -ExecutionPolicy Bypass -File .\plugin.ps1
```

With DeskPanel: *Plugins neu laden*, then read the status in the editor and press *Testen* (test) in the
button editor. Errors are in `C:\ProgramData\DeskPanel\logs\agent.log`.

## Setup page (optional, DeskPanel 1.11.0 or newer)

`setup` describes the guided page of the setup assistant. **Older agents (up to 1.10.1) reject a `plugin.json`
with this field**, so a plugin that uses it needs DeskPanel 1.11.0.

```json
"setup": {
  "title": { "de": "Beispiel einrichten", "en": "Set up the example" },
  "steps": [
    { "text": { "de": "…", "en": "…" }, "link": "https://example.org", "copy": "a value to copy" }
  ],
  "fields": ["name"],
  "test": true
}
```

- `steps`: at most 12; `link` must start with `https://`, `copy` is up to 200 characters.
- `fields`: keys from `settings`, entered on the same page (secrets stay write-only).
- `test`: offers **Test connection**. The plugin is switched on and the last `status` it sent is shown, so send
  a `status` in plain words for both success and failure.

## Checklist

- [ ] `id` equals the folder name, `schema` 1, no unknown fields
- [ ] `ready` is sent even without a reachable service
- [ ] Every `action` gets exactly one `result`, also on errors, with a German error message
- [ ] Exits when stdin is closed
- [ ] States (`state`) sent after `buttons` and on every change
- [ ] Secrets never output
- [ ] Only necessary permissions named; the plugin also runs without them (watch `permissions`)
- [ ] Send commands only on changes, respect the limits (write `denied` to the log)
- [ ] Send `look` and `slot` again after `buttons` and `permissions`
- [ ] `.ps1` saved as UTF-8 with BOM
- [ ] Page: one file, Chrome 79, font ≥ 3.6vw, `textContent`, hint when data is missing
- [ ] Widget: font ≥ 17px, fits its cells, resends all data on `page … open: true`
- [ ] Tested without DeskPanel and in the editor
