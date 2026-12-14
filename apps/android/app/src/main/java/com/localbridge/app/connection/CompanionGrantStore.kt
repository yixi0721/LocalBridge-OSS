package com.localbridge.app.connection

import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.content.Context
import android.util.AtomicFile
import java.io.File
import java.io.FileNotFoundException
import java.io.IOException
import java.nio.file.Files
import java.security.KeyStore
import java.util.UUID
import javax.crypto.KeyGenerator
import org.json.JSONObject

internal sealed interface CompanionEnrollment {
    data object Unused : CompanionEnrollment
    data object Disabled : CompanionEnrollment
    data object Unavailable : CompanionEnrollment
    data class Approved(val grant: CompanionGrant, val approvalId: String, val enabledSince: Long?) : CompanionEnrollment
}

internal data class CompanionAssociations(val all: Set<Int>, val bluetooth: Set<Int>)
internal enum class CompanionEnrollmentChange { Keep, Pause, EnableNotifications, Revoke }

internal fun companionEnrollmentChange(
    saved: CompanionEnrollment.Approved,
    connection: CompanionConnection,
    associations: CompanionAssociations?,
    bluetoothAllowed: Boolean?,
    notificationsAllowed: Boolean?,
    localApproval: Boolean?,
): CompanionEnrollmentChange = when {
    saved.grant.pair != connection.selection || bluetoothAllowed == false || localApproval == false ||
        (associations != null && saved.grant.associationId !in associations.bluetooth) ||
        connection.link == CompanionLink.PermissionDenied ||
        (connection.current != null && connection.current.codeGrant != saved.grant.codeGrant) ||
        (notificationsAllowed == false && saved.enabledSince != null) -> CompanionEnrollmentChange.Revoke
    associations == null || bluetoothAllowed == null || notificationsAllowed == null || localApproval == null ||
        connection.link == CompanionLink.Unsupported -> CompanionEnrollmentChange.Pause
    notificationsAllowed == true && saved.enabledSince == null -> CompanionEnrollmentChange.EnableNotifications
    else -> CompanionEnrollmentChange.Keep
}

internal interface CompanionApprovalKeys {
    fun create(id: String): Boolean
    fun query(id: String): Boolean?
    fun revoke(id: String): Boolean
}

internal object AndroidCompanionApprovalKeys : CompanionApprovalKeys {
    private fun alias(id: String) = "localbridge-companion-approval-$id"
    private fun keyStore() = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }

    override fun create(id: String): Boolean = runCatching {
        val algorithm = KeyProperties.KEY_ALGORITHM_HMAC_SHA256
        val spec = KeyGenParameterSpec.Builder(alias(id), KeyProperties.PURPOSE_SIGN).build()
        KeyGenerator.getInstance(algorithm, "AndroidKeyStore").apply { init(spec) }.generateKey()
        true
    }.getOrDefault(false)

    override fun query(id: String): Boolean? = runCatching {
        keyStore().getKey(alias(id), null) != null
    }.getOrNull()

    override fun revoke(id: String): Boolean = runCatching {
        val store = keyStore()
        store.deleteEntry(alias(id))
        store.getKey(alias(id), null) == null
    }.getOrDefault(false)
}

internal class CompanionGrantStore(
    file: File,
    private val keys: CompanionApprovalKeys = AndroidCompanionApprovalKeys,
    private val beforeWrite: () -> Unit = {},
) {
    private val managementId = "managed-" + LanWire.identity(file.name.toByteArray(Charsets.UTF_8))
    private val file = AtomicFile(file)
    @Volatile var enrollment: CompanionEnrollment = read()
        private set
    private val pendingKeys = mutableSetOf<String>()

    // Unlike a per-association grant, this marker survives revocation and loss of the grant file.
    fun isUnmanaged(): Boolean = enrollment == CompanionEnrollment.Unused &&
        keys.query(managementId) == false && enrollment == CompanionEnrollment.Unused

    @Synchronized
    fun persistManagement(): Boolean {
        if (enrollment == CompanionEnrollment.Unavailable) return false
        if (enrollment == CompanionEnrollment.Unused) enrollment = CompanionEnrollment.Disabled
        return when (keys.query(managementId)) {
            true -> true
            false -> keys.create(managementId) && keys.query(managementId) == true
            null -> false
        }
    }

    @Synchronized
    fun approve(grant: CompanionGrant, activatedAt: Long?, current: () -> Boolean): Boolean {
        if (enrollment != CompanionEnrollment.Disabled || keys.query(managementId) != true || !current()) return false
        val id = UUID.randomUUID().toString()
        if (!keys.create(id)) return false
        if (!current() || !write(approvedRecord(grant, id, activatedAt != null))) {
            if (!keys.revoke(id)) pendingKeys.add(id)
            return false
        }
        enrollment = CompanionEnrollment.Approved(grant, id, activatedAt)
        return true
    }

    // A failed atomic write may leave the previous grant readable after a process restart.
    // Retiring its independently held key makes that copy unusable even if it is restored.
    @Synchronized
    fun revoke(): CompanionEnrollment.Approved? {
        val old = enrollment as? CompanionEnrollment.Approved
        enrollment = CompanionEnrollment.Disabled
        if (old != null) {
            if (!keys.revoke(old.approvalId)) pendingKeys.add(old.approvalId)
            write(JSONObject())
        }
        return old
    }

    @Synchronized
    fun retryKeyCleanup(): Boolean {
        pendingKeys.removeAll { keys.revoke(it) }
        return pendingKeys.isEmpty()
    }

    @Synchronized
    fun retryLoad() {
        if (enrollment == CompanionEnrollment.Unavailable) enrollment = read()
    }

    fun keyPresent(saved: CompanionEnrollment.Approved): Boolean? = when (keys.query(managementId)) {
        true -> keys.query(saved.approvalId)
        false -> false
        null -> null
    }

    @Synchronized
    fun enableNotifications(expected: CompanionEnrollment.Approved, enabledAt: Long): Boolean {
        if (enrollment !== expected) return false
        if (!write(approvedRecord(expected.grant, expected.approvalId, true))) return false
        enrollment = expected.copy(enabledSince = enabledAt)
        return true
    }

    private fun approvedRecord(grant: CompanionGrant, approvalId: String, notifications: Boolean) =
        JSONObject().put("id", grant.associationId).put("peer", grant.pair.peerId)
            .put("pairing", grant.pair.association).put("permission", grant.codeGrant)
            .put("approval", approvalId).put("notifications", notifications)

    private fun read(): CompanionEnrollment {
        val bytes = try {
            file.readFully()
        } catch (_: FileNotFoundException) {
            val base = file.baseFile
            val absent = runCatching {
                Files.notExists(base.toPath()) && Files.notExists(File(base.path + ".bak").toPath())
            }.getOrDefault(false)
            return if (absent) CompanionEnrollment.Unused else CompanionEnrollment.Unavailable
        } catch (_: IOException) {
            return CompanionEnrollment.Unavailable
        } catch (_: SecurityException) {
            return CompanionEnrollment.Unavailable
        }
        return runCatching {
            val record = JSONObject(bytes.toString(Charsets.UTF_8))
            if (record.length() == 0) return CompanionEnrollment.Disabled
            val id = record.getInt("id")
            val peer = record.getString("peer")
            val pairing = record.getString("pairing")
            val codeGrant = record.getString("permission")
            val approvalId = record.getString("approval")
            require(id > 0 && LanWire.isId(peer) && LanWire.isId(pairing) && CompanionWire.service(codeGrant) != null &&
                CompanionWire.service(approvalId) != null)
            val since = if (record.getBoolean("notifications")) System.currentTimeMillis() else null
            CompanionEnrollment.Approved(CompanionGrant(id, CompanionPair(peer, pairing), codeGrant), approvalId, since)
        }.getOrDefault(CompanionEnrollment.Disabled)
    }

    private fun write(record: JSONObject): Boolean {
        val data = record.toString().toByteArray(Charsets.UTF_8)
        val stream = try {
            beforeWrite()
            file.startWrite()
        } catch (_: IOException) {
            return false
        } catch (_: SecurityException) {
            return false
        }
        return try {
            stream.write(data)
            stream.fd.sync()
            file.finishWrite(stream)
            // AtomicFile reports some rename failures through Log rather than an exception.
            file.readFully().contentEquals(data)
        } catch (_: IOException) {
            file.failWrite(stream)
            false
        } catch (_: SecurityException) {
            file.failWrite(stream)
            false
        }
    }

    companion object {
        fun file(context: Context, storageName: String) = File(context.noBackupFilesDir, "$storageName-companion-v1.json")
    }
}

/** Evaluated against current state on every protected notification and its eventual TLS write. */
internal fun companionCodeAccess(
    enrollment: CompanionEnrollment,
    current: CompanionSession?,
    associations: CompanionAssociations?,
    localApproval: Boolean?,
    postedAt: Long,
): CompanionCodeAccess? {
    val saved = enrollment as? CompanionEnrollment.Approved ?: return null
    val authorizedAt = saved.enabledSince ?: return null
    val grant = saved.grant
    if (localApproval != true || current == null || current.peer.pair != grant.pair || current.codeGrant != grant.codeGrant ||
        associations?.bluetooth?.contains(grant.associationId) != true) return null
    val since = maxOf(current.readyAt, authorizedAt)
    return if (postedAt > since) CompanionCodeAccess.Guarded(grant, saved.approvalId, current, since) else null
}
