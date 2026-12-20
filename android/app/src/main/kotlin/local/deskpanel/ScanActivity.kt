@file:Suppress("DEPRECATION") // the old camera API: a few lines, and it is all a QR code needs

package local.deskpanel

import android.app.Activity
import android.content.Intent
import android.hardware.Camera
import android.os.Bundle
import android.view.Gravity
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.WindowManager
import android.widget.FrameLayout
import android.widget.TextView
import com.google.zxing.BinaryBitmap
import com.google.zxing.PlanarYUVLuminanceSource
import com.google.zxing.ReaderException
import com.google.zxing.common.HybridBinarizer
import com.google.zxing.qrcode.QRCodeReader
import local.deskpanel.core.PairLink

/** Shows the camera until it sees the PC's pairing code. Returns its text; nothing is stored or logged. */
class ScanActivity : Activity(), SurfaceHolder.Callback, Camera.PreviewCallback {
    companion object {
        const val EXTRA_TEXT = "text"
    }

    private var camera: Camera? = null
    private val reader = QRCodeReader()
    private lateinit var hint: TextView

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        val root = FrameLayout(this)
        val surface = SurfaceView(this)
        root.addView(surface)
        hint = TextView(this).apply {
            setText(R.string.scan_hint)
            textSize = 18f
            setTextColor(-1)
            setShadowLayer(6f, 0f, 0f, -0x1000000)
            gravity = Gravity.CENTER
            setPadding(24, 24, 24, 24)
        }
        root.addView(hint, FrameLayout.LayoutParams(-1, -2, Gravity.BOTTOM))
        root.setOnClickListener { finish() }
        setContentView(root)
        surface.holder.addCallback(this)
    }

    override fun surfaceCreated(holder: SurfaceHolder) {
        try {
            val id = (0 until Camera.getNumberOfCameras()).firstOrNull { info(it).facing == Camera.CameraInfo.CAMERA_FACING_BACK } ?: 0
            camera = Camera.open(id).apply {
                setDisplayOrientation((info(id).orientation - windowManager.defaultDisplay.rotation * 90 + 360) % 360)
                parameters = parameters.apply {
                    if (Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE in supportedFocusModes) focusMode = Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE
                }
                setPreviewDisplay(holder)
                setPreviewCallback(this@ScanActivity)
                startPreview()
            }
        } catch (e: Exception) {
            Reports.event("camera not available: ${e.javaClass.simpleName}")
            hint.setText(R.string.scan_no_camera)
        }
    }

    private fun info(id: Int) = Camera.CameraInfo().also { Camera.getCameraInfo(id, it) }

    override fun onPreviewFrame(data: ByteArray, source: Camera) {
        val size = source.parameters.previewSize
        val picture = PlanarYUVLuminanceSource(data, size.width, size.height, 0, 0, size.width, size.height, false)
        val text = try {
            reader.decode(BinaryBitmap(HybridBinarizer(picture))).text
        } catch (e: ReaderException) {
            return
        } finally {
            reader.reset()
        }
        // Some other QR code in the picture: keep looking.
        if (PairLink.parse(text) == null) return
        release()
        setResult(RESULT_OK, Intent().putExtra(EXTRA_TEXT, text))
        finish()
    }

    override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) {}
    override fun surfaceDestroyed(holder: SurfaceHolder) = release()

    override fun onPause() {
        super.onPause()
        release()
    }

    private fun release() {
        camera?.apply {
            setPreviewCallback(null)
            stopPreview()
            release()
        }
        camera = null
    }
}
