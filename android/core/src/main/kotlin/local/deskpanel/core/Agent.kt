package local.deskpanel.core

import org.java_websocket.client.WebSocketClient
import org.java_websocket.handshake.ServerHandshake
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.URI
import java.util.Base64
import java.util.concurrent.CountDownLatch
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit

data class Address(val host: String, val port: Int)

/** Finds the agent by UDP broadcast. A false answer is harmless: login and pairing are mutual. */
object Discovery {
    const val PORT = 8766
    private const val REQUEST = "DESKPANEL_DISCOVER_V1"

    fun find(target: String = "255.255.255.255", port: Int = PORT, timeoutMs: Int = 1500): Address? = try {
        DatagramSocket().use { socket ->
            socket.broadcast = true
            socket.soTimeout = timeoutMs
            val request = REQUEST.toByteArray(Charsets.US_ASCII)
            socket.send(DatagramPacket(request, request.size, InetAddress.getByName(target), port))
            val reply = DatagramPacket(ByteArray(512), 512)
            socket.receive(reply)
            val json = JSONObject(String(reply.data, 0, reply.length, Charsets.UTF_8))
            if (json.optString("app") != "DeskPanel") null
            else Address(reply.address.hostAddress!!, json.getInt("port"))
        }
    } catch (e: Exception) {
        null
    }
}

/** A socket whose messages are queued, for the strictly ordered handshakes. */
private open class QueuedSocket(address: Address) : WebSocketClient(URI("ws://${address.host}:${address.port}/ws")) {
    private val closedMarker = "\u0000closed"
    val queue = LinkedBlockingQueue<String>()
    val closed = CountDownLatch(1)
    @Volatile var closeCode = 0

    /** Set once the handshake is done; later messages go here instead of the queue. */
    @Volatile var sink: ((String) -> Unit)? = null

    override fun onOpen(handshake: ServerHandshake) {}
    override fun onMessage(message: String) {
        val target = sink
        if (target != null) target(message) else queue.put(message)
    }

    override fun onClose(code: Int, reason: String?, remote: Boolean) {
        closeCode = code
        queue.put(closedMarker)
        closed.countDown()
    }

    override fun onError(e: Exception) {}

    fun next(timeoutMs: Long = 5000): JSONObject? {
        val message = queue.poll(timeoutMs, TimeUnit.MILLISECONDS) ?: return null
        return if (message == closedMarker) null else JSONObject(message)
    }
}

/**
 * Keeps one authenticated connection to the agent, reconnecting with backoff.
 * Callbacks arrive on background threads.
 */
class AgentClient(
    private val settings: () -> Target?,
    private val listener: Listener,
    private val discover: () -> Address? = { Discovery.find() },
) {
    /** host may be empty: then the agent is searched on the LAN. */
    data class Target(val host: String, val port: Int, val token: String)

    interface Listener {
        /** "connecting", "online" or "offline" */
        fun onState(state: String)
        fun onMessage(json: JSONObject)
        /** The agent refused the token: pairing is needed again. */
        fun onUnauthorized() {}
    }

    private val lock = Object()
    @Volatile private var running = false
    @Volatile private var socket: QueuedSocket? = null
    @Volatile private var online = false
    private var thread: Thread? = null
    private var wake = false

    fun start() {
        if (running) return
        running = true
        thread = Thread(::loop, "agent").also { it.isDaemon = true; it.start() }
    }

    fun stop() {
        running = false
        reconnect()
        thread?.join(3000)
        thread = null
    }

    /** Drops the current connection and connects again right away (new settings, screen on). */
    fun reconnect() {
        socket?.close()
        synchronized(lock) {
            wake = true
            lock.notifyAll()
        }
    }

    /** Retries at once if offline; leaves a working connection alone. */
    fun poke() {
        if (!online) reconnect()
    }

    /** @return false if there is no authenticated connection. */
    fun send(json: JSONObject): Boolean {
        val current = socket
        if (!online || current == null) return false
        return try {
            current.send(json.toString())
            true
        } catch (e: Exception) {
            false
        }
    }

    private fun loop() {
        var delay = 1000L
        var first = true
        while (running) {
            synchronized(lock) { wake = false }
            val target = settings()
            if (target == null) {
                listener.onState("offline")
            } else {
                if (first) listener.onState("connecting")
                if (session(target)) delay = 1000L
                if (running) listener.onState("offline")
            }
            first = false
            synchronized(lock) {
                if (running && !wake) lock.wait(delay)
                // At most 10 s, so that a started PC is found (and the display woken) quickly; one try, no polling loop.
                delay = if (wake) 1000L else minOf(delay * 2, 10_000L)
            }
        }
    }

    /** @return true if the connection got as far as being authenticated. */
    private fun session(target: Target): Boolean {
        val address = if (target.host.isNotEmpty()) Address(target.host, target.port) else discover() ?: return false
        var current: QueuedSocket? = null
        return try {
            val ws = QueuedSocket(address)
            current = ws
            // Ping, so that a PC that vanished without closing is noticed. Not shorter: the phone's
            // Wi-Fi power saving delays answers, which looked like a lost PC.
            ws.connectionLostTimeout = 15
            socket = ws
            if (!ws.connectBlocking(4, TimeUnit.SECONDS)) return false
            if (!authenticate(ws, target.token)) return false
            online = true
            listener.onState("online")
            // Deliver what arrived during the switch, then go direct.
            ws.sink = { message -> deliver(message) }
            while (true) {
                val queued = ws.queue.poll() ?: break
                if (queued.startsWith("{")) deliver(queued)
            }
            ws.closed.await()
            true
        } catch (e: Exception) {
            false
        } finally {
            online = false
            socket = null
            current?.close()
        }
    }

    private fun deliver(message: String) {
        try {
            listener.onMessage(JSONObject(message))
        } catch (e: org.json.JSONException) {
            // not a message of ours
        }
    }

    private fun authenticate(ws: QueuedSocket, token: String): Boolean {
        val hello = ws.next() ?: return false
        val nonce = hello.optString("nonce")
        val cnonce = Auth.newNonce()
        ws.send(
            JSONObject().put("type", "auth").put("cnonce", cnonce)
                .put("proof", Auth.clientProof(token, nonce, cnonce)).toString(),
        )
        val answer = ws.next()
        if (answer == null) {
            if (ws.closeCode == 4001) listener.onUnauthorized()
            return false
        }
        // Without this check anything on the LAN could pose as the PC.
        return answer.optString("type") == "auth_ok" &&
            Auth.matches(Auth.serverProof(token, nonce, cnonce), answer.optString("proof"))
    }
}

/** Exchanges the 6-digit code from the editor for the token. Blocking. */
object Pairing {
    sealed class Result {
        data class Ok(val token: String, val chefUrl: String, val chefToken: String) : Result()
        /** "unreachable", "closed", "no_pin", "wrong_code" or "bad_server" */
        data class Failed(val reason: String) : Result()
    }

    fun pair(address: Address, code: String): Result {
        val ws = QueuedSocket(address)
        try {
            if (!ws.connectBlocking(4, TimeUnit.SECONDS)) return Result.Failed("unreachable")
            ws.next() ?: return Result.Failed("unreachable")
            val srp = SrpClient()
            ws.send(JSONObject().put("type", "pair_start").put("a", encode(srp.publicA)).toString())
            val challenge = ws.next(15_000) ?: return Result.Failed("unreachable")
            if (challenge.optString("type") == "pair_error") return Result.Failed(challenge.optString("error"))
            val m1 = srp.prove(code, decode(challenge.getString("salt")), decode(challenge.getString("b")))
            ws.send(JSONObject().put("type", "pair_proof").put("m1", encode(m1)).toString())
            val result = ws.next(15_000) ?: return Result.Failed("unreachable")
            if (result.optString("type") == "pair_error") return Result.Failed(result.optString("error"))
            if (!srp.confirm(decode(result.getString("m2")))) return Result.Failed("bad_server")
            val data = JSONObject(String(srp.decrypt(decode(result.getString("iv")), decode(result.getString("data"))), Charsets.UTF_8))
            return Result.Ok(data.getString("token"), data.optString("chefUrl"), data.optString("chefToken"))
        } catch (e: Exception) {
            return Result.Failed("unreachable")
        } finally {
            ws.close()
        }
    }

    private fun encode(bytes: ByteArray): String = Base64.getEncoder().encodeToString(bytes)
    private fun decode(text: String): ByteArray = Base64.getDecoder().decode(text)
}
