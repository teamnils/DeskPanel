package local.deskpanel

import android.app.admin.DeviceAdminReceiver

/** Device admin with a single policy (lock the screen), used to switch the display off. */
class PanelAdmin : DeviceAdminReceiver()
