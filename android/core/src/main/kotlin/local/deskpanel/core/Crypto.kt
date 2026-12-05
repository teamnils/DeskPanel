package local.deskpanel.core

import java.math.BigInteger
import java.security.MessageDigest
import java.security.SecureRandom
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

private val random = SecureRandom()

fun randomBytes(count: Int): ByteArray = ByteArray(count).also { random.nextBytes(it) }

fun ByteArray.toHex(): String = joinToString("") { "%02x".format(it) }

fun sha256(vararg parts: ByteArray): ByteArray {
    val digest = MessageDigest.getInstance("SHA-256")
    parts.forEach { digest.update(it) }
    return digest.digest()
}

fun hmacSha256(key: ByteArray, message: ByteArray): ByteArray =
    Mac.getInstance("HmacSHA256").run {
        init(SecretKeySpec(key, "HmacSHA256"))
        doFinal(message)
    }

/** Mutual challenge-response for every connection; the token itself is never sent. */
object Auth {
    fun newNonce(): String = randomBytes(16).toHex()

    fun clientProof(token: String, nonce: String, cnonce: String) = mac(token, "client|$nonce|$cnonce")

    fun serverProof(token: String, nonce: String, cnonce: String) = mac(token, "server|$cnonce|$nonce")

    fun matches(expected: String, actual: String): Boolean =
        MessageDigest.isEqual(expected.toByteArray(), actual.toByteArray())

    private fun mac(token: String, message: String) =
        hmacSha256(token.toByteArray(), message.toByteArray()).toHex()
}

/**
 * The phone's half of SRP-6a (RFC 5054 2048-bit group, SHA-256), see Pairing.cs of the agent.
 * Both sides assert the same test vector.
 */
class SrpClient(secret: ByteArray = randomBytes(32)) {
    private val a = BigInteger(1, secret)
    val publicA: ByteArray = pad(G.modPow(a, N))

    private var m1 = ByteArray(0)
    var sessionKey = ByteArray(0)
        private set

    /** @return the proof that we know the code. */
    fun prove(code: String, salt: ByteArray, publicB: ByteArray): ByteArray {
        require(publicB.size == WIDTH) { "invalid pairing challenge" }
        val b = BigInteger(1, publicB)
        val u = BigInteger(1, sha256(publicA, publicB))
        require(b.mod(N).signum() != 0 && u.signum() != 0) { "invalid pairing challenge" }
        val x = BigInteger(1, sha256(salt, sha256("deskpanel:$code".toByteArray())))
        val basis = b.subtract(K.multiply(G.modPow(x, N))).mod(N)
        sessionKey = sha256(pad(basis.modPow(a.add(u.multiply(x)), N)))
        m1 = sha256("client".toByteArray(), publicA, publicB, sessionKey)
        return m1
    }

    /** The agent has to prove that it knows the code too. */
    fun confirm(m2: ByteArray): Boolean =
        MessageDigest.isEqual(sha256("server".toByteArray(), publicA, m1, sessionKey), m2)

    /** AES-256-GCM; data is the ciphertext followed by the tag. */
    fun decrypt(iv: ByteArray, data: ByteArray): ByteArray {
        val key = hmacSha256(sessionKey, "deskpanel-pairing-key".toByteArray())
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, iv))
        return cipher.doFinal(data)
    }

    private companion object {
        const val WIDTH = 256
        val N = BigInteger(
            "AC6BDB41324A9A9BF166DE5E1389582FAF72B6651987EE07FC3192943DB56050A37329CBB4A099ED8193E0757767A13D" +
                "D52312AB4B03310DCD7F48A9DA04FD50E8083969EDB767B0CF6095179A163AB3661A05FBD5FAAAE82918A9962F0B93B8" +
                "55F97993EC975EEAA80D740ADBF4FF747359D041D5C33EA71D281E446B14773BCA97B43A23FB801676BD207A436C6481" +
                "F1D2B9078717461A5B9D32E688F87748544523B524B0D57D5EA77A2775D2ECFA032CFBDBF52FB3786160279004E57AE6" +
                "AF874E7303CE53299CCC041C7BC308D82A5698F3A8D0C38271AE35F8E9DBFBB694B5C803D89F7AE435DE236D525F5475" +
                "9B65E372FCD68EF20FA7111F9E4AFF73", 16,
        )
        val G: BigInteger = BigInteger.valueOf(2)
        val K = BigInteger(1, sha256(pad(N), pad(G)))

        /** Big endian, exactly WIDTH bytes (BigInteger may add a sign byte). */
        fun pad(value: BigInteger): ByteArray {
            val bytes = value.toByteArray()
            val out = ByteArray(WIDTH)
            val length = minOf(bytes.size, WIDTH)
            System.arraycopy(bytes, bytes.size - length, out, WIDTH - length, length)
            return out
        }
    }
}
