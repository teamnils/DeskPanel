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
    @Volatile var closeText = ""
    @Volatile var closedByPeer = false

    /** When anything last arrived: the heartbeat of a connection that may be half dead. */
    @Volatile var lastReceived = System.nanoTime()

    /** Set once the handshake is done; later messages go here instead of the queue. */
    @Volatile var sink: ((String) -> Unit)? = null

    override fun onOpen(handshake: ServerHandshake) {}
    override fun onMessage(message: String) {
        lastReceived = System.nanoTime()
        val target = sink
        if (target != null) target(message) else queue.put(message)
    }

    override fun onClose(code: Int, reason: String?, remote: Boolean) {
        closeCode = code
        closeText = reason.orEmpty()
        closedByPeer = remote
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
 * Keeps one authenticated connection to the agent. Callbacks arrive on background threads.
 *
 * Getting back quickly is the point: short timeouts, a capped backoff of a few seconds, the address that
 * worked last tried first, and a heartbeat that notices a PC which vanished without closing the socket.
 */
class AgentClient(
    private val settings: () -> Target?,
    private val listener: Listener,
    private val discover: () -> Address? = { Discovery.find(timeoutMs = 800) },
    private val tuning: Tuning = Tuning(),
    /** True while the heartbeat should run (screen on); with the screen off the phone sleeps and must not be woken for it. */
    private val fast: () -> Boolean = { true },
) {
    /**
     * @param host may be empty: then the last address that worked is used, or the agent is searched on the LAN.
     * @param last the address that worked the last time (the app keeps it), or null.
     * @param device an id of this installation, so the agent can replace this phone's old connection.
     * @param preferred a better way tried first and briefly: the gateway, which on the PC's own hotspot is the PC.
     * Nothing is remembered about it, and a stranger there just fails the login.
     * @param usb the phone's own address: with a cable and "adb reverse" the PC answers there. Tried first;
     * without it the connection is refused at once and everything goes on as before.
     */
    data class Target(
        val host: String, val port: Int, val token: String, val last: Address? = null, val device: String = "",
        val preferred: Address? = null,
        val usb: Address? = null,
    )

    data class Tuning(
        val connectMs: Long = 2500,
        val preferredMs: Long = 500,
        val stepMs: Long = 2500,
        val firstDelayMs: Long = 300,
        val minDelayMs: Long = 500,
        val maxDelayMs: Long = 3000,
        val pingMs: Long = 1000,
        val deadMs: Long = 3500,
    )

    interface Listener {
        /** "connecting", "online" or "offline"; only changes are reported. */
        fun onState(state: String)
        fun onMessage(json: JSONObject)
        /** The agent refused the token: pairing is needed again. */
        fun onUnauthorized() {}
        /** This address answered and proved itself: worth trying first next time. */
        fun onAddress(address: Address) {}
        /** Something unexpected inside the client or in [onMessage]; the connection carries on. */
        fun onFault(where: String, error: Throwable) {}
        /** An established connection ended, and why. */
        fun onLost(reason: String) {}
    }

    private val lock = Object()
    @Volatile private var running = false
    @Volatile private var socket: QueuedSocket? = null
    @Volatile private var online = false
    private var thread: Thread? = null
    private var wake = false
    /** Why the running connection has to be given up, set by [reconnect]. */
    @Volatile private var drop: String? = null
    private var reported = ""

    fun start() {
        if (running) return
        running = true
        thread = Thread(::loop, "agent").also { it.isDaemon = true; it.start() }
    }

    fun stop() {
        running = false
        reconnect("the app stops the link")
        thread?.join(3000)
        thread = null
    }

    /** Drops the current connection and connects again right away (new settings, screen on). */
    fun reconnect(why: String = "new settings") {
        drop = why
        socket?.close()
        synchronized(lock) {
            wake = true
            lock.notifyAll()
        }
    }

    /** Retries at once if offline; leaves a working connection alone. */
    fun poke() {
        if (!online) reconnect("retry asked for")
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

    private fun state(value: String) {
        if (value == reported) return
        reported = value
        listener.onState(value)
    }

    private fun loop() {
        var delay = tuning.minDelayMs
        var failures = 0
        while (running) {
            synchronized(lock) { wake = false }
            drop = null
            var afterLoss = false
            // This thread is the only way back to the PC: nothing may end it.
            try {
                val target = settings()
                if (target == null) {
                    state("offline")
                } else {
                    state(if (reported.isEmpty()) "connecting" else reported)
                    if (session(target, failures)) {
                        failures = 0
                        afterLoss = true
                        delay = tuning.firstDelayMs
                    } else failures++
                    if (running) state("offline")
                }
            } catch (e: Throwable) {
                failures++
                try { listener.onFault("connection", e) } catch (ignored: Throwable) {}
            }
            synchronized(lock) {
                if (running && !wake) lock.wait(delay)
                // Short and capped, so that a PC that is back is found within seconds. One try per round, no polling loop.
                delay = if (wake) tuning.minDelayMs else if (afterLoss) tuning.minDelayMs else minOf(delay * 2, tuning.maxDelayMs)
            }
        }
    }

    /**
     * Where to connect: what the user entered first. If that keeps failing the PC may have a new address
     * (router change), so every other try the LAN is asked, and the address that worked last is the fallback.
     */
    private fun address(target: Target, failures: Int): Address? {
        val configured = if (target.host.isNotEmpty()) Address(target.host, target.port) else null
        val remembered = target.last
        if (failures >= 2 && failures % 2 == 0) discover()?.let { return it }
        if (configured != null) return if (failures >= 3 && remembered != null && failures % 2 == 1) remembered else configured
        return remembered ?: discover()
    }

    /** @return true if a connection got as far as being authenticated. */
    private fun session(target: Target, failures: Int): Boolean {
        val usb = target.usb
        if (usb != null && attempt(target, usb, tuning.preferredMs, chosen = false)) return true
        val preferred = target.preferred
        if (preferred != null && attempt(target, preferred, tuning.preferredMs, chosen = false)) return true
        val address = address(target, failures) ?: return false
        return attempt(target, address, tuning.connectMs, chosen = true)
    }

    /** @param chosen an address the user or discovery named: worth remembering, and its refusal counts. */
    private fun attempt(target: Target, address: Address, connectMs: Long, chosen: Boolean): Boolean {
        var current: QueuedSocket? = null
        var authenticated = false
        try {
            val ws = QueuedSocket(address)
            current = ws
            // The library's own ping stays as the slow check; the quick one is ours (see watch).
            ws.connectionLostTimeout = 15
            socket = ws
            if (!ws.connectBlocking(connectMs, TimeUnit.MILLISECONDS)) return false
            if (!authenticate(ws, target, chosen)) return false
            authenticated = true
            online = true
            if (chosen) listener.onAddress(address)
            state("online")
            // Deliver what arrived during the switch, then go direct.
            ws.sink = { message -> deliver(message) }
            while (true) {
                val queued = ws.queue.poll() ?: break
                if (queued.startsWith("{")) deliver(queued)
            }
            val reason = watch(ws)
            listener.onLost(reason)
        } catch (e: Exception) {
            if (authenticated) listener.onLost("error: ${e.javaClass.simpleName} ${e.message.orEmpty()}".trim())
        } finally {
            online = false
            socket = null
            current?.close()
        }
        return authenticated
    }

    /** Waits until the connection ends and says why. While the screen is on, a silent connection is cut. */
    private fun watch(ws: QueuedSocket): String {
        var lastPing = 0L
        var wasFast = false
        while (!ws.closed.await(250, TimeUnit.MILLISECONDS)) {
            drop?.let { ws.close(); return it }
            val now = System.nanoTime()
            val quick = fast()
            if (quick && !wasFast) ws.lastReceived = now // it was not asked while the screen was off
            wasFast = quick
            if (!quick) continue
            if ((now - ws.lastReceived) / 1_000_000 > tuning.deadMs) {
                ws.close(4002, "silent")
                return "no answer from the PC for ${tuning.deadMs} ms"
            }
            if ((now - lastPing) / 1_000_000 >= tuning.pingMs) {
                lastPing = now
                try { ws.send("{\"type\":\"ping\"}") } catch (e: Exception) { ws.close(); return "sending failed: ${e.javaClass.simpleName}" }
            }
        }
        return drop ?: "closed by ${if (ws.closedByPeer) "the PC or the network" else "the phone"} (${ws.closeCode} ${ws.closeText})".replace(" )", ")")
    }

    private fun deliver(message: String) {
        try {
            val json = JSONObject(message)
            // The PC saw the cable: connect again, which tries that way first.
            if (json.optString("type") == "usb") reconnect("a USB cable was plugged in") else listener.onMessage(json)
        } catch (e: org.json.JSONException) {
            // not a message of ours
        } catch (e: Exception) {
            // The reader thread must survive whatever a handler does with a message.
            try { listener.onFault("message", e) } catch (ignored: Exception) {}
        }
    }

    private fun authenticate(ws: QueuedSocket, target: Target, chosen: Boolean): Boolean {
        val hello = ws.next(tuning.stepMs) ?: return false
        val nonce = hello.optString("nonce")
        val cnonce = Auth.newNonce()
        val auth = JSONObject().put("type", "auth").put("cnonce", cnonce)
            .put("proof", Auth.clientProof(target.token, nonce, cnonce))
        if (target.device.isNotEmpty()) auth.put("device", target.device)
        ws.send(auth.toString())
        val answer = ws.next(tuning.stepMs)
        if (answer == null) {
            if (chosen && ws.closeCode == 4001) listener.onUnauthorized()
            return false
        }
        // Without this check anything on the LAN could pose as the PC.
        return answer.optString("type") == "auth_ok" &&
            Auth.matches(Auth.serverProof(target.token, nonce, cnonce), answer.optString("proof"))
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
