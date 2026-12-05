package local.deskpanel

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

/** Starts the panel after booting and after an update. */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        when (intent.action) {
            Intent.ACTION_BOOT_COMPLETED, Intent.ACTION_MY_PACKAGE_REPLACED, "android.intent.action.QUICKBOOT_POWERON" -> {
                PanelService.start(context)
                MainActivity.bringToFront(context)
            }
        }
    }
}
