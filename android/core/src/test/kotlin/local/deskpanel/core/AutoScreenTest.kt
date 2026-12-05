package local.deskpanel.core

import kotlin.test.Test
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class AutoScreenTest {
    @Test
    fun wakesOnConnectAndSleepsOnceAfterARealLoss() {
        val screen = AutoScreen()
        // PC off when the app starts: nothing was lost, so nothing is turned off.
        assertFalse(screen.disconnected())
        assertFalse(screen.graceOver())

        assertTrue(screen.connected(), "PC started")
        assertTrue(screen.disconnected())
        assertTrue(screen.graceOver(), "PC off for the grace period")
        // Further failed attempts do not turn the display off again after the user switched it on.
        assertFalse(screen.disconnected())
        assertFalse(screen.graceOver())
        assertTrue(screen.connected(), "PC back")
    }

    @Test
    fun aShortInterruptionDoesNothing() {
        val screen = AutoScreen()
        screen.connected()
        assertTrue(screen.disconnected())
        // Back before the timer fires: no wake (the user may have pressed power), and no switching off.
        assertFalse(screen.connected())
        assertFalse(screen.graceOver())
    }
}
