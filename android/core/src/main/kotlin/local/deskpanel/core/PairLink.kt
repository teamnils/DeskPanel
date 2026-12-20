package local.deskpanel.core

/**
 * What the PC's pairing QR code says: "deskpanel://pair?h=ip,ip&p=port&c=code". The code is the same six digits
 * the editor shows, valid for one pairing and a few minutes; the QR only saves typing.
 */
data class PairLink(val hosts: List<String>, val port: Int, val code: String) {
    companion object {
        private val shape = Regex("""deskpanel://pair\?h=([0-9.,]{7,127})&p=(\d{1,5})&c=(\d{6})""")

        /** @return null for anything else, above all for an address that is not on a private network. */
        fun parse(text: String): PairLink? {
            val (hosts, port, code) = shape.matchEntire(text.trim())?.destructured ?: return null
            val list = hosts.split(',')
            if (port.toInt() !in 1..65535 || list.size > 6 || !list.all(::isPrivateAddress)) return null
            return PairLink(list, port.toInt(), code)
        }

        private fun isPrivateAddress(host: String): Boolean {
            val parts = host.split('.').map { it.toIntOrNull() ?: return false }
            if (parts.size != 4 || parts.any { it !in 0..255 }) return false
            return parts[0] == 10 || (parts[0] == 172 && parts[1] in 16..31) || (parts[0] == 192 && parts[1] == 168)
        }
    }
}
