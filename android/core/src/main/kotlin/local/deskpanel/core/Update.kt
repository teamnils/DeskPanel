package local.deskpanel.core

import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.util.Base64

/** Puts the app update together that the agent sends in pieces. Order, size and hash are checked. */
class UpdateDownload(info: JSONObject) {
    private val size = info.getInt("size")
    private val chunks = info.getInt("chunks")
    private val hash = info.getString("sha256")
    private val received = ByteArrayOutputStream()
    private var next = 0

    init {
        require(size in 1..MAX_BYTES && chunks in 1..size) { "unusable update" }
    }

    /** @return the finished file after the last piece, otherwise null. Throws if something is off. */
    fun add(chunk: JSONObject): ByteArray? {
        require(chunk.getInt("index") == next && next < chunks) { "unexpected piece" }
        val data = Base64.getDecoder().decode(chunk.getString("data"))
        require(received.size() + data.size <= size) { "too much data" }
        received.write(data)
        if (++next < chunks) return null
        val file = received.toByteArray()
        require(file.size == size && sha256(file).toHex() == hash) { "damaged download" }
        return file
    }

    private companion object {
        const val MAX_BYTES = 20_000_000
    }
}
