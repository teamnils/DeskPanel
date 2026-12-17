package local.deskpanel

import android.app.ActivityManager
import android.content.Context
import android.os.Build
import android.provider.Settings
import android.util.Log
import org.json.JSONObject
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/**
 * Writes down why the app ended or misbehaved (crash stack traces, a process the system killed, a dying
 * WebView) and hands it to the PC as soon as it is reachable, where the agent keeps it in phone.log.
 * No USB cable or debug mode is needed to read what happened.
 *
 * Nothing here may ever throw: it runs inside crash handlers.
 */
object Reports {
    private const val TAG = "DeskPanel"
    private const val MAX_QUEUE_BYTES = 48_000
    private const val MAX_EVENT_BYTES = 6_000
    private const val PART = 1400

    private var dir: File? = null
    private var version = 0
    private val clock = SimpleDateFormat("HH:mm:ss", Locale.US)
    private val lock = Any()

    private fun file(name: String): File? = dir?.let { File(it, name) }

    /** Called first thing in the process (see App). Installs the crash handler and reports an unclean end of the last run. */
    fun init(context: Context) {
        if (dir != null) return
        try {
            dir = File(context.filesDir, "reports").also { it.mkdirs() }
            @Suppress("DEPRECATION")
            version = context.packageManager.getPackageInfo(context.packageName, 0).versionCode
            checkLastRun(context)
            val previous = Thread.getDefaultUncaughtExceptionHandler()
            Thread.setDefaultUncaughtExceptionHandler { thread, error ->
                try {
                    crash(thread, error)
                } catch (ignored: Throwable) {
                }
                previous?.uncaughtException(thread, error)
            }
        } catch (e: Throwable) {
            Log.w(TAG, "reports unavailable", e)
        }
    }

    /** The marker file exists while the process runs; a clean stop removes it. Finding it means the last run was cut off. */
    private fun checkLastRun(context: Context) {
        val marker = file("running") ?: return
        val boot = bootCount(context)
        if (marker.exists()) {
            val info = marker.readText().lines()
            val lastBoot = info.getOrNull(1)?.toIntOrNull()
            val started = info.firstOrNull()?.toLongOrNull()
            val lastAlive = marker.lastModified()
            val crashed = file("crashed")?.exists() == true
            val why = when {
                crashed -> "after a crash (see the crash report)"
                lastBoot != null && boot != null && lastBoot != boot -> "the phone was restarted"
                else -> "the process was ended from outside (the system or EMUI killed the app, or it was swiped away or stopped in the settings)"
            }
            add(
                "restart",
                "previous run ended unclean: $why. Last sign of life ${clock.format(Date(lastAlive))}, " +
                    "${(System.currentTimeMillis() - lastAlive) / 1000}s before this start" +
                    (if (started != null) ", it had run for ${(lastAlive - started) / 1000}s" else "") + ". " +
                    "Events before the end:\n" + (file("events")?.takeIf { it.exists() }?.readText() ?: "(none)"),
            )
            file("crashed")?.delete()
            file("events")?.delete()
        }
        else file("events")?.delete()
        begin(context)
        event("process started, app $version, ${device(context)}")
    }

    /** The marker says "running"; written again if the app was ended on purpose and is started inside the same process. */
    fun begin(context: Context) {
        val marker = file("running") ?: return
        try {
            if (!marker.exists()) marker.writeText("${System.currentTimeMillis()}\n${bootCount(context) ?: -1}\n")
        } catch (ignored: Throwable) {
        }
    }

    private fun bootCount(context: Context): Int? = try {
        Settings.Global.getInt(context.contentResolver, "boot_count")
    } catch (e: Exception) {
        null
    }

    private fun device(context: Context): String {
        val memory = ActivityManager.MemoryInfo()
        (context.getSystemService(Context.ACTIVITY_SERVICE) as ActivityManager).getMemoryInfo(memory)
        return "${Build.MANUFACTURER} ${Build.MODEL}, Android ${Build.VERSION.RELEASE}, free ${memory.availMem / 1048576} of ${memory.totalMem / 1048576} MB"
    }

    /** Shows that the process is alive; the time of the last call is what an unclean end reports. */
    fun alive() {
        try {
            file("running")?.setLastModified(System.currentTimeMillis())
        } catch (ignored: Throwable) {
        }
    }

    /** The user or the app ended itself on purpose: the next start is nothing to report. */
    fun cleanStop(why: String) {
        try {
            file("running")?.delete()
            file("events")?.delete()
            Log.i(TAG, "clean stop: $why")
        } catch (ignored: Throwable) {
        }
    }

    /** A short note on what the app did lately; kept for the report after an unclean end. */
    fun event(text: String) {
        val target = file("events") ?: return
        try {
            synchronized(lock) {
                target.appendText("${clock.format(Date())} $text\n")
                if (target.length() > MAX_EVENT_BYTES) {
                    val lines = target.readLines()
                    target.writeText(lines.takeLast(lines.size / 2).joinToString("\n", postfix = "\n"))
                }
            }
        } catch (ignored: Throwable) {
        }
    }

    private fun crash(thread: Thread, error: Throwable) {
        file("crashed")?.writeText("1")
        val heap = Runtime.getRuntime().let { "${(it.totalMemory() - it.freeMemory()) / 1048576} of ${it.maxMemory() / 1048576} MB heap used" }
        add("crash", "thread ${thread.name}: ${Log.getStackTraceString(error)}\n$heap")
    }

    /** Queues a report for the PC. */
    fun add(kind: String, text: String) {
        val target = file("queue") ?: return
        try {
            synchronized(lock) {
                val line = JSONObject().put("kind", kind).put("at", System.currentTimeMillis()).put("text", text.take(6000)).toString()
                if (target.exists() && target.length() + line.length > MAX_QUEUE_BYTES) {
                    // Keep the newest: drop the older half.
                    val lines = target.readLines()
                    target.writeText(lines.takeLast(lines.size / 2).joinToString("\n", postfix = "\n"))
                }
                target.appendText(line + "\n")
            }
            Log.w(TAG, "report [$kind]: ${text.take(300)}")
        } catch (ignored: Throwable) {
        }
    }

    /**
     * Hands everything queued to the PC. The agent's message size is small, so long texts go in parts.
     * @param send false if the message could not be sent (no connection): the rest stays queued.
     */
    fun flush(send: (JSONObject) -> Boolean) {
        val source = file("queue") ?: return
        try {
            synchronized(lock) {
                if (!source.exists()) return
                val kept = ArrayList<String>()
                var failed = false
                for (line in source.readLines()) {
                    if (line.isBlank()) continue
                    if (failed) {
                        kept += line
                        continue
                    }
                    val report = JSONObject(line)
                    val text = report.optString("text")
                    val parts = maxOf(1, (text.length + PART - 1) / PART)
                    for (i in 0 until parts) {
                        val tag = if (parts > 1) "${report.optString("kind")} ${i + 1}/$parts" else report.optString("kind")
                        val message = JSONObject().put("type", "report").put("kind", tag)
                            .put("at", report.optLong("at")).put("text", text.substring(i * PART, minOf(text.length, (i + 1) * PART)))
                        if (!send(message)) {
                            failed = true
                            break
                        }
                    }
                    if (failed) kept += line
                }
                if (kept.isEmpty()) source.delete() else source.writeText(kept.joinToString("\n", postfix = "\n"))
            }
        } catch (e: Throwable) {
            Log.w(TAG, "could not send the reports", e)
        }
    }
}
