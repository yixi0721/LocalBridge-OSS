package com.localbridge.app.connection

import android.Manifest
import android.companion.CompanionDeviceManager
import android.content.Context
import android.content.pm.PackageManager
import android.util.AtomicFile
import java.io.File
import java.io.IOException
import java.util.UUID

internal fun verifyCompanionInterop(
    context: Context,
    bridge: LanBridge,
    restart: () -> LanBridge,
    windows: String,
    fixture: File,
    main: (Runnable) -> Unit,
    waitFor: (() -> Boolean) -> Unit,
    step: (String) -> Unit,
): String {
    val preview = checkNotNull(bridge.companion)
    val system = checkNotNull(context.getSystemService(CompanionDeviceManager::class.java))
    fun systemUnchanged(): Boolean = system.myAssociations.isEmpty() &&
        !VerificationCodeAccess.isGranted(context) &&
        context.checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED
    check(systemUnchanged())
    step("Windows offer for uniquely selected paired phone")
    val permissions = bridge.snapshot.devices.single { it.id == windows }.permissions
    check(bridge.setPermissions(windows, permissions.copy(codes = true)))
    waitFor { preview.state.value.phase == CompanionPhase.PermissionNeeded }
    check(preview.state.value.peerId == windows && preview.state.value.supported == true && systemUnchanged())
    val pair = checkNotNull(bridge.companionSelection())
    val session = checkNotNull(bridge.companionSession(pair))
    check(bridge.verificationCodeMode.value == VerificationCodeMode.Legacy &&
        bridge.verificationCodeAccessAt(System.currentTimeMillis()) == CompanionCodeAccess.Legacy)
    check(preview.accessFor(System.currentTimeMillis()) == null)
    step("user cancellation leaves OS grants untouched")
    main(Runnable { preview.cancelEnrollment(windows) })
    check(preview.state.value.expiresAtElapsedMillis == null && systemUnchanged())
    step("companion selected pairing recovers over a fresh real TLS session")
    bridge.close()
    val rebuilt = restart()
    check(rebuilt.companionSelection() == pair)
    waitFor { rebuilt.companionSession(pair) != null }
    val recovered = checkNotNull(rebuilt.companionSession(pair))
    check(recovered.peer !== session.peer && recovered.codeGrant == session.codeGrant && systemUnchanged())
    try {
        step("guarded authorization and first notification consent fixture")
        verifyAuthority(fixture, pair, session, recovered)
    } finally {
        AtomicFile(fixture).delete()
    }
    check(rebuilt.setPermissions(windows, permissions))
    waitFor { rebuilt.snapshot.devices.single().textReady }
    checkNotNull(rebuilt.sendText(windows, "companion-fixture/complete"))
    waitFor { rebuilt.texts.snapshot.any { it.incoming && it.text == "companion-fixture/passed" } }
    return "COMPANION_TLS_OFFER_CANCEL_DEFAULT_OFF_FIRST_CONSENT_RECONNECT_REVOCATION PASS"
}

private fun verifyAuthority(fixture: File, pair: CompanionPair, session: CompanionSession, recovered: CompanionSession) {
    val service = UUID.fromString("ee24b98b-8e17-4e2f-924f-a7214d3a8253")
    val proof = CompanionProof(service, ByteArray(32) { it.toByte() }, ByteArray(8) { it.toByte() })
    check(LanWire.hex(proof.challenge()) == "0001020304050607d04b82f3353d4bdee7e09326")
    check(proof.verified(LanWire.bytes("57cb5b88d7ef71aa55d5cd9cb370c846")))
    check(!proof.verified(ByteArray(16)))

    var diskWritable = true
    val fixtureKeys = mutableSetOf<String>()
    val keys = object : CompanionApprovalKeys by AndroidCompanionApprovalKeys {
        override fun create(id: String): Boolean {
            fixtureKeys.add(id)
            return AndroidCompanionApprovalKeys.create(id)
        }
    }
    val store = CompanionGrantStore(fixture, keys, beforeWrite = { if (!diskWritable) throw IOException() })
    val fakeId = 9471
    val available = CompanionAssociations(setOf(fakeId), setOf(fakeId))
    val missing = CompanionAssociations(emptySet(), emptySet())
    val sameIdWithoutBluetooth = CompanionAssociations(setOf(fakeId), emptySet())
    val now = System.currentTimeMillis()
    val fresh = now + 10
    val binding = CompanionGrant(fakeId, pair, session.codeGrant)

    val ready = CompanionConnection(pair, CompanionLink.Ready, session)
    val offline = CompanionConnection(pair, CompanionLink.Offline, null)
    try {
        check(store.isUnmanaged())
        check(store.persistManagement() && !store.isUnmanaged())
        val interruptedBeforeAssociation = CompanionGrantStore(fixture, keys)
        check(interruptedBeforeAssociation.enrollment == CompanionEnrollment.Unused && !interruptedBeforeAssociation.isUnmanaged())
        check(companionCodeAccess(store.enrollment, session, available, true, fresh) == null)
        check(!store.approve(binding, null) { false })
        diskWritable = false
        check(!store.approve(binding, null) { true } && store.enrollment == CompanionEnrollment.Disabled)
        diskWritable = true
        check(store.approve(binding, null) { true })
        val awaiting = CompanionGrantStore(fixture).enrollment as CompanionEnrollment.Approved
        check(awaiting.enabledSince == null && companionCodeAccess(awaiting, session, available, true, fresh) == null)
        check(companionEnrollmentChange(awaiting, ready, available, true, false, true) == CompanionEnrollmentChange.Keep)
        check(companionEnrollmentChange(awaiting, ready, available, true, true, true) == CompanionEnrollmentChange.EnableNotifications)
        check(store.enableNotifications(store.enrollment as CompanionEnrollment.Approved, now))
        val active = store.enrollment as CompanionEnrollment.Approved
        check(store.keyPresent(active) == true)
        val authority = checkNotNull(companionCodeAccess(active, session, available, true, fresh))
        check(companionCodeAccess(active, session, missing, true, fresh) == null)
        check(companionCodeAccess(active, session, sameIdWithoutBluetooth, true, fresh) == null)
        check(companionCodeAccess(active, session, null, true, fresh) == null)
        check(companionCodeAccess(active, session, available, null, fresh) == null)
        check(companionCodeAccess(active, null, available, true, fresh) == null)
        check(companionCodeAccess(active, session, available, true, now) == null)
        val restored = CompanionGrantStore(fixture).enrollment as CompanionEnrollment.Approved
        val freshAfterRestart = maxOf(recovered.readyAt, checkNotNull(restored.enabledSince), fresh) + 1
        check(companionCodeAccess(restored, recovered, available, true, recovered.readyAt) == null)
        val newAccess = checkNotNull(companionCodeAccess(restored, recovered, available, true, freshAfterRestart))
        check(newAccess != authority)
        check(companionEnrollmentChange(active, offline, available, true, true, true) == CompanionEnrollmentChange.Keep)
        check(companionEnrollmentChange(active, offline.copy(link = CompanionLink.Negotiating), available, true, true, true) ==
            CompanionEnrollmentChange.Keep)
        check(companionEnrollmentChange(active, offline.copy(link = CompanionLink.Unsupported), available, true, true, true) ==
            CompanionEnrollmentChange.Pause)
        check(companionEnrollmentChange(active, ready, null, true, true, true) == CompanionEnrollmentChange.Pause)
        check(companionEnrollmentChange(active, ready, available, null, true, true) == CompanionEnrollmentChange.Pause)
        check(companionEnrollmentChange(active, ready, available, true, null, true) == CompanionEnrollmentChange.Pause)
        check(companionEnrollmentChange(active, ready, available, true, true, null) == CompanionEnrollmentChange.Pause)
        val regranted = recovered.copy(codeGrant = UUID.randomUUID().toString())
        check(companionCodeAccess(restored, regranted, available, true, freshAfterRestart) == null)
        check(companionEnrollmentChange(active, ready.copy(current = regranted), available, true, true, true) == CompanionEnrollmentChange.Revoke)
        check(companionEnrollmentChange(active, offline.copy(link = CompanionLink.PermissionDenied), available, true, true, true) ==
            CompanionEnrollmentChange.Revoke)
        check(companionEnrollmentChange(active, ready, available, true, false, true) == CompanionEnrollmentChange.Revoke)
        check(companionEnrollmentChange(active, ready, available, false, true, true) == CompanionEnrollmentChange.Revoke)
        check(companionEnrollmentChange(active, ready.copy(selection = pair.copy(association = "2".repeat(64))),
            available, true, true, true) == CompanionEnrollmentChange.Revoke)
        check(companionEnrollmentChange(active, ready, missing, true, true, true) == CompanionEnrollmentChange.Revoke)

        val backup = File(fixture.path + ".bak")
        fixture.copyTo(backup)
        diskWritable = false
        check(store.revoke() == active && store.enrollment == CompanionEnrollment.Disabled)
        // A fresh process may still see the approved AtomicFile backup after the failing save.
        val restarted = CompanionGrantStore(fixture)
        val staleGrant = restarted.enrollment as CompanionEnrollment.Approved
        check(staleGrant.approvalId == active.approvalId && restarted.keyPresent(staleGrant) == false)
        check(companionEnrollmentChange(staleGrant, ready, available, true, true, restarted.keyPresent(staleGrant)) ==
            CompanionEnrollmentChange.Revoke)
        check(companionCodeAccess(staleGrant, recovered, available, restarted.keyPresent(staleGrant), freshAfterRestart) == null)
        AtomicFile(fixture).delete()
        check(!CompanionGrantStore(fixture, keys).isUnmanaged())
    } finally {
        diskWritable = true
        store.revoke()
        fixtureKeys.forEach { check(AndroidCompanionApprovalKeys.revoke(it)) }
    }
}
