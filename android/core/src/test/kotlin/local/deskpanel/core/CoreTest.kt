package local.deskpanel.core

import com.sun.net.httpserver.HttpServer
import org.json.JSONObject
import java.net.InetSocketAddress
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFails
import kotlin.test.assertFalse
import kotlin.test.assertNotNull
import kotlin.test.assertNull
import kotlin.test.assertTrue

class CryptoTest {
    // The same inputs and numbers as PairingTests.cs on the PC: salt 0..15, a 1..32, b 200 downwards.
    @Test
    fun matchesTheSharedSrpVector() {
        val salt = ByteArray(16) { it.toByte() }
        val client = SrpClient(ByteArray(32) { (it + 1).toByte() })
        val b = java.util.Base64.getDecoder().decode(VECTOR_B)
        val m1 = client.prove("123456", salt, b)
        val m2 = hex("1a7e0af572a5618eed4c6d9068735210c9a50f70ecb8936b9076d439ecf8921f")

        assertEquals("1deb90a9791476498029d9d5ef6b16021584b8f369c29140f551e502481c236e", sha256(client.publicA).toHex())
        assertEquals("b5092c261167f728a8ae94666e304f4cf43cd8268f6f231f0419dbfe3b441303", sha256(b).toHex())
        assertEquals("4e8ee07771b04571ab162946fe24e471982aac473cf1cd1085f9d0bd9a614df8", m1.toHex())
        assertEquals("9a860aa7c1059eb121079573764c7a5cbdf40eada7debd2dd5c61194e3182e53", client.sessionKey.toHex())
        assertTrue(client.confirm(m2))
        assertFalse(client.confirm(ByteArray(32)))
    }

    private fun hex(text: String) = ByteArray(text.length / 2) { text.substring(it * 2, it * 2 + 2).toInt(16).toByte() }

    private companion object {
        // The agent's public value B for the inputs above.
        const val VECTOR_B =
            "OuJw/gAoZ9eYs+/UVvQ/uK2CEUTLsQOQTLTlBw1SSM8K7mmRz8J99KTA8BQkFMLeRv5ehb0XQ5Hqzqxod6DjIP2l/x26yX/Jnyd7" +
                "g3jywKlOSKy+dxcbyuDsH6aKXTmsnPn7jm7XTEaqgwgSbi0O/Mdi0/l/ZUmlnjXPXA3kKOeN37zyb6KFmtEeXwHVm0V/qT5H" +
                "JVYONRBPnFP8ZuDfUtY7lx3AMTtmRTTDmXIDQSqTXxwKWnMFl8cKo0kgURJjhxHF3iak9drBzSP6t2E3lCSpNwGHpkgqsZON" +
                "7IRTvt5lSPoErX6YlscRZGloda4qzEqj0nw/u52E0/0arXu/lw=="
    }
}

class UpdateTest {
    private fun piece(index: Int, data: ByteArray) =
        JSONObject().put("index", index).put("data", java.util.Base64.getEncoder().encodeToString(data))

    private fun info(file: ByteArray, chunks: Int) =
        JSONObject().put("size", file.size).put("chunks", chunks).put("sha256", sha256(file).toHex())

    @Test
    fun assemblesAndRefusesDamagedDownloads() {
        val file = ByteArray(10) { it.toByte() }
        val good = UpdateDownload(info(file, 2))
        assertNull(good.add(piece(0, file.copyOfRange(0, 6))))
        assertTrue(good.add(piece(1, file.copyOfRange(6, 10)))!!.contentEquals(file))
        assertFails { UpdateDownload(info(file, 2)).add(piece(1, file)) }
        assertFails { UpdateDownload(info(file, 1)).add(piece(0, ByteArray(10))) }
        assertFails { UpdateDownload(info(file, 1)).add(piece(0, ByteArray(11))) }
        assertFails { UpdateDownload(info(file, 1).put("size", 100_000_000)) }
    }
}

class ChefTest {
    private fun target(url: String, vararg resolved: String) =
        Chef.target(url) { resolved.map { java.net.InetAddress.getByName(it) }.toTypedArray() }?.toString()

    @Test
    fun plainHttpOnlyReachesPrivateAddresses() {
        for (private in listOf("10.0.0.2", "172.16.0.2", "172.31.255.2", "192.168.1.2", "127.0.0.1", "fd00::2"))
            assertNotNull(target("http://box/panel.json", private), private)
        for (public in listOf("8.8.8.8", "172.32.0.1", "100.64.0.1", "169.254.1.1", "2001:db8::1", "fe80::1"))
            assertNull(target("http://box/panel.json", public), public)
        // One public answer is enough to refuse; the request goes to the checked address.
        assertNull(target("http://box/panel.json", "192.168.1.2", "8.8.8.8"))
        assertEquals("http://192.168.1.2:8795/panel.json?a=1", target("http://user@box:8795/panel.json?a=1", "192.168.1.2"))
        assertNull(target("http://box/panel.json"))
        // https is not restricted, anything else is refused.
        assertEquals("https://example.org/panel.json", target("https://example.org/panel.json", "8.8.8.8"))
        assertNull(target("ftp://box/panel.json", "192.168.1.2"))
    }

    @Test
    fun sendsTheTokenAndRefusesRedirectsAndErrors() {
        val server = HttpServer.create(InetSocketAddress("127.0.0.1", 0), 0)
        val seen = LinkedBlockingQueue<String>()
        server.createContext("/ok") { x ->
            seen.put(x.requestHeaders.getFirst("X-Panel-Token") ?: "")
            val body = """{"weather":null}""".toByteArray()
            x.sendResponseHeaders(200, body.size.toLong())
            x.responseBody.use { it.write(body) }
        }
        server.createContext("/moved") { x ->
            x.responseHeaders.add("Location", "/ok")
            x.sendResponseHeaders(302, -1)
            x.close()
        }
        server.start()
        try {
            val base = "http://127.0.0.1:${server.address.port}"
            assertNotNull(Chef.fetch("$base/ok", "t1"))
            assertEquals("t1", seen.poll(2, TimeUnit.SECONDS))
            assertNull(Chef.fetch("$base/moved", "t1"))
            assertNull(Chef.fetch("$base/missing", "t1"))
            assertNull(Chef.fetch("not a url", "t1"))
            assertTrue(seen.isEmpty())
        } finally {
            server.stop(0)
        }
    }
}

/** Against a running agent (the PC's code), if the environment says where it is. */
class AgentTest {
    private val host = System.getenv("DESKPANEL_TEST_HOST")
    private val port = System.getenv("DESKPANEL_TEST_PORT")?.toIntOrNull()
    private val token = System.getenv("DESKPANEL_TEST_TOKEN")
    private val code = System.getenv("DESKPANEL_TEST_CODE")

    private class Recorder : AgentClient.Listener {
        val states = LinkedBlockingQueue<String>()
        val messages = LinkedBlockingQueue<JSONObject>()
        @Volatile var unauthorized = false
        override fun onState(state: String) = states.put(state)
        override fun onMessage(json: JSONObject) = messages.put(json)
        override fun onUnauthorized() { unauthorized = true }

        fun waitForState(wanted: String): Boolean {
            while (true) {
                val next = states.poll(8, TimeUnit.SECONDS) ?: return false
                if (next == wanted) return true
            }
        }

        fun waitForMessage(type: String): JSONObject? {
            while (true) {
                val next = messages.poll(8, TimeUnit.SECONDS) ?: return null
                if (next.optString("type") == type) return next
            }
        }
    }

    @Test
    fun logsInReceivesConfigPressesAndReconnects() {
        if (host == null || port == null || token == null) return println("skipped: no agent configured")
        val recorder = Recorder()
        val client = AgentClient({ AgentClient.Target(host, port, token) }, recorder)
        client.start()
        try {
            assertTrue(recorder.waitForState("online"), "not online")
            val config = assertNotNull(recorder.waitForMessage("config"))
            assertTrue(config.getJSONArray("pages").length() > 0)
            assertTrue(client.send(JSONObject().put("type", "press").put("id", "test").put("seq", 7)))
            val ack = assertNotNull(recorder.waitForMessage("ack"))
            assertEquals(7, ack.getInt("seq"))
            assertTrue(ack.getBoolean("ok"))
            client.send(JSONObject().put("type", "screen").put("on", true))
            assertNotNull(recorder.waitForMessage("stats"))
            client.reconnect()
            assertTrue(recorder.waitForState("offline"))
            assertTrue(recorder.waitForState("online"), "did not reconnect")
        } finally {
            client.stop()
        }
        assertFalse(client.send(JSONObject().put("type", "press")))
    }

    @Test
    fun aWrongTokenIsReported() {
        if (host == null || port == null) return println("skipped: no agent configured")
        val recorder = Recorder()
        val client = AgentClient({ AgentClient.Target(host, port, "wrong".repeat(10)) }, recorder)
        client.start()
        try {
            assertTrue(recorder.waitForState("offline"))
            assertTrue(recorder.unauthorized)
        } finally {
            client.stop()
        }
    }

    @Test
    fun pairsWithTheCodeFromTheEditor() {
        if (host == null || port == null || code == null || token == null) return println("skipped: no pairing code")
        val wrong = if (code == "000000") "000001" else "000000"
        assertEquals(Pairing.Result.Failed("wrong_code"), Pairing.pair(Address(host, port), wrong))
        val result = Pairing.pair(Address(host, port), code)
        assertTrue(result is Pairing.Result.Ok, "pairing failed: $result")
        assertEquals(token, result.token)
        assertEquals(Pairing.Result.Failed("closed"), Pairing.pair(Address(host, port), code))
    }
}
