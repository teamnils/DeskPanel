package local.deskpanel

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.os.IBinder

/** Keeps the process (and with it Panel) alive while the screen is off. */
class PanelService : Service() {
    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        val manager = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        manager.createNotificationChannel(NotificationChannel(CHANNEL, Texts.get(this, R.string.running), NotificationManager.IMPORTANCE_MIN))
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val notification = Notification.Builder(this, CHANNEL)
            .setContentTitle(Texts.get(this, R.string.running))
            .setSmallIcon(R.drawable.ic_status)
            .setContentIntent(open)
            .setOngoing(true)
            .build()
        startForeground(1, notification)
        Panel.start(this)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        // No intent: the system started this service again after it had ended the process. Without the
        // window the phone would show its launcher and the dock stays dark until somebody opens the app.
        if (intent == null) {
            Reports.event("service restarted by the system")
            MainActivity.bringToFront(this)
        }
        return START_STICKY
    }

    override fun onTaskRemoved(rootIntent: Intent?) {
        Reports.event("app removed from the recent apps")
        super.onTaskRemoved(rootIntent)
    }

    override fun onDestroy() {
        Reports.event("service destroyed")
        Panel.stop()
        super.onDestroy()
    }

    companion object {
        private const val CHANNEL = "panel"

        fun start(context: Context) {
            context.startForegroundService(Intent(context, PanelService::class.java))
        }

        fun stop(context: Context) {
            context.stopService(Intent(context, PanelService::class.java))
        }
    }
}
