package local.deskpanel

import android.app.Application
import android.content.ComponentCallbacks2

/** Runs before anything else in the process: the crash and restart reports must be in place first. */
class App : Application() {
    override fun onCreate() {
        super.onCreate()
        Reports.init(this)
    }

    override fun onTrimMemory(level: Int) {
        super.onTrimMemory(level)
        // Only the serious levels (not "UI hidden"): they are what precedes the system ending the process.
        val serious = level == ComponentCallbacks2.TRIM_MEMORY_RUNNING_LOW || level == ComponentCallbacks2.TRIM_MEMORY_RUNNING_CRITICAL ||
            level >= ComponentCallbacks2.TRIM_MEMORY_MODERATE
        if (serious) Reports.event("system asks to free memory (level $level)")
    }
}
