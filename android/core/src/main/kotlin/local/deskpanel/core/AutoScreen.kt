package local.deskpanel.core

/**
 * When the display should follow the PC connection. Only changes of the connection act, never the
 * display state itself, so the power button is never overruled.
 *
 * - connection established after the PC had been gone: wake the display
 * - connection lost for the whole grace period: turn the display off, once
 */
class AutoScreen {
    private var up = false
    private var everConnected = false
    /** The PC counts as gone: from the start, and after a loss that outlasted the grace period. */
    private var gone = true

    /** @return true if the display should be woken. A short interruption wakes nothing. */
    fun connected(): Boolean {
        val wake = gone
        up = true
        everConnected = true
        gone = false
        return wake
    }

    /** @return true if the grace timer should be started. */
    fun disconnected(): Boolean {
        up = false
        return everConnected && !gone
    }

    /** The grace period is over. @return true if the display should be turned off now. */
    fun graceOver(): Boolean {
        if (up || gone || !everConnected) return false
        gone = true
        return true
    }

    companion object {
        const val GRACE_MS = 10_000L
    }
}
