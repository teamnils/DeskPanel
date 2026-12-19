# Bridge between the panel UI (`ui/`) and Android

The UI never opens a connection itself. Kotlin does all networking (phase 4);
the browser preview fakes it with `preview/mock.js`. Both directions carry JSON strings.

## Native to UI: `window.Panel.receive(json)`

Messages from the PC agent are passed on unchanged:
`config`, `state` (with `looks`, `slot`, `brightness` from plugins), `stats`, `ack`, `navigate`, `icon`,
`app` (`page`: id linked to the app in front, or null), `command` (`cmd`: `show` with `page`, `back`,
`keepScreenOn` with `on`). The commands `toast`, `vibrate` and `screen` are handled natively.

Messages made by the native side:

| type | fields | when |
|---|---|---|
| `link` | `pc`, `server`: `"online"`, `"connecting"` or `"offline"`; `unauthorized` (token refused) | on every change |
| `panel` | `data` (panel.json as received, or null), `fetchedAt` (ms since 1970) | after each fetch |
| `device` | `keepScreenOn` (bool) | on start and on change |
| `settings` | `agentHost`, `agentPort`, `chefUrl`, `hasAgentToken`, `hasChefToken`, `adminActive` | on start and after saving |
| `pairResult` | `ok`, `error`? | answer to `pair`: `not_found`, `unreachable`, `closed`, `no_pin`, `wrong_code`, `bad_server` |
| `exit` | | the native side saw a 3 s press on the clock |
| `pluginPage` | `page`, `html` or `error` | from the agent, answer to `pluginPage` |
| `pageError` | `error` | a plugin page action failed |
| `updateStatus` | `text` | progress of the app update |
| `path` | `path`: `"hotspot"` or `"wlan"`; `hotspot`: the PC's hotspot is running | how this phone reaches the PC; shown in the menu, with a hint if the hotspot would be the better way |
| `visible` | `on` | the app window went away or came back; while away no widgets or plugin page are kept |
| `widget` | `widget`, `html` | from the agent, answer to `widgetHtml` |
| `swipe` | `dir` (1 or -1) | a swipe inside a plugin page that is a swipe page (`deskpanel-swipe:<dir>`) |
| `home` | | Home button or screen off: close PIN pad, menu and folders |

Stored tokens are never sent to the UI, only the two `has…Token` flags.

On `ready` the native side sends the current `link`, `device`, `settings`, the cached `config`
(so the PIN works while the PC is off) and the last `panel`.

## UI to native: `window.DeskNative.post(json)`

| type | fields | meaning |
|---|---|---|
| `ready` | | UI loaded, send the current state |
| `press` | `id`, `seq` | forward to the agent; native measures the latency until `ack` |
| `icon` | `ref` | ask the agent for an `img:` icon |
| `haptic` | | short vibration |
| `keepScreenOn` | `on` | |
| `statsWanted` | `on` | the PC tab is shown (only then the agent measures and sends `stats`) |
| `jsError` | `text` | a script error of the UI, for the agent's phone log |
| `openLauncher` | | open another installed launcher |
| `saveSettings` | `agentHost`, `agentPort`, `chefUrl`, `chefToken`? | a missing token means "keep" |
| `pair` | `host` (empty: search), `port`, `code` | pair with the code from the PC editor |
| `pluginPage` | `page` | ask the agent for a plugin page |
| `pluginView` | `page`, `html`, `rect` (CSS px) | show the page in its own sandbox: a second WebView without bridge or network |
| `pluginClose` | | destroy that sandbox |
| `pageClose` | | tell the agent that the page was left |
| `update` | | download the newer app from the PC and start Android's install dialog |
| `requestAdmin` | | show Android's device admin dialog (used to switch the display off) |
| `widgetHtml` | `widget` | ask the agent for a widget's HTML |
| `widgetView` | `key`, `widget`, `html`, `rect` | a sandbox over the widget's cells (like `pluginView`) |
| `widgetClose` | `key` | destroy it |
| `widgetsVisible` | `widgets` | ids now on screen; the agent tells the plugins |
| `closeApp` | | |
| `shown` | `page` | the page now on screen, for plugin events |
| `brightness` | `level` (1-100 or null) | window brightness wanted by a plugin; null: the phone's own |

On the phone each widget is its own WebView without bridge, not an iframe: Android would give an iframe
the native interface too. Live data (`pluginData` from the agent) goes straight into the sandbox, and a page action goes
straight from the sandbox to the agent (`pageAction`); the main UI sees neither.

`screen` and `battery` messages to the agent are handled natively; the UI is not involved.

## Icons

`set:<name>` is looked up in `window.LUCIDE`, defined by `icons.js`. That file is not in git:
it is `window.LUCIDE=` followed by `shared/icons/lucide.json`. The preview server and the
Android build create it.

## PIN

The PIN comes with `config` and is changed only in the PC editor. While the phone has no PIN
(never paired), five taps open the menu directly so that pairing data can be entered.
