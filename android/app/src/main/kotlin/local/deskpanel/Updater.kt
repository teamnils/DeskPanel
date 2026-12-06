package local.deskpanel

import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.util.Log
import java.io.File

/**
 * Hands the downloaded APK to Android's installer. Android shows its normal dialog, and only
 * installs it over this app if it is signed with the same key; data and pairing stay.
 */
object Updater {
    /** @return what to tell the user. */
    fun install(context: Context, apk: ByteArray): String {
        val file = File(context.cacheDir, "update.apk")
        file.writeBytes(apk)
        @Suppress("DEPRECATION")
        val info = context.packageManager.getPackageArchiveInfo(file.path, 0)
        file.delete()
        @Suppress("DEPRECATION")
        val current = context.packageManager.getPackageInfo(context.packageName, 0).versionCode
        @Suppress("DEPRECATION")
        val offered = info?.versionCode ?: 0
        if (info?.packageName != context.packageName) return Texts.get(context, R.string.update_not_deskpanel)
        if (offered <= current) return Texts.get(context, R.string.update_current)

        // Android 8+: "install unknown apps" is a per-app switch. Without it the installer fails without a word.
        if (!context.packageManager.canRequestPackageInstalls()) {
            val settings = Intent(android.provider.Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, android.net.Uri.parse("package:${context.packageName}"))
            runCatching { context.startActivity(settings.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) }
            return Texts.get(context, R.string.update_allow_install)
        }
        val installer = context.packageManager.packageInstaller
        val params = PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL)
        params.setAppPackageName(context.packageName)
        val id = installer.createSession(params)
        installer.openSession(id).use { session ->
            session.openWrite("base.apk", 0, apk.size.toLong()).use { out ->
                out.write(apk)
                session.fsync(out)
            }
            val status = PendingIntent.getBroadcast(
                context, id, Intent(context, InstallStatusReceiver::class.java), PendingIntent.FLAG_UPDATE_CURRENT,
            )
            session.commit(status.intentSender)
        }
        return Texts.get(context, R.string.update_confirm)
    }
}

class InstallStatusReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        when (val status = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE)) {
            PackageInstaller.STATUS_PENDING_USER_ACTION -> {
                @Suppress("DEPRECATION")
                val confirm = intent.getParcelableExtra<Intent>(Intent.EXTRA_INTENT) ?: return
                context.startActivity(confirm.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
            }
            PackageInstaller.STATUS_SUCCESS -> Log.i("DeskPanel", "update installed")
            else -> {
                val detail = intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE)
                Log.w("DeskPanel", "update failed: $status $detail")
                Panel.installFailed(detail)
            }
        }
    }
}
