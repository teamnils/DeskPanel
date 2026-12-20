package local.deskpanel.core

import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNull

class PairLinkTest {
    @Test
    fun readsTheLinkThePcBuilds() {
        // The same text as the PC's test.
        assertEquals(
            PairLink(listOf("192.168.1.20", "10.0.0.5"), 8765, "042137"),
            PairLink.parse("deskpanel://pair?h=192.168.1.20,10.0.0.5&p=8765&c=042137"),
        )
    }

    @Test
    fun refusesEverythingElse() {
        for (text in listOf(
            "", "http://192.168.1.20", "deskpanel://pair?h=8.8.8.8&p=8765&c=123456", "deskpanel://pair?h=192.168.1.20,1.2.3.4&p=8765&c=123456",
            "deskpanel://pair?h=192.168.1.20&p=70000&c=123456", "deskpanel://pair?h=192.168.1.20&p=8765&c=12345",
            "deskpanel://pair?h=192.168.1&p=8765&c=123456", "deskpanel://pair?h=192.168.1.20&p=8765&c=123456&x=1",
        )) assertNull(PairLink.parse(text), text)
    }
}
