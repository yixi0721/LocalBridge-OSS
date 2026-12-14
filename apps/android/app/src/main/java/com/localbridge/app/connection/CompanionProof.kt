package com.localbridge.app.connection

import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64
import java.util.UUID
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

internal object CompanionWire {
    const val capability = "companion-v1"
    val challenge: UUID = UUID.fromString("4b87b1fa-e14c-47e0-a6e5-31afcd8dd701")
    val response: UUID = UUID.fromString("4b87b1fa-e14c-47e0-a6e5-31afcd8dd702")

    fun service(text: String?): UUID? = text?.let {
        runCatching { UUID.fromString(it) }.getOrNull()?.takeIf { id -> id.toString() == it }
    }

    fun key(text: String?): ByteArray? = text?.takeIf { it.length == 44 }?.let {
        runCatching { Base64.getDecoder().decode(it) }.getOrNull()?.takeIf { bytes -> bytes.size == 32 }
    }

    fun tag(key: ByteArray, service: UUID, label: String, nonce: ByteArray, size: Int): ByteArray =
        Mac.getInstance("HmacSHA256").run {
            init(SecretKeySpec(key, "HmacSHA256"))
            update("LocalBridge companion/v1/$label:$service\u0000".toByteArray(Charsets.US_ASCII))
            doFinal(nonce).copyOf(size)
        }
}

internal class CompanionProof(private val service: UUID, private val key: ByteArray,
    private val nonce: ByteArray = ByteArray(8).also(SecureRandom()::nextBytes)) {
    fun challenge(): ByteArray = nonce + CompanionWire.tag(key, service, "challenge", nonce, 12)

    fun verified(response: ByteArray): Boolean =
        MessageDigest.isEqual(response, CompanionWire.tag(key, service, "response", nonce, 16))
}

internal data class CompanionPair(val peerId: String, val association: String)

internal class CompanionPeer(val pair: CompanionPair, val channel: Channel) {
    // Guarded receipts must have been posted after both the current TLS session and
    // its capability/permissions reply are established.
    var readyAt = 0L
    @Volatile var supported: Boolean? = null
    var codeAllowed: Boolean? = null
    var codeGrant: String? = null
}

internal data class CompanionGrant(val associationId: Int, val pair: CompanionPair, val codeGrant: String)

internal data class CompanionSession(val peer: CompanionPeer, val codeGrant: String, val readyAt: Long)

internal enum class CompanionLink { Offline, Negotiating, Unsupported, PermissionDenied, Ready }

internal data class CompanionConnection(val selection: CompanionPair?, val link: CompanionLink, val current: CompanionSession?)

internal enum class VerificationCodeMode { Legacy, CompanionRequired }

internal sealed interface CompanionCodeAccess {
    data object Legacy : CompanionCodeAccess
    data class Guarded(val grant: CompanionGrant, val approvalId: String, val session: CompanionSession, val since: Long) :
        CompanionCodeAccess
}
