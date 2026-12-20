package local.deskpanel.core

import org.java_websocket.WebSocket
import org.java_websocket.handshake.ClientHandshake
import org.java_websocket.server.WebSocketServer
import org.json.JSONObject
import java.io.File
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread
import kotlin.test.AfterTest
import kotlin.test.Test
import kotlin.test.assertTrue

/** A stand-in for the PC agent: the same login as the real one, and it answers the heartbeat. */
private class FakeAgent(port: Int, private val token: String) : WebSocketServer(InetSocketAddress("127.0.0.1", port)) {
    private val nonces = ConcurrentHashMap<WebSocket, String>()
    val devices = CopyOnWriteArrayList<String>()
    val views = CopyOnWriteArrayList<String>()

    init {
        isReuseAddr = true
        connectionLostTimeout = 0
    }

    override fun onOpen(conn: WebSocket, handshake: ClientHandshake) {
        val nonce = Auth.newNonce()
        nonces[conn] = nonce
        conn.send(JSONObject().put("type", "hello").put("nonce", nonce).toString())
    }

    override fun onMessage(conn: WebSocket, message: String) {
        val json = JSONObject(message)
        when (json.optString("type")) {
            "auth" -> {
                val nonce = nonces[conn] ?: return
                val cnonce = json.getString("cnonce")
                if (!Auth.matches(Auth.clientProof(token, nonce, cnonce), json.getString("proof"))) {
                    conn.close(4001)
                    return
                }
                if (json.has("device")) devices += json.getString("device")
                conn.send(JSONObject().put("type", "auth_ok").put("proof", Auth.serverProof(token, nonce, cnonce)).toString())
                conn.send(JSONObject().put("type", "config").toString())
            }
            "ping" -> conn.send("{\"type\":\"pong\"}")
            "widgetsVisible" -> views += json.getJSONArray("widgets").join(",")
            "pluginPage" -> views += json.getString("page")
        }
    }

    override fun onClose(conn: WebSocket, code: Int, reason: String?, remote: Boolean) {
        nonces.remove(conn)
    }

    override fun onError(conn: WebSocket?, ex: Exception) {}
    override fun onStart() {}
}

/** Relays TCP. [blackhole] makes the connections that exist now go silent without closing them: a half open link. */
private class Proxy(private val target: Int) : AutoCloseable {
    private val server = ServerSocket(0, 50, InetAddress.getLoopbackAddress())
    val port get() = server.localPort
    private val connections = CopyOnWriteArrayList<Pair<Socket, Socket>>()
    private val dead = java.util.Collections.newSetFromMap(ConcurrentHashMap<Socket, Boolean>())

    init {
        thread(isDaemon = true) {
            while (!server.isClosed) {
                val a = try { server.accept() } catch (e: Exception) { break }
                val b = try { Socket("127.0.0.1", target) } catch (e: Exception) { a.close(); continue }
                connections += a to b
                pump(a, b)
                pump(b, a)
            }
        }
    }

    private fun pump(from: Socket, to: Socket) = thread(isDaemon = true) {
        val buffer = ByteArray(8192)
        try {
            while (true) {
                val read = from.getInputStream().read(buffer)
                if (read < 0) break
                if (from !in dead && to !in dead) to.getOutputStream().write(buffer, 0, read)
            }
        } catch (e: Exception) {
        } finally {
            if (from !in dead) {
                runCatching { from.close() }
                runCatching { to.close() }
            }
        }
    }

    fun blackhole() = connections.forEach { dead += it.first; dead += it.second }

    override fun close() {
        runCatching { server.close() }
        connections.forEach { runCatching { it.first.close() }; runCatching { it.second.close() } }
    }
}

class ReconnectTest {
    private val token = "test-token-0123456789"
    private val closeables = mutableListOf<() -> Unit>()
    private val results = mutableListOf<String>()

    @AfterTest
    fun cleanUp() {
        closeables.reversed().forEach { runCatching { it() } }
        File("build").mkdirs()
        File("build/reconnect-bench.txt").appendText(results.joinToString("\n", postfix = "\n"))
    }

    private fun freePort() = ServerSocket(0).use { it.localPort }

    private fun startAgent(port: Int): FakeAgent = FakeAgent(port, token).also {
        it.start()
        // start() returns before the socket is bound
        repeat(100) { _ ->
            if (runCatching { Socket("127.0.0.1", port).close() }.isSuccess) return@also
            Thread.sleep(20)
        }
    }

    /** Remembers when the client went online, so that the test can measure the time to be back. */
    private class Watch : AgentClient.Listener {
        val states = CopyOnWriteArrayList<String>()
        @Volatile var latch = CountDownLatch(1)
        override fun onState(state: String) {
            states += state
            if (state == "online") latch.countDown()
        }
        override fun onMessage(json: JSONObject) {}
        fun waitOnline(ms: Long) = latch.await(ms, TimeUnit.MILLISECONDS)
        fun rearm() { latch = CountDownLatch(1) }
    }

    private fun client(port: Int, watch: Watch): AgentClient {
        val client = AgentClient({ AgentClient.Target("127.0.0.1", port, token) }, watch, { null })
        closeables += { client.stop() }
        client.start()
        return client
    }

    @Test
    fun saysWhatIsOnTheScreenAgainAfterEveryReconnect() {
        val port = freePort()
        var agent = startAgent(port)
        closeables += { agent.stop(0) }
        val views = ViewState()
        views.widgets(listOf("plugin:spotify:now"))
        lateinit var client: AgentClient
        val watch = object : AgentClient.Listener {
            val online = java.util.concurrent.Semaphore(0)
            override fun onState(state: String) {
                if (state != "online") return
                views.resume().forEach { client.send(it) }
                online.release()
            }
            override fun onMessage(json: JSONObject) {}
        }
        client = AgentClient({ AgentClient.Target("127.0.0.1", port, token) }, watch, { null })
        closeables += { client.stop() }
        client.start()
        assertTrue(watch.online.tryAcquire(5, TimeUnit.SECONDS))
        Thread.sleep(300)
        assertTrue(agent.views.any { "plugin:spotify:now" in it }, "first connection: ${agent.views}")

        agent.stop(0)
        agent = startAgent(port)
        assertTrue(watch.online.tryAcquire(10, TimeUnit.SECONDS), "back")
        Thread.sleep(300)
        assertTrue(agent.views.any { "plugin:spotify:now" in it }, "after the reconnect: ${agent.views}")

        views.clear()
        assertTrue(views.resume().isEmpty())
    }

    private fun ms(from: Long) = (System.nanoTime() - from) / 1_000_000

    @Test
    fun comesBackQuicklyAfterTheAgentRestarts() {
        val port = freePort()
        var agent = startAgent(port)
        closeables += { agent.stop(0) }
        val watch = Watch()
        client(port, watch)
        assertTrue(watch.waitOnline(5000), "first connection")

        val times = mutableListOf<Long>()
        for (downSeconds in listOf(2, 5, 9)) {
            watch.rearm()
            agent.stop(0)
            Thread.sleep(downSeconds * 1000L)
            val up = System.nanoTime()
            agent = startAgent(port)
            assertTrue(watch.waitOnline(30_000), "back after ${downSeconds}s")
            times += ms(up)
        }
        results += "agent restart: time from the agent being up again to being online: ${times.joinToString(", ")} ms (down for 2, 5, 9 s)"
        // Within a backoff step of at most 3 s plus the connect itself.
        assertTrue(times.all { it < 4500 }, "restart reconnect times $times")
    }

    @Test
    fun noticesAHalfOpenConnectionAndReconnects() {
        val port = freePort()
        val agent = startAgent(port)
        closeables += { agent.stop(0) }
        val proxy = Proxy(port)
        closeables += { proxy.close() }
        val watch = Watch()
        client(proxy.port, watch)
        assertTrue(watch.waitOnline(5000), "first connection")
        Thread.sleep(1500) // the heartbeat is running and answered

        watch.rearm()
        val cut = System.nanoTime()
        proxy.blackhole() // the PC is gone for the phone, nobody tells it
        assertTrue(watch.waitOnline(60_000), "reconnect after a silent loss")
        val took = ms(cut)
        results += "half open connection: time from the cut to being online again: $took ms"
        assertTrue(took < 5000, "half open reconnect took $took ms")
    }

    @Test
    fun usesTheDiscoveredAddressWhenTheEnteredOneIsWrong() {
        val port = freePort()
        val agent = startAgent(port)
        closeables += { agent.stop(0) }
        val watch = Watch()
        val wrong = freePort()
        val client = AgentClient({ AgentClient.Target("127.0.0.1", wrong, token) }, watch, { Address("127.0.0.1", port) })
        closeables += { client.stop() }
        val start = System.nanoTime()
        client.start()
        assertTrue(watch.waitOnline(15_000), "found the agent through discovery")
        results += "wrong address entered, agent found by discovery: online after ${ms(start)} ms"
        assertTrue(ms(start) < 6000)
    }

    @Test
    fun triesTheRememberedAddressWithoutSearching() {
        val port = freePort()
        val agent = startAgent(port)
        closeables += { agent.stop(0) }
        val watch = Watch()
        var searched = false
        val client = AgentClient(
            { AgentClient.Target("", 8765, token, Address("127.0.0.1", port), "install-1") }, watch,
            { searched = true; null },
        )
        closeables += { client.stop() }
        val start = System.nanoTime()
        client.start()
        assertTrue(watch.waitOnline(5000))
        results += "no address entered, remembered one: online after ${ms(start)} ms, searched=$searched"
        assertTrue(!searched, "the LAN must not be searched when the last address works")
        assertTrue(agent.devices.contains("install-1"), "the installation id is sent")
    }

    @Test
    fun triesTheGatewayFirstAndFallsBackAndReturns() {
        val home = freePort()
        val hotspot = freePort()
        val homeAgent = startAgent(home)
        var hotspotAgent = startAgent(hotspot)
        closeables += { homeAgent.stop(0) }
        closeables += { hotspotAgent.stop(0) }
        var gateway: Address? = Address("127.0.0.1", hotspot)
        val remembered = CopyOnWriteArrayList<Int>()
        val lost = CopyOnWriteArrayList<String>()
        val online = java.util.concurrent.Semaphore(0)
        val listener = object : AgentClient.Listener {
            override fun onState(state: String) { if (state == "online") online.release() }
            override fun onMessage(json: JSONObject) {}
            override fun onAddress(address: Address) { remembered += address.port }
            override fun onLost(reason: String) { lost += reason }
        }
        val client = AgentClient({ AgentClient.Target("127.0.0.1", home, token, preferred = gateway) }, listener, { null })
        closeables += { client.stop() }
        client.start()
        assertTrue(online.tryAcquire(5, TimeUnit.SECONDS))
        assertTrue(remembered.isEmpty(), "the gateway is used and not remembered: $remembered")

        hotspotAgent.stop(0) // the hotspot drops
        val cut = System.nanoTime()
        assertTrue(online.tryAcquire(10, TimeUnit.SECONDS), "back over the stored address")
        results += "preferred way lost: online over the stored address after ${ms(cut)} ms"
        assertTrue(remembered.last() == home)
        assertTrue(lost.single().startsWith("closed by the PC"), "the reason: $lost")

        hotspotAgent = startAgent(hotspot)
        gateway = Address("127.0.0.1", hotspot)
        client.reconnect("the Wi-Fi network changed")
        assertTrue(online.tryAcquire(10, TimeUnit.SECONDS), "back on the preferred way")
        assertTrue(remembered.size == 1, "$remembered")
        assertTrue("the Wi-Fi network changed" in lost, "$lost")
    }

    @Test
    fun usesTheCableWhenThereIsOneAndWlanOtherwise() {
        val wlan = freePort()
        val cable = freePort() // nothing listens: no cable
        val wlanAgent = startAgent(wlan)
        closeables += { wlanAgent.stop(0) }
        val seen = CopyOnWriteArrayList<String>()
        val remembered = CopyOnWriteArrayList<Int>()
        val online = java.util.concurrent.Semaphore(0)
        val listener = object : AgentClient.Listener {
            override fun onState(state: String) { if (state == "online") online.release() }
            override fun onMessage(json: JSONObject) { seen += json.optString("type") }
            override fun onAddress(address: Address) { remembered += address.port }
        }
        val client = AgentClient({ AgentClient.Target("127.0.0.1", wlan, token, usb = Address("127.0.0.1", cable)) }, listener, { null })
        closeables += { client.stop() }
        val start = System.nanoTime()
        client.start()
        assertTrue(online.tryAcquire(5, TimeUnit.SECONDS), "without a cable the Wi-Fi way works")
        results += "no cable: online over Wi-Fi after ${ms(start)} ms"
        assertTrue(remembered.last() == wlan)

        val cableAgent = startAgent(cable) // plugged in
        closeables += { cableAgent.stop(0) }
        wlanAgent.broadcast("{\"type\":\"usb\"}")
        assertTrue(online.tryAcquire(10, TimeUnit.SECONDS), "changed over to the cable")
        assertTrue(cableAgent.connections.size == 1, "connected over the cable")
        assertTrue("usb" !in seen, "the notice is not passed on")
        assertTrue(remembered.size == 1, "the cable is not remembered as the PC's address: $remembered")

        val cut = System.nanoTime()
        cableAgent.stop(0) // unplugged
        assertTrue(online.tryAcquire(10, TimeUnit.SECONDS), "back on Wi-Fi")
        results += "cable pulled: online over Wi-Fi after ${ms(cut)} ms"
        assertTrue(remembered.last() == wlan)
    }

    @Test
    fun reportsOnlyChangesOfTheState() {
        val port = freePort()
        val watch = Watch()
        client(port, watch) // nothing listens: many failed tries
        Thread.sleep(2500)
        assertTrue(watch.states.count { it == "offline" } == 1, "offline once, not for every try: ${watch.states}")
    }
}
