package local.deskpanel.core

import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.Inet4Address
import java.net.Inet6Address
import java.net.InetAddress
import java.net.Proxy
import java.net.URL

/** Reads panel.json from the optional status server. */
object Chef {
    private const val MAX_BYTES = 512 * 1024

    /**
     * Plain HTTP carries the token unencrypted, so it is only used inside a private network.
     * For http the returned URL names the checked address itself: a second DNS lookup cannot
     * point somewhere else.
     *
     * @return what may be requested, or null.
     */
    fun target(url: String, resolve: (String) -> Array<InetAddress> = { InetAddress.getAllByName(it) }): URL? = try {
        val parsed = URL(url)
        when (parsed.protocol.lowercase()) {
            "https" -> parsed
            "http" -> {
                val addresses = if (parsed.host.isEmpty()) emptyArray() else resolve(parsed.host.removeSurrounding("[", "]"))
                if (addresses.isEmpty() || !addresses.all(::isPrivate)) null
                else {
                    val address = addresses.firstOrNull { it is Inet4Address } ?: addresses[0]
                    val host = address.hostAddress!!.substringBefore('%')
                    URL("http", if (address is Inet6Address) "[$host]" else host, parsed.port, parsed.file)
                }
            }
            else -> null
        }
    } catch (e: Exception) {
        null
    }

    /** RFC 1918, IPv6 unique local addresses and this device itself. */
    fun isPrivate(address: InetAddress): Boolean = address.isLoopbackAddress || when (address) {
        is Inet4Address -> address.isSiteLocalAddress
        is Inet6Address -> address.address[0].toInt() and 0xfe == 0xfc
        else -> false
    }

    /** @return the document, or null if it could not be read. */
    fun fetch(url: String, token: String): JSONObject? {
        var connection: HttpURLConnection? = null
        return try {
            val target = target(url) ?: return null
            // No proxy for plain http: it would see the token.
            val opened = if (target.protocol.equals("http", true)) target.openConnection(Proxy.NO_PROXY) else target.openConnection()
            connection = opened as HttpURLConnection
            connection.connectTimeout = 5000
            connection.readTimeout = 5000
            // The token header must not travel on to wherever a redirect points.
            connection.instanceFollowRedirects = false
            connection.setRequestProperty("X-Panel-Token", token)
            if (connection.responseCode != 200) return null
            val bytes = connection.inputStream.use { input ->
                val out = java.io.ByteArrayOutputStream()
                val buffer = ByteArray(8192)
                while (out.size() <= MAX_BYTES) {
                    val read = input.read(buffer)
                    if (read < 0) break
                    out.write(buffer, 0, read)
                }
                out.toByteArray()
            }
            if (bytes.size > MAX_BYTES) null else JSONObject(String(bytes, Charsets.UTF_8))
        } catch (e: Exception) {
            null
        } finally {
            connection?.disconnect()
        }
    }
}
