package local.deskpanel

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.app.ActivityManager
import android.app.admin.DevicePolicyManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.ApplicationInfo
import android.content.pm.PackageManager
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.view.Gravity
import android.widget.TextView
import android.os.Build
import android.os.Bundle
import android.os.Debug
import android.os.SystemClock
import android.os.Handler
import android.os.Looper
import android.util.Log
import android.view.MotionEvent
import android.view.View
import android.view.WindowManager
import android.webkit.ConsoleMessage
import android.webkit.JavascriptInterface
import android.webkit.RenderProcessGoneDetail
import android.webkit.WebChromeClient
import android.webkit.WebResourceRequest
import android.webkit.WebResourceResponse
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.FrameLayout
import org.json.JSONException
import org.json.JSONObject
import java.io.ByteArrayInputStream
import java.io.IOException
import kotlin.math.hypot
import kotlin.math.roundToInt

/** The full screen WebView with the bundled UI and the bridge to it. */
class MainActivity : Activity() {
    private fun scanQr() {
        if (checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(arrayOf(Manifest.permission.CAMERA), REQUEST_CAMERA)
        } else {
            startActivityForResult(Intent(this, ScanActivity::class.java), REQUEST_SCAN)
        }
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        if (requestCode != REQUEST_CAMERA) return
        if (grantResults.firstOrNull() == PackageManager.PERMISSION_GRANTED) scanQr()
        else sink(JSONObject().put("type", "pairResult").put("ok", false).put("error", "no_camera").toString())
    }

    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        if (requestCode != REQUEST_SCAN || resultCode != RESULT_OK) return
        data?.getStringExtra(ScanActivity.EXTRA_TEXT)?.let { Panel.pairLink(it) }
    }

    private lateinit var web: WebView
    private lateinit var root: FrameLayout
    private var pluginWeb: WebView? = null
    private var pluginPage = ""
    private var lastPageAction = 0L
    private var loaded = false

    private val handler = Handler(Looper.getMainLooper())
    private var downX = 0f
    private var downY = 0f
    private val longPress = Runnable { sink(JSONObject().put("type", "exit").toString()) }

    private val sink: (String) -> Unit = { json ->
        // quote() makes the message one string literal, whatever it contains.
        if (loaded && !gone) {
            try {
                web.evaluateJavascript("window.Panel.receive(${JSONObject.quote(json)})", null)
            } catch (e: RuntimeException) {
                // A WebView that is dying; the activity is recreated by onRenderProcessGone.
                Reports.event("could not reach the UI: ${e.javaClass.simpleName}")
            }
        }
    }

    /** The main WebView lost its renderer: nothing may touch it until the activity is recreated. */
    private var gone = false
    private val goneAt = ArrayDeque<Long>()

    @SuppressLint("SetJavaScriptEnabled", "AddJavascriptInterface")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        Reports.event(if (savedInstanceState != null) "activity created again by the system" else "activity created")
        showOverLockScreen()
        PanelService.start(this)
        Panel.start(this)

        val debuggable = applicationInfo.flags and ApplicationInfo.FLAG_DEBUGGABLE != 0
        WebView.setWebContentsDebuggingEnabled(debuggable)
        web = WebView(this)
        web.setBackgroundColor(Color.BLACK)
        web.isVerticalScrollBarEnabled = false
        web.isHorizontalScrollBarEnabled = false
        web.overScrollMode = View.OVER_SCROLL_NEVER
        web.isLongClickable = false
        web.setOnLongClickListener { true }
        web.settings.apply {
            javaScriptEnabled = true
            textZoom = 100 // the layout is sized in physical millimetres; ignore the system font size
            allowFileAccess = false
            allowContentAccess = false
            setSupportZoom(false)
        }
        web.webViewClient = client
        web.webChromeClient = object : WebChromeClient() {
            override fun onConsoleMessage(message: ConsoleMessage): Boolean {
                if (message.messageLevel() == ConsoleMessage.MessageLevel.ERROR) {
                    Log.e("DeskPanel", "ui: ${message.message()} (${message.sourceId()}:${message.lineNumber()})")
                }
                return true
            }
        }
        web.addJavascriptInterface(Bridge(), "DeskNative")
        Panel.pluginSink = ::deliver
        Panel.toastSink = ::showToast
        root = FrameLayout(this)
        root.setBackgroundColor(Color.BLACK)
        root.addView(web, FrameLayout.LayoutParams(-1, -1))
        setContentView(root)
        // Keep the system bars away even if something brought them up without a focus change.
        @Suppress("DEPRECATION")
        window.decorView.setOnSystemUiVisibilityChangeListener { flags ->
            if (flags and View.SYSTEM_UI_FLAG_FULLSCREEN == 0) immersive()
        }
        applyKeepScreenOn(Panel.keepScreenOn)
        Log.i("DeskPanel", "webview ${web.settings.userAgentString}")
        web.loadUrl("https://$HOST/ui/index.html")
    }

    /** Serves the bundled files under a made-up origin; nothing else is ever loaded. */
    private val client = object : WebViewClient() {
        override fun shouldInterceptRequest(view: WebView, request: WebResourceRequest): WebResourceResponse {
            val path = request.url.path.orEmpty()
            if (request.url.host == HOST && path.startsWith("/ui/") && !path.contains("..")) {
                try {
                    val type = when (path.substringAfterLast('.')) {
                        "html" -> "text/html"
                        "css" -> "text/css"
                        "js" -> "text/javascript"
                        "woff2" -> "font/woff2"
                        else -> "text/plain"
                    }
                    val response = WebResourceResponse(type, "utf-8", assets.open(path.removePrefix("/")))
                    response.responseHeaders = mapOf(
                        "Content-Security-Policy" to "default-src 'self'; img-src 'self' data:",
                        "Cache-Control" to "no-store",
                    )
                    return response
                } catch (e: IOException) {
                    Log.w("DeskPanel", "missing asset $path")
                }
            }
            return WebResourceResponse("text/plain", "utf-8", 404, "Not Found", emptyMap(), ByteArrayInputStream(ByteArray(0)))
        }

        override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest) = true

        override fun onRenderProcessGone(view: WebView, detail: RenderProcessGoneDetail): Boolean {
            rendererGone("main view", detail)
            return true
        }
    }

    /**
     * The WebView's renderer was ended (usually for memory). The view cannot be used any more, so the activity
     * is built anew; the layout comes straight back from the stored config. Never in a tight loop.
     */
    private fun rendererGone(which: String, detail: RenderProcessGoneDetail) {
        gone = true
        Panel.report("webview", "renderer of the $which is gone, crashed=${detail.didCrash()}, priority=${detail.rendererPriorityAtExit()}")
        val now = SystemClock.elapsedRealtime()
        goneAt.addLast(now)
        while (goneAt.size > 3) goneAt.removeFirst()
        val hurry = goneAt.size == 3 && now - goneAt.first() < 60_000
        handler.postDelayed({ if (!isFinishing && !isDestroyed) recreate() }, if (hurry) 5000 else 0)
    }

    private inner class Bridge {
        /** "auto", "de" or "en": the web page reads it before it draws anything. */
        @JavascriptInterface
        fun language(): String = Panel.language()

        @JavascriptInterface
        fun systemLanguage(): String = java.util.Locale.getDefault().language

        @JavascriptInterface
        fun post(json: String) {
            val message = try {
                JSONObject(json)
            } catch (e: JSONException) {
                return
            }
            runOnUiThread {
                // One bad message must not end the app.
                try {
                    handle(message)
                } catch (e: Exception) {
                    Panel.report("ui-message", "'${message.optString("type")}' failed: ${Log.getStackTraceString(e).take(1500)}")
                }
            }
        }
    }

    private fun handle(m: JSONObject) {
        when (m.optString("type")) {
            "ready" -> {
                loaded = true
                Panel.viewsReset()
                Log.i("DeskPanel", "ui ready")
                Panel.attach(sink)
                Panel.ready()
            }
            "press" -> Panel.press(m.optString("id"), m.optLong("seq"))
            "icon" -> Panel.requestIcon(m.optString("ref"))
            "haptic" -> vibrate()
            "shown" -> Panel.shown(m.optString("page"))
            "brightness" -> setBrightness(if (m.isNull("level")) null else m.optInt("level").coerceIn(1, 100))
            "keepScreenOn" -> {
                Panel.keepScreenOn = m.optBoolean("on")
                applyKeepScreenOn(m.optBoolean("on"))
            }
            "statsWanted" -> Panel.watchStats(m.optBoolean("on"))
            "jsError" -> Panel.report("js-error", m.optString("text").take(1200))
            "openLauncher" -> openLauncher()
            "saveSettings" -> Panel.saveSettings(m)
            "setLanguage" -> Panel.setLanguage(m)
            "pair" -> Panel.pair(m)
            "scanQr" -> scanQr()
            "closeApp" -> closeApp()
            "requestAdmin" -> requestAdmin()
            "update" -> Panel.requestUpdate()
            "pluginPage" -> Panel.openPage(m.optString("page"))
            "pluginView" -> showPlugin(m)
            "pluginClose" -> destroyPlugin()
            "pageClose" -> Panel.closePage()
            "widgetHtml" -> Panel.widgetHtml(m.optString("widget"))
            "widgetView" -> showWidget(m)
            "widgetClose" -> destroyWidget(m.optString("key"))
            "widgetsVisible" -> m.optJSONArray("widgets")?.let { Panel.widgetsVisible(it) }
        }
    }

    /*
     * A plugin page gets a WebView of its own: no JavaScript interface (those would reach every frame),
     * no network, no files. All it can do is navigate to deskpanel-action:<id>, which is turned into a
     * page action; the PC checks that the page is allowed to trigger it.
     */
    @SuppressLint("SetJavaScriptEnabled")
    private fun showPlugin(m: JSONObject) {
        destroyPlugin()
        pluginWeb = sandbox(m, Panel::pageAction) ?: return
        pluginPage = m.optString("page")
    }

    /* Widgets: the same sandbox, one per placement, by button id. */
    private class Widget(val view: WebView, val id: String)
    private val widgets = mutableMapOf<String, Widget>()

    private fun showWidget(m: JSONObject) {
        val key = m.optString("key")
        val id = m.optString("widget")
        destroyWidget(key)
        if (widgets.size >= 4) return // each one costs memory
        val view = sandbox(m, { action -> Panel.widgetAction(id, action) }) ?: return
        widgets[key] = Widget(view, id)
    }

    private fun destroyWidget(key: String) {
        val widget = widgets.remove(key) ?: return
        discard(widget.view)
    }

    private fun discard(view: WebView) {
        root.removeView(view)
        try {
            view.stopLoading()
            view.destroy()
        } catch (e: RuntimeException) {
            // already gone with its renderer
        }
    }

    /** Live data goes only to the views of exactly that page or widget. */
    private fun deliver(json: String) {
        val target = try { JSONObject(json).optString("page") } catch (e: JSONException) { return }
        val script = "window.__deskData&&__deskData(JSON.parse(${JSONObject.quote(json)}).data)"
        // Kept for a view that is still loading, see onPageFinished.
        lastData[target] = script
        if (target == pluginPage) pluginWeb?.evaluateJavascript(script, null)
        widgets.values.filter { it.id == target }.forEach { it.view.evaluateJavascript(script, null) }
    }

    private val lastData = mutableMapOf<String, String>()

    private fun sandbox(m: JSONObject, onAction: (String) -> Unit): WebView? {
        val rect = m.optJSONObject("rect") ?: return null
        val viewId = m.optString("widget").ifEmpty { m.optString("page") }
        val view = WebView(this)
        view.setBackgroundColor(Color.BLACK)
        view.isVerticalScrollBarEnabled = false
        view.overScrollMode = View.OVER_SCROLL_NEVER
        view.setOnLongClickListener { true }
        view.settings.apply {
            javaScriptEnabled = true
            textZoom = 100
            blockNetworkLoads = true
            allowFileAccess = false
            allowContentAccess = false
            setSupportZoom(false)
        }
        view.webViewClient = object : WebViewClient() {
            override fun shouldInterceptRequest(v: WebView, request: WebResourceRequest): WebResourceResponse? =
                if (request.url.scheme == "data") null
                else WebResourceResponse("text/plain", "utf-8", 404, "Blocked", emptyMap(), ByteArrayInputStream(ByteArray(0)))

            override fun shouldOverrideUrlLoading(v: WebView, request: WebResourceRequest): Boolean {
                val url = request.url
                val action = url.schemeSpecificPart.orEmpty()
                val now = SystemClock.elapsedRealtime()
                // A swipe on a swipe page: only the UI decides where it goes.
                if (url.scheme == "deskpanel-swipe" && (action == "1" || action == "-1")) {
                    handler.post { sink(JSONObject().put("type", "swipe").put("dir", action.toInt()).toString()) }
                }
                if (url.scheme == "deskpanel-action" && ACTION_ID.matches(action) && now - lastPageAction > 200) {
                    lastPageAction = now
                    vibrate()
                    onAction(action)
                }
                return true // nothing is ever navigated to
            }

            // A plugin page or widget died: only it goes, the panel stays as it is.
            override fun onRenderProcessGone(v: WebView, detail: RenderProcessGoneDetail): Boolean {
                Panel.report("webview", "renderer of a plugin view is gone, crashed=${detail.didCrash()}")
                if (v === pluginWeb) {
                    destroyPlugin()
                    sink(JSONObject().put("type", "home").toString())
                } else {
                    widgets.entries.firstOrNull { it.value.view === v }?.let { destroyWidget(it.key) }
                }
                return true
            }

            // Data that arrived while the page was still loading.
            override fun onPageFinished(v: WebView, url: String) {
                lastData[viewId]?.let { v.evaluateJavascript(it, null) }
            }
        }
        // Touch positions arrive as console lines: unlike navigations they are never merged or dropped.
        view.webChromeClient = object : WebChromeClient() {
            override fun onConsoleMessage(message: ConsoleMessage): Boolean {
                val text = message.message()
                if (text.startsWith("desk-input:") && text.length < 200) {
                    try {
                        Panel.pageInput(JSONObject(text.removePrefix("desk-input:")))
                    } catch (e: JSONException) {
                        Log.w("DeskPanel", "unreadable page input")
                    }
                }
                return true
            }
        }
        val density = resources.displayMetrics.density
        fun px(key: String) = (rect.optDouble(key) * density).roundToInt()
        val params = FrameLayout.LayoutParams(px("width"), px("height"))
        params.leftMargin = px("x")
        params.topMargin = px("y")
        root.addView(view, params)
        view.loadDataWithBaseURL(null, m.optString("html"), "text/html", "utf-8", null)
        return view
    }

    /** Gone completely, not hidden: the phone has little memory. */
    private fun destroyPlugin() {
        val view = pluginWeb ?: return
        pluginWeb = null
        lastData.remove(pluginPage) // a page starts empty the next time
        pluginPage = ""
        discard(view)
        handler.postDelayed(::reportMemory, 2000)
    }

    private fun reportMemory() {
        val own = Debug.MemoryInfo()
        Debug.getMemoryInfo(own)
        val system = ActivityManager.MemoryInfo()
        (getSystemService(Context.ACTIVITY_SERVICE) as ActivityManager).getMemoryInfo(system)
        Log.i("DeskPanel", "memory: app ${own.totalPss} kB, free ${system.availMem / 1048576} MB")
        Panel.reportMemory(own.totalPss.toLong(), system.availMem / 1048576)
    }

    override fun onStop() {
        // Before the views go: the UI must know that they are gone, and builds them again when shown.
        if (loaded) sink(JSONObject().put("type", "visible").put("on", false).toString())
        if (pluginWeb != null || widgets.isNotEmpty()) {
            destroyPlugin()
            widgets.keys.toList().forEach(::destroyWidget)
            sink(JSONObject().put("type", "home").toString())
        }
        super.onStop()
    }

    private fun requestAdmin() {
        startActivity(
            Intent(DevicePolicyManager.ACTION_ADD_DEVICE_ADMIN)
                .putExtra(DevicePolicyManager.EXTRA_DEVICE_ADMIN, ComponentName(this, PanelAdmin::class.java))
                .putExtra(DevicePolicyManager.EXTRA_ADD_EXPLANATION, Texts.get(this, R.string.admin_why)),
        )
    }

    /** Once, as soon as the panel is paired. */
    private fun askForAdminOnce(): Boolean {
        val store = Store(this)
        if (store.token.isEmpty() || store.askedAdmin || Panel.adminActive(this)) return false
        store.askedAdmin = true
        requestAdmin()
        return true
    }

    /**
     * Once, after the display admin question: Android's own "let this app run in the background" dialog. Without
     * it the phone's power saving may end the panel while the screen is off, and the dock is offline until it restarts.
     */
    @SuppressLint("BatteryLife")
    private fun askToKeepRunningOnce() {
        val store = Store(this)
        if (store.token.isEmpty() || store.askedBattery || !(store.askedAdmin || Panel.adminActive(this))) return
        val power = getSystemService(Context.POWER_SERVICE) as android.os.PowerManager
        if (power.isIgnoringBatteryOptimizations(packageName)) return
        store.askedBattery = true
        try {
            startActivity(
                Intent(android.provider.Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS)
                    .setData(android.net.Uri.parse("package:$packageName")),
            )
        } catch (e: RuntimeException) {
            Log.w("DeskPanel", "no battery dialog on this phone")
        }
    }

    private fun vibrate() = Panel.vibrate(15)

    /** Only for this window: null gives the phone's own setting back. */
    private fun setBrightness(level: Int?) {
        val params = window.attributes
        params.screenBrightness = if (level == null) WindowManager.LayoutParams.BRIGHTNESS_OVERRIDE_NONE else level / 100f
        window.attributes = params
    }

    private var toastView: TextView? = null
    private val hideToast = Runnable {
        toastView?.let { root.removeView(it) }
        toastView = null
    }

    private fun showToast(text: String) {
        handler.removeCallbacks(hideToast)
        hideToast.run()
        val view = TextView(this)
        view.text = text
        view.setTextColor(Color.WHITE)
        view.textSize = 18f
        view.maxLines = 3
        view.gravity = Gravity.CENTER
        val density = resources.displayMetrics.density
        val pad = (12 * density).roundToInt()
        view.setPadding(pad, pad, pad, pad)
        view.background = GradientDrawable().apply {
            setColor(Color.rgb(39, 43, 48))
            cornerRadius = 10 * density
        }
        val params = FrameLayout.LayoutParams(-2, -2, Gravity.BOTTOM or Gravity.CENTER_HORIZONTAL)
        params.setMargins(pad, 0, pad, pad * 2)
        root.addView(view, params)
        toastView = view
        handler.postDelayed(hideToast, 3000)
    }

    private fun applyKeepScreenOn(on: Boolean) {
        if (on) window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        else window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
    }

    /** Another home app; on Huawei phones the vendor's launcher if there are several. */
    private fun otherLauncher(): Intent? {
        val home = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_HOME)
        val others = packageManager.queryIntentActivities(home, PackageManager.MATCH_DEFAULT_ONLY)
            .map { it.activityInfo }
            .filter { it.packageName != packageName && it.packageName != "com.android.settings" }
        val choice = others.firstOrNull { it.packageName == "com.huawei.android.launcher" } ?: others.firstOrNull() ?: return null
        return Intent(home).setComponent(ComponentName(choice.packageName, choice.name)).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
    }

    private fun openLauncher() {
        otherLauncher()?.let { startActivity(it) } ?: Log.w("DeskPanel", "no other launcher found")
    }

    private fun closeApp() {
        Log.i("DeskPanel", "closed by the user")
        Reports.cleanStop("closed by the user")
        openLauncher() // even if the panel is the home app, something else must be visible
        PanelService.stop(this)
        finishAndRemoveTask()
    }

    private fun showOverLockScreen() {
        if (Build.VERSION.SDK_INT >= 27) {
            setShowWhenLocked(true)
            setTurnScreenOn(true)
        } else {
            @Suppress("DEPRECATION")
            window.addFlags(WindowManager.LayoutParams.FLAG_SHOW_WHEN_LOCKED or WindowManager.LayoutParams.FLAG_TURN_SCREEN_ON)
        }
    }

    /**
     * Fallback exit that does not depend on how the page handles touches:
     * holding the clock (top of the left third) for 3 s opens the PIN pad.
     */
    override fun dispatchTouchEvent(event: MotionEvent): Boolean {
        val view = window.decorView
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                downX = event.x
                downY = event.y
                if (event.x < view.width / 3f && event.y < view.height * 0.28f) handler.postDelayed(longPress, 3000)
            }
            MotionEvent.ACTION_MOVE ->
                if (hypot(event.x - downX, event.y - downY) > view.height * 0.08f) handler.removeCallbacks(longPress)
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> handler.removeCallbacks(longPress)
        }
        return super.dispatchTouchEvent(event)
    }

    private fun immersive() {
        @Suppress("DEPRECATION")
        window.decorView.systemUiVisibility = (
            View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY or View.SYSTEM_UI_FLAG_FULLSCREEN or View.SYSTEM_UI_FLAG_HIDE_NAVIGATION or
                View.SYSTEM_UI_FLAG_LAYOUT_STABLE or View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN or View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION
            )
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) immersive()
    }

    override fun onResume() {
        super.onResume()
        immersive()
        // Only for the launch itself (boot): afterwards it would switch the display on again behind
        // the back of the power button.
        if (Build.VERSION.SDK_INT >= 27) handler.postDelayed({ setTurnScreenOn(false) }, 3000)
        if (!askForAdminOnce()) askToKeepRunningOnce()
        if (loaded) Panel.reportDevice() // e.g. back from the device admin dialog
        if (loaded) {
            Panel.attach(sink)
            Panel.ready() // catch up with what happened while hidden
            sink(JSONObject().put("type", "visible").put("on", true).toString())
        }
    }

    /** The Home button while the panel is the home app. */
    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        if (intent.hasCategory(Intent.CATEGORY_HOME)) sink(JSONObject().put("type", "home").toString())
    }

    @Deprecated("Back must not leave the panel")
    override fun onBackPressed() {
    }

    override fun onDestroy() {
        Reports.event("activity destroyed (finishing=$isFinishing, config change=$isChangingConfigurations)")
        Panel.detach(sink)
        destroyPlugin()
        widgets.keys.toList().forEach(::destroyWidget)
        Panel.pluginSink = null
        Panel.toastSink = null
        web.destroy()
        super.onDestroy()
    }

    companion object {
        private const val REQUEST_CAMERA = 71
        private const val REQUEST_SCAN = 72
        private const val HOST = "panel.invalid"
        private val ACTION_ID = Regex("[A-Za-z0-9_-]{1,40}")

        fun bringToFront(context: Context) {
            context.startActivity(
                Intent(context, MainActivity::class.java)
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_REORDER_TO_FRONT),
            )
        }
    }
}
