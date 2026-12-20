package local.deskpanel

import local.deskpanel.core.PairLink
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.app.admin.DevicePolicyManager
import android.content.ComponentName
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.wifi.WifiManager
import android.os.BatteryManager
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import android.os.SystemClock
import android.os.VibrationEffect
import android.os.Vibrator
import android.util.Log
import local.deskpanel.core.Address
import local.deskpanel.core.AgentClient
import local.deskpanel.core.AutoScreen
import local.deskpanel.core.Chef
import local.deskpanel.core.Discovery
import local.deskpanel.core.Pairing
import local.deskpanel.core.UpdateDownload
import local.deskpanel.core.ViewState
import org.json.JSONObject
import java.net.Inet4Address
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.TimeUnit

/**
 * Everything that has to keep running without a visible window: the PC link, the status server,
 * battery and screen reports. Lives as long as the process; PanelService keeps that alive.
 */
object Panel {
    private const val TAG = "DeskPanel"
    private const val CHEF_SECONDS = 30L
    /** A connection that is back within this time is never shown as lost: the screen stays as it is. */
    private const val OFFLINE_SHOW_MS = 1500L
    private const val ALIVE_SECONDS = 60L
    /** How long CPU and Wi-Fi stay awake on battery to find a lost PC again. */
    private const val BRIDGE_MS = 5 * 60_000L
    private val INPUT_KINDS = setOf("tap", "right", "down", "move", "up", "scroll")

    private lateinit var app: Context
    private lateinit var store: Store
    private var agent: AgentClient? = null
    private val main = Handler(Looper.getMainLooper())
    private val worker = Executors.newSingleThreadScheduledExecutor()
    private val pairing = Executors.newSingleThreadExecutor()
    private var chefTask: ScheduledFuture<*>? = null
    private var aliveTask: ScheduledFuture<*>? = null
    private val pressed = ConcurrentHashMap<Long, Long>()

    @Volatile private var pcState = "connecting"
    @Volatile private var serverState = "connecting"
    @Volatile private var unauthorized = false
    @Volatile private var screenOn = true
    /** The panel shows the PC values only on its "PC" tab; the PC sends them only then. */
    @Volatile private var statsWanted = false
    @Volatile private var battery: Pair<Int, Boolean>? = null
    @Volatile private var lastPanel: JSONObject? = null
    @Volatile private var lastState: JSONObject? = null
    @Volatile private var lastApp: JSONObject? = null
    @Volatile private var lastPath: JSONObject? = null
    /** The Wi-Fi network's default gateway; on the PC's own hotspot that is the PC. */
    @Volatile private var gateway = ""
    private var wifiNetwork: Network? = null
    private val icons = ConcurrentHashMap<String, JSONObject>()

    /** The visible UI, called on the main thread. */
    private var ui: ((String) -> Unit)? = null

    var running = false
        private set

    /** The sandbox of the visible plugin page; live data goes there and nowhere else. */
    var pluginSink: ((String) -> Unit)? = null

    /* ---------- app update ---------- */

    private var download: UpdateDownload? = null
    private val updater = Executors.newSingleThreadExecutor()

    private val updateTimeout = Runnable {
        download = null
        updateStatus(Texts.get(app, R.string.update_timeout) + manualDownload())
    }

    /** If the transfer inside the app does not work: the PC offers the same file to the phone's browser for a while. */
    private fun manualDownload(): String {
        val host = store.lastHost.ifEmpty { store.agentHost }
        if (host.isEmpty()) return ""
        val port = if (store.lastHost.isEmpty()) store.agentPort else store.lastPort.takeIf { it > 0 } ?: store.agentPort
        return " " + Texts.get(app, R.string.update_manual, "http://$host:$port/app")
    }

    /** Without this a silent PC (older agent, lost message) would leave "loading" on the screen forever. */
    private fun watchUpdate(ms: Long) {
        main.removeCallbacks(updateTimeout)
        if (ms > 0) main.postDelayed(updateTimeout, ms)
    }

    fun language(): String = store.language

    /** Result of the Android installer, reported by InstallStatusReceiver. */
    fun installFailed(detail: String?) {
        if (!running) return // the process was started by the installer's answer alone
        updateStatus(Texts.get(app, R.string.update_install_failed) + (if (detail.isNullOrBlank()) "" else " ($detail)"))
    }

    private fun updateStatus(text: String) {
        Log.i(TAG, "update: $text")
        publish(message("updateStatus").put("text", text))
    }

    /** Asked for in the PIN protected settings; the file comes over the authenticated connection. */
    fun requestUpdate() {
        download = null
        val sent = agent?.send(message("update")) == true
        updateStatus(Texts.get(app, if (sent) R.string.update_loading else R.string.update_pc_offline))
        if (sent) main.post { watchUpdate(15_000) }
    }

    private fun onUpdate(json: JSONObject) {
        updater.execute {
            try {
                if (json.optString("type") == "updateInfo") {
                    if (json.has("error")) {
                        main.post { watchUpdate(0) }
                        updateStatus(json.optString("error"))
                    } else {
                        download = UpdateDownload(json)
                        main.post { watchUpdate(20_000) }
                    }
                    return@execute
                }
                val current = download ?: return@execute
                val file = current.add(json)
                main.post { watchUpdate(if (file != null) 0 else 20_000) }
                if (file != null) {
                    download = null
                    updateStatus(Updater.install(app, file))
                }
            } catch (e: Exception) {
                main.post { watchUpdate(0) }
                download = null
                Log.w(TAG, "update failed", e)
                Reports.add("update", "update failed: ${Log.getStackTraceString(e).take(1500)}")
                updateStatus(Texts.get(app, R.string.update_failed) + manualDownload())
            }
        }
    }

    /** From the activity or the UI: written down, and sent to the PC at once if it is reachable. */
    fun report(kind: String, text: String) {
        Reports.add(kind, text)
        if (!running) return
        worker.execute { Reports.flush { agent?.send(it) == true } }
    }

    fun watchStats(on: Boolean) {
        statsWanted = on
        agent?.send(message("watch").put("stats", on))
    }

    fun shown(page: String) {
        agent?.send(message("shown").put("page", page))
    }

    /** One time commands of a plugin that need Android; the layout ones go to the UI. */
    private fun onCommand(json: JSONObject): Boolean {
        when (json.optString("cmd")) {
            "screen" -> main.post { if (json.optBoolean("on")) wakeDisplay("plugin") else sleepDisplay("plugin") }
            "toast" -> main.post { toastSink?.invoke(json.optString("text")) }
            "vibrate" -> main.post { vibrate(json.optLong("ms", 40).coerceIn(10, 500)) }
            else -> return false
        }
        return true
    }

    /** Shows a plugin's message above everything, also above plugin pages and widgets. */
    var toastSink: ((String) -> Unit)? = null

    fun vibrate(ms: Long) {
        val vibrator = app.getSystemService(Context.VIBRATOR_SERVICE) as Vibrator
        vibrator.vibrate(VibrationEffect.createOneShot(ms, VibrationEffect.DEFAULT_AMPLITUDE))
    }

    private val views = ViewState()

    /** The UI was loaded anew: whatever the old one showed is gone. */
    fun viewsReset() = views.clear()

    fun openPage(page: String) {
        views.page(page)
        if (agent?.send(message("pluginPage").put("page", page)) != true) {
            publish(message("pluginPage").put("page", page).put("error", "PC offline"))
        }
    }

    fun closePage() {
        views.page("")
        agent?.send(message("pageClose"))
    }

    fun pageAction(action: String) {
        agent?.send(message("pageAction").put("action", action))
    }

    /** A touch on a plugin page: only a known kind and positions between 0 and 1 are passed on. */
    fun pageInput(json: JSONObject) {
        val kind = json.optString("kind")
        val x = json.optDouble("x", -1.0)
        val y = json.optDouble("y", -1.0)
        if (kind !in INPUT_KINDS || x !in 0.0..1.0 || y !in 0.0..1.0) return
        agent?.send(
            message("pageInput").put("kind", kind).put("x", x).put("y", y).put("dy", json.optInt("dy").coerceIn(-10, 10)),
        )
    }

    fun widgetHtml(id: String) {
        agent?.send(message("widgetHtml").put("widget", id))
    }

    fun widgetsVisible(ids: org.json.JSONArray) {
        views.widgets(List(ids.length()) { ids.optString(it) })
        agent?.send(message("widgetsVisible").put("widgets", ids))
    }

    fun widgetAction(id: String, action: String) {
        agent?.send(message("widgetAction").put("widget", id).put("action", action))
    }

    fun reportMemory(appKb: Long, freeMb: Long) {
        agent?.send(message("memory").put("appKb", appKb).put("freeMb", freeMb))
    }

    fun start(context: Context) {
        if (running) return
        app = context.applicationContext
        store = Store(app)
        Reports.begin(app)
        running = true
        screenOn = (app.getSystemService(Context.POWER_SERVICE) as PowerManager).isInteractive

        val filter = IntentFilter(Intent.ACTION_SCREEN_ON).apply {
            addAction(Intent.ACTION_SCREEN_OFF)
            addAction(Intent.ACTION_BATTERY_CHANGED)
        }
        // Registering for the battery returns its current value right away.
        app.registerReceiver(receiver, filter)?.let { onBattery(it) }
        connectivity().registerNetworkCallback(
            NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI).build(), networkCallback,
        )

        agent = AgentClient(::target, agentListener, fast = { screenOn }).also { it.start() }
        scheduleChef()
        aliveTask = worker.scheduleWithFixedDelay({ Reports.alive() }, ALIVE_SECONDS, ALIVE_SECONDS, TimeUnit.SECONDS)
        Log.i(TAG, "started")
    }

    fun stop() {
        if (!running) return
        running = false
        app.unregisterReceiver(receiver)
        connectivity().unregisterNetworkCallback(networkCallback)
        main.removeCallbacks(graceOver)
        main.removeCallbacks(bridgeOver)
        bridgeUntil = 0
        plugged = false
        updateLocks()
        chefTask?.cancel(false)
        aliveTask?.cancel(false)
        val client = agent
        agent = null
        Thread { client?.stop() }.start()
    }

    fun attach(sink: (String) -> Unit) {
        ui = sink
    }

    fun detach(sink: (String) -> Unit) {
        if (ui === sink) ui = null
    }

    private fun publish(json: JSONObject) {
        val text = json.toString()
        main.post {
            // The UI is a WebView that may be gone or dying; that must never take the app down.
            try {
                ui?.invoke(text)
            } catch (e: Exception) {
                Reports.add("ui", "could not hand a message to the UI: ${Log.getStackTraceString(e).take(1200)}")
            }
        }
    }

    private fun message(type: String) = JSONObject().put("type", type)

    /** The UI was (re)loaded: send everything it needs. */
    fun ready() {
        publish(linkMessage())
        publish(message("device").put("keepScreenOn", store.keepScreenOn))
        publish(settingsMessage())
        if (store.token.isNotEmpty() && store.config.isNotEmpty()) publish(JSONObject(store.config))
        lastPanel?.let { publish(it) }
        if (pcState == "online") {
            lastPath?.let { publish(it) }
            lastState?.let { publish(it) }
            icons.values.forEach { publish(it) }
        }
    }

    private fun linkMessage() = message("link").put("pc", pcState).put("server", serverState)
        .put("unauthorized", unauthorized)

    private fun settingsMessage() = message("settings")
        .put("agentHost", store.agentHost)
        .put("agentPort", store.agentPort)
        .put("chefUrl", store.chefUrl)
        .put("hasAgentToken", store.token.isNotEmpty())
        .put("hasChefToken", store.chefToken.isNotEmpty())
        .put("adminActive", adminActive(app))

    /* ---------- display follows the PC ---------- */

    private val autoScreen = AutoScreen()
    private val graceOver = Runnable {
        if (autoScreen.graceOver() && !unauthorized) sleepDisplay("PC gone")
    }
    private var cpuLock: PowerManager.WakeLock? = null
    private var wifiLock: WifiManager.WifiLock? = null

    private fun followConnection(state: String) {
        main.post {
            main.removeCallbacks(graceOver)
            if (state == "online") {
                if (autoScreen.connected()) wakeDisplay("PC connected")
            } else if (autoScreen.disconnected()) {
                main.postDelayed(graceOver, AutoScreen.GRACE_MS)
            }
        }
    }

    private fun wakeDisplay(why: String) {
        if (!running || screenOn) return
        Log.i(TAG, "waking the display: $why")
        val power = app.getSystemService(Context.POWER_SERVICE) as PowerManager
        @Suppress("DEPRECATION")
        power.newWakeLock(PowerManager.SCREEN_BRIGHT_WAKE_LOCK or PowerManager.ACQUIRE_CAUSES_WAKEUP, "DeskPanel:wake")
            .acquire(3000)
        MainActivity.bringToFront(app)
    }

    fun adminActive(context: Context): Boolean =
        (context.getSystemService(Context.DEVICE_POLICY_SERVICE) as DevicePolicyManager)
            .isAdminActive(ComponentName(context, PanelAdmin::class.java))

    /** With no screen lock set, lockNow() only switches the display off. */
    private fun sleepDisplay(why: String) {
        if (!running || !screenOn || !adminActive(app)) return
        Log.i(TAG, "turning the display off: $why")
        (app.getSystemService(Context.DEVICE_POLICY_SERVICE) as DevicePolicyManager).lockNow()
    }

    private var plugged = false
    private var bridgeUntil = 0L
    private val bridgeOver = Runnable { updateLocks() }

    /**
     * With the display off the phone suspends and neither retries nor notices the PC coming back. So CPU and
     * Wi-Fi stay awake while on power, and on battery for a few minutes after the PC was lost. With the screen
     * on, Wi-Fi is kept out of power save, which otherwise delays and drops the heartbeat.
     */
    private fun updateLocks() {
        val bridging = running && SystemClock.elapsedRealtime() < bridgeUntil
        val cpu = cpuLock ?: (app.getSystemService(Context.POWER_SERVICE) as PowerManager)
            .newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "DeskPanel:link")
            .also { it.setReferenceCounted(false); cpuLock = it }
        val wifi = wifiLock ?: (app.getSystemService(Context.WIFI_SERVICE) as WifiManager)
            .createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "DeskPanel:link")
            .also { it.setReferenceCounted(false); wifiLock = it }
        if (plugged || bridging) cpu.acquire() else if (cpu.isHeld) cpu.release()
        if (plugged || bridging || (running && screenOn)) wifi.acquire() else if (wifi.isHeld) wifi.release()
    }

    private fun bridge(lost: Boolean) {
        main.post {
            main.removeCallbacks(bridgeOver)
            bridgeUntil = if (lost) SystemClock.elapsedRealtime() + BRIDGE_MS else 0
            if (lost) main.postDelayed(bridgeOver, BRIDGE_MS + 500)
            if (running) updateLocks()
        }
    }

    /* ---------- network ---------- */

    private fun connectivity() = app.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager

    private val networkCallback = object : ConnectivityManager.NetworkCallback() {
        override fun onLinkPropertiesChanged(network: Network, link: LinkProperties) {
            wifiNetwork = network
            val next = link.routes.firstOrNull { it.isDefaultRoute && it.gateway is Inet4Address }?.gateway?.hostAddress.orEmpty()
            if (next == gateway) return
            gateway = next
            agent?.reconnect("the Wi-Fi network changed")
        }

        override fun onLost(network: Network) {
            if (network != wifiNetwork) return
            wifiNetwork = null
            gateway = ""
            agent?.reconnect("Wi-Fi lost")
        }
    }

    /* ---------- PC ---------- */

    private fun target(): AgentClient.Target? {
        if (store.token.isEmpty()) return null
        val last = if (store.lastHost.isNotEmpty() && store.lastPort > 0) Address(store.lastHost, store.lastPort) else null
        val preferred = gateway.takeIf { it.isNotEmpty() }?.let { Address(it, store.agentPort) }
        return AgentClient.Target(store.agentHost, store.agentPort, store.token, last, store.device, preferred,
            usb = Address("127.0.0.1", store.agentPort))
    }

    private val showOffline = Runnable { publish(linkMessage()) }

    private val agentListener = object : AgentClient.Listener {
        override fun onState(state: String) {
            pcState = state
            followConnection(state)
            if (state == "online") bridge(false)
            Reports.event("pc $state")
            if (state == "online") {
                unauthorized = false
                main.removeCallbacks(showOffline)
                reportScreen()
                reportBattery()
                reportDevice()
                agent?.send(message("watch").put("stats", statsWanted))
                // The PC starts every connection without views: say again what is on the screen.
                views.resume().forEach { agent?.send(it) }
                Reports.flush { agent?.send(it) == true }
            } else {
                lastState = null
                lastApp = null
                lastPath = null
                pressed.clear()
            }
            Log.i(TAG, "pc $state")
            // The panel keeps its layout either way; "offline" is only shown if it lasts.
            if (state == "online") publish(linkMessage())
            else {
                main.removeCallbacks(showOffline)
                main.postDelayed(showOffline, OFFLINE_SHOW_MS)
            }
        }

        override fun onAddress(address: Address) {
            if (address.host != store.lastHost || address.port != store.lastPort) {
                store.lastHost = address.host
                store.lastPort = address.port
            }
        }

        override fun onLost(reason: String) {
            bridge(true)
            // Queued now, in phone.log on the PC after the next connect.
            Reports.add("link", "connection lost: $reason (screen ${if (screenOn) "on" else "off"}, ${if (plugged) "on power" else "on battery"})")
        }

        override fun onFault(where: String, error: Throwable) {
            Reports.add("fault", "$where: ${Log.getStackTraceString(error).take(1500)}")
        }

        override fun onMessage(json: JSONObject) {
            // Answer of the heartbeat: it only proves the line is alive, the UI has no use for it.
            if (json.optString("type") == "pong") return
            if (json.optString("type").startsWith("update")) {
                onUpdate(json)
                return
            }
            if (json.optString("type") == "pluginData") {
                val text = json.toString()
                main.post { pluginSink?.invoke(text) }
                return
            }
            if (json.optString("type") == "command" && onCommand(json)) return
            when (json.optString("type")) {
                "config" -> {
                    // Never let a config without PIN open the hidden exit.
                    val pin = json.optString("pin")
                    if (pin.isEmpty()) json.put("pin", store.pin) else store.pin = pin
                    store.config = json.toString()
                    val url = json.optString("chefUrl").trim()
                    main.post { followChefUrl(url) }
                }
                "state" -> lastState = json
                "app" -> lastApp = json
                "path" -> lastPath = json
                "icon" -> icons[json.optString("ref")] = json
                "ack" -> {
                    val seq = json.optLong("seq")
                    pressed.remove(seq)?.let { sent ->
                        val ms = (SystemClock.elapsedRealtimeNanos() - sent) / 1_000_000.0
                        agent?.send(message("latency").put("seq", seq).put("ms", ms))
                    }
                }
            }
            publish(json)
        }

        override fun onUnauthorized() {
            unauthorized = true
        }
    }

    fun press(id: String, seq: Long) {
        pressed[seq] = SystemClock.elapsedRealtimeNanos()
        // Only the button id goes to the PC; what it does is defined there.
        if (agent?.send(message("press").put("id", id).put("seq", seq)) != true) {
            pressed.remove(seq)
            publish(message("ack").put("id", id).put("seq", seq).put("ok", false).put("error", "PC offline"))
        }
    }

    fun requestIcon(ref: String) {
        agent?.send(message("icon").put("ref", ref))
    }

    /** So that the PC log shows whether the display automatic can work. */
    fun reportDevice() {
        @Suppress("DEPRECATION")
        val version = app.packageManager.getPackageInfo(app.packageName, 0).versionCode
        agent?.send(message("device").put("admin", adminActive(app)).put("version", version))
    }

    private fun reportScreen() {
        agent?.send(message("screen").put("on", screenOn))
    }

    private fun reportBattery() {
        val (level, charging) = battery ?: return
        agent?.send(message("battery").put("level", level).put("charging", charging))
    }

    /* ---------- status server ---------- */

    /** The URL set in the PC editor wins. An empty one leaves the phone's own setting alone. */
    private fun followChefUrl(url: String) {
        if (url.isEmpty() || url == store.chefUrl) return
        store.chefUrl = url
        serverState = "connecting"
        publish(settingsMessage())
        publish(linkMessage())
        scheduleChef()
    }

    private fun scheduleChef() {
        chefTask?.cancel(false)
        chefTask = null
        if (!running || !screenOn) return
        chefTask = worker.scheduleWithFixedDelay(::fetchChef, 0, CHEF_SECONDS, TimeUnit.SECONDS)
    }

    private fun fetchChef() {
        try {
            val url = store.chefUrl
            val data = if (url.isEmpty()) null else Chef.fetch(url, store.chefToken)
            val state = if (data == null) "offline" else "online"
            if (data != null) {
                val update = message("panel").put("data", data).put("fetchedAt", System.currentTimeMillis())
                lastPanel = update
                publish(update)
            }
            if (state != serverState) {
                serverState = state
                Log.i(TAG, "server $state")
                publish(linkMessage())
            }
        } catch (e: Exception) {
            // An exception would silently end the schedule.
            Log.w(TAG, "status fetch failed", e)
        }
    }

    /* ---------- screen and battery ---------- */

    private val receiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            when (intent.action) {
                Intent.ACTION_BATTERY_CHANGED -> onBattery(intent)
                Intent.ACTION_SCREEN_OFF -> {
                    screenOn = false
                    updateLocks()
                    reportScreen()
                    scheduleChef()
                    // Whoever turns the screen on again must not find the PIN pad or menu open.
                    publish(message("home"))
                }
                Intent.ACTION_SCREEN_ON -> {
                    screenOn = true
                    updateLocks()
                    reportScreen()
                    reportBattery()
                    agent?.poke()
                    scheduleChef()
                    MainActivity.bringToFront(app)
                }
            }
        }
    }

    private fun onBattery(intent: Intent) {
        val level = intent.getIntExtra(BatteryManager.EXTRA_LEVEL, -1)
        val scale = intent.getIntExtra(BatteryManager.EXTRA_SCALE, 100)
        if (level < 0 || scale <= 0) return
        val status = intent.getIntExtra(BatteryManager.EXTRA_STATUS, -1)
        val charging = status == BatteryManager.BATTERY_STATUS_CHARGING || status == BatteryManager.BATTERY_STATUS_FULL
        plugged = intent.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0) != 0
        updateLocks()
        val next = level * 100 / scale to charging
        if (next == battery) return
        battery = next
        reportBattery()
    }

    /* ---------- settings and pairing ---------- */

    /** The panel UI keeps the choice itself; this copy is for the texts written in Kotlin. */
    fun setLanguage(json: JSONObject) {
        val value = json.optString("language")
        if (value == "auto" || value == "de" || value == "en") store.language = value
    }

    fun saveSettings(json: JSONObject) {
        store.agentHost = json.optString("agentHost").trim()
        store.agentPort = json.optInt("agentPort", 8765).takeIf { it in 1..65535 } ?: 8765
        store.chefUrl = json.optString("chefUrl").trim()
        if (json.has("chefToken")) store.chefToken = json.optString("chefToken").trim()
        applySettings()
    }

    private fun applySettings() {
        publish(settingsMessage())
        serverState = "connecting"
        publish(linkMessage())
        scheduleChef()
        agent?.reconnect()
    }

    /** Exchanges the code shown in the PC editor for the token and the server data. */
    /** A scanned QR code: the PC's addresses are tried until one answers. */
    fun pairLink(text: String) {
        val link = PairLink.parse(text) ?: return publish(message("pairResult").put("ok", false).put("error", "bad_qr"))
        pairing.execute {
            var host = link.hosts.first()
            var result: Pairing.Result = Pairing.Result.Failed("unreachable")
            for (next in link.hosts) {
                host = next
                result = Pairing.pair(Address(next, link.port), link.code)
                if (result !is Pairing.Result.Failed || result.reason != "unreachable") break
            }
            finishPairing(host, link.port, result)
        }
    }

    fun pair(json: JSONObject) {
        val host = json.optString("host").trim()
        val port = json.optInt("port", 8765)
        val code = json.optString("code").trim()
        pairing.execute {
            val address = if (host.isNotEmpty()) Address(host, port) else Discovery.find()
            val result = if (address == null) Pairing.Result.Failed("not_found") else Pairing.pair(address, code)
            finishPairing(host, port, result)
        }
    }

    private fun finishPairing(host: String, port: Int, result: Pairing.Result) {
        val reply = message("pairResult")
        when (result) {
            is Pairing.Result.Ok -> {
                // A different PC or a new token: what was cached belongs to the old one.
                store.config = ""
                store.agentHost = host
                store.agentPort = port
                store.token = result.token
                if (result.chefUrl.isNotEmpty()) {
                    store.chefUrl = result.chefUrl
                    store.chefToken = result.chefToken
                }
                unauthorized = false
                Log.i(TAG, "paired")
                publish(reply.put("ok", true))
                applySettings()
            }
            is Pairing.Result.Failed -> {
                Log.i(TAG, "pairing failed: ${result.reason}")
                publish(reply.put("ok", false).put("error", result.reason))
            }
        }
    }

    var keepScreenOn: Boolean
        get() = store.keepScreenOn
        set(value) {
            store.keepScreenOn = value
        }
}
