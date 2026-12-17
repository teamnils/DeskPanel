package local.deskpanel

import android.content.Context

/** Settings and the last config, in the app's private storage. */
class Store(context: Context) {
    private val prefs = context.getSharedPreferences("panel", Context.MODE_PRIVATE)

    private fun text(key: String) = prefs.getString(key, "") ?: ""
    private fun put(key: String, value: String) = prefs.edit().putString(key, value).apply()

    var agentHost: String
        get() = text("agentHost")
        set(value) = put("agentHost", value)
    var agentPort: Int
        get() = prefs.getInt("agentPort", 8765)
        set(value) = prefs.edit().putInt("agentPort", value).apply()
    var token: String
        get() = text("token")
        set(value) = put("token", value)

    /** The PC address that answered last (the one typed in the settings may be empty or outdated). */
    var lastHost: String
        get() = text("lastHost")
        set(value) = put("lastHost", value)
    var lastPort: Int
        get() = prefs.getInt("lastPort", 0)
        set(value) = prefs.edit().putInt("lastPort", value).apply()

    /** Names this installation to the PC, so that a reconnect replaces the old, possibly half dead connection. */
    val device: String
        get() = text("device").ifEmpty { java.util.UUID.randomUUID().toString().also { put("device", it) } }
    var chefUrl: String
        get() = text("chefUrl")
        set(value) = put("chefUrl", value)
    var chefToken: String
        get() = text("chefToken")
        set(value) = put("chefToken", value)

    /** "auto" (the phone's language), "de" or "en": chosen in the panel settings, used for the native texts. */
    var language: String
        get() = text("language").ifEmpty { "auto" }
        set(value) = put("language", value)

    /** The last non-empty PIN: the hidden exit must never end up without one. */
    var pin: String
        get() = text("pin")
        set(value) = put("pin", value)

    /** The last config from the agent, so that the panel and the PIN work while the PC is off. */
    var config: String
        get() = text("config")
        set(value) = put("config", value)

    /** Device admin is asked for once; later only from the settings. */
    var askedAdmin: Boolean
        get() = prefs.getBoolean("askedAdmin", false)
        set(value) = prefs.edit().putBoolean("askedAdmin", value).apply()

    /** The "keep running" question of Android is asked once. */
    var askedBattery: Boolean
        get() = prefs.getBoolean("askedBattery", false)
        set(value) = prefs.edit().putBoolean("askedBattery", value).apply()

    var keepScreenOn: Boolean
        get() = prefs.getBoolean("keepScreenOn", false)
        set(value) = prefs.edit().putBoolean("keepScreenOn", value).apply()
}
