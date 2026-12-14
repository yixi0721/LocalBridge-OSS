package com.localbridge.app.connection

import android.Manifest
import android.annotation.SuppressLint
import android.bluetooth.BluetoothManager
import android.bluetooth.le.ScanFilter
import android.companion.AssociationInfo
import android.companion.AssociationRequest
import android.companion.BluetoothLeDeviceFilter
import android.companion.CompanionDeviceManager
import android.content.Context
import android.content.IntentSender
import android.content.pm.PackageManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.ParcelUuid
import android.os.SystemClock
import java.util.UUID
import java.util.concurrent.atomic.AtomicLong
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow

internal enum class CompanionPhase {
    Idle, Offered, PermissionNeeded, AwaitingConfirmation, Verifying, AwaitingAcknowledgment,
    AwaitingNotificationAccess, RefreshingNotifications, Active, Offline, Inactive, Failed,
}

internal data class CompanionPreviewState(
    val phase: CompanionPhase = CompanionPhase.Idle,
    val peerId: String? = null,
    val supported: Boolean? = null,
    val mayBegin: Boolean = false,
    val mayDisable: Boolean = false,
    val expiresAtElapsedMillis: Long? = null,
    val verificationUnavailable: Boolean = false,
    val removalPending: Boolean = false,
)

/**
 * The coordinator's UI and association operations run on main. The listener and TLS worker
 * validate live, read-only authority independently from UI publication.
 */
internal class CompanionPreview private constructor(
    private val context: Context,
    private val bridge: LanBridge,
    private val manager: CompanionDeviceManager,
    private val store: CompanionGrantStore,
) {
    private class Attempt(val session: CompanionSession, val service: UUID, val key: ByteArray,
        val deadline: Long, val generation: Long) {
        var requested = false
        var launched = false
        var accepted = false
        var callbackFailed = false
        var association: AssociationInfo? = null
        var gatt: CompanionGatt? = null
        var proofPassed = false
        var previousListener: VerificationListenerRefresh.Binding<VerificationCodeListener>? = null
        val requestId: String get() = service.toString()
    }

    private val main = Handler(Looper.getMainLooper())
    private val generation = AtomicLong()
    private val reviewCutoff = AtomicLong()
    private val mutableState = MutableStateFlow(CompanionPreviewState())
    val state = mutableState.asStateFlow()
    @Volatile private var attempt: Attempt? = null
    private var failed = false
    @Volatile private var closed = false
    private val refreshTask = Runnable { refresh() }
    private val pendingRemoval = mutableSetOf<Int>()

    init { scheduleRefresh() }

    fun selected(pair: CompanionPair): Boolean = bridge.companionSelection() == pair

    fun scheduleRefresh() {
        if (closed) return
        main.removeCallbacks(refreshTask)
        main.post(refreshTask)
    }

    // Called under the bridge lock. Clearing persisted authority precedes any return to the old selection.
    fun targetChanged() {
        generation.incrementAndGet()
        val old = if (store.enrollment is CompanionEnrollment.Approved) store.revoke() else null
        main.post {
            old?.let { remove(it.grant.associationId) }
            refresh()
        }
    }

    fun refresh() {
        if (closed) return
        main.removeCallbacks(refreshTask)
        store.retryLoad()
        val connection = bridge.companionConnection()
        val selection = connection.selection
        val associations = associations()
        val saved = store.enrollment as? CompanionEnrollment.Approved
        val pending = attempt
        if (pending != null && !isCurrent(pending)) discard(pending, error = false)
        val notifications = notificationPermission()
        val bluetooth = bluetoothPermission()
        var verificationUnavailable = associations == null || bluetooth == null || notifications == null ||
            store.enrollment == CompanionEnrollment.Unavailable
        if (saved != null) {
            when (companionEnrollmentChange(saved, connection, associations, bluetooth, notifications, store.keyPresent(saved))) {
                CompanionEnrollmentChange.Revoke -> revoke(saved.grant, associations)
                CompanionEnrollmentChange.Pause -> {
                    verificationUnavailable = connection.link != CompanionLink.Unsupported || verificationUnavailable
                    pauseInputs()
                }
                CompanionEnrollmentChange.EnableNotifications -> {
                    if (!store.enableNotifications(saved, System.currentTimeMillis()) && store.enrollment === saved) {
                        // Keep the confirmed association and try again. Its pending record still prohibits access.
                        verificationUnavailable = true
                        pauseInputs()
                    }
                }
                CompanionEnrollmentChange.Keep -> Unit
            }
        }
        val approved = store.enrollment as? CompanionEnrollment.Approved
        val ownedAttemptId = attempt?.association?.id
        if (associations != null && store.enrollment != CompanionEnrollment.Unavailable) {
            val unexpected = associations.all.filter { it != approved?.grant?.associationId && it != ownedAttemptId }
                // The system records a newly accepted association just before delivering its callback.
                .takeUnless { attempt?.launched == true && ownedAttemptId == null }.orEmpty()
            // Record the guarded mode before clearing an unexpected own association.
            if (unexpected.isEmpty() || store.persistManagement()) pendingRemoval.addAll(unexpected)
            else verificationUnavailable = true
        }
        pendingRemoval.toList().forEach { remove(it, associations) }
        val keysClean = store.retryKeyCleanup()
        val open = attempt
        val refreshingNotifications = VerificationCodeAccess.isRefreshingCompanionListener(this)
        val phase = when {
            open?.proofPassed == true -> CompanionPhase.AwaitingAcknowledgment
            open?.association != null -> CompanionPhase.Verifying
            open?.requested == true -> CompanionPhase.AwaitingConfirmation
            open != null && bluetooth != true -> CompanionPhase.PermissionNeeded
            open != null -> CompanionPhase.Offered
            approved != null && approved.enabledSince == null -> CompanionPhase.AwaitingNotificationAccess
            approved != null && refreshingNotifications -> CompanionPhase.RefreshingNotifications
            approved != null && connection.current != null && notifications == true && !verificationUnavailable -> CompanionPhase.Active
            approved != null -> CompanionPhase.Offline
            failed -> CompanionPhase.Failed
            store.enrollment != CompanionEnrollment.Unused -> CompanionPhase.Inactive
            else -> CompanionPhase.Idle
        }
        val supported = when (connection.link) {
            CompanionLink.Offline, CompanionLink.Negotiating -> null
            CompanionLink.Unsupported -> false
            CompanionLink.PermissionDenied, CompanionLink.Ready -> true
        }
        mutableState.value = CompanionPreviewState(phase, selection?.peerId, supported,
            mayBegin = open != null && !open.requested && bluetooth == true,
            mayDisable = approved != null || open != null, expiresAtElapsedMillis = open?.deadline,
            verificationUnavailable = verificationUnavailable, removalPending = pendingRemoval.isNotEmpty())
        bridge.refreshVerificationCodeMode()
        if (open != null || approved != null || verificationUnavailable || pendingRemoval.isNotEmpty() || !keysClean) {
            val untilExpiry = open?.let { it.deadline - SystemClock.elapsedRealtime() } ?: 1_000L
            main.postDelayed(refreshTask, untilExpiry.coerceIn(1, 1_000))
        }
    }

    fun begin(peerId: String, showConfirmation: (requestId: String, intent: IntentSender) -> Unit): Boolean {
        val open = attempt ?: return false
        if (open.session.peer.pair.peerId != peerId || open.requested || !isCurrent(open) ||
            bluetoothPermission() != true || pendingRemoval.isNotEmpty() ||
            store.enrollment == CompanionEnrollment.Unavailable) return false
        if (!store.persistManagement()) {
            discard(open)
            refresh()
            return false
        }
        bridge.refreshVerificationCodeMode()
        open.requested = true
        val filter = BluetoothLeDeviceFilter.Builder()
            .setScanFilter(ScanFilter.Builder().setServiceUuid(ParcelUuid(open.service)).build()).build()
        val request = AssociationRequest.Builder().addDeviceFilter(filter).setSingleDevice(true).build()
        try {
            manager.associate(request, context.mainExecutor, object : CompanionDeviceManager.Callback() {
                override fun onAssociationPending(intentSender: IntentSender) {
                    if (!isCurrent(open) || open.launched) return
                    open.launched = true
                    open.previousListener = VerificationCodeAccess.companionRefreshCandidate(context)
                    try { showConfirmation(open.requestId, intentSender) }
                    catch (_: Exception) { discard(open); refresh() }
                }

                override fun onAssociationCreated(info: AssociationInfo) {
                    if (!isCurrent(open) || !open.launched || !isOrdinaryBluetooth(info)) {
                        if ((store.enrollment as? CompanionEnrollment.Approved)?.grant?.associationId != info.id) remove(info.id)
                        discard(open)
                    } else if (open.callbackFailed) {
                        remove(info.id)
                    } else if (open.association == null) {
                        open.association = info
                        maybeVerify(open)
                    } else if (info.id != open.association?.id) {
                        remove(info.id)
                        discard(open)
                    }
                    refresh()
                }

                override fun onFailure(error: CharSequence?) {
                    if (attempt !== open) return
                    if (open.launched && !open.accepted) {
                        // After launching the prompt, its result distinguishes a decline from a failure.
                        open.callbackFailed = true
                    } else {
                        discard(open)
                        refresh()
                    }
                }
            })
        } catch (_: RuntimeException) {
            discard(open)
            refresh()
            return false
        }
        refresh()
        return true
    }

    fun onConfirmationResult(requestId: String, accepted: Boolean) {
        val open = attempt?.takeIf { it.requestId == requestId && it.launched } ?: return
        if (!accepted || !isCurrent(open)) discard(open, error = false, cancelSystem = false)
        else if (open.callbackFailed) discard(open, cancelSystem = false)
        else {
            open.accepted = true
            maybeVerify(open)
        }
        refresh()
    }

    fun onNotificationAccessChanged() = refresh()

    fun mayRecoverNotificationListener(): Boolean {
        val saved = store.enrollment as? CompanionEnrollment.Approved ?: return false
        if (closed || saved.enabledSince == null) return false
        return companionEnrollmentChange(saved, bridge.companionConnection(), associations(),
            bluetoothPermission(), notificationPermission(), store.keyPresent(saved)) == CompanionEnrollmentChange.Keep
    }

    fun cancelEnrollment(peerId: String) {
        attempt?.takeIf { it.session.peer.pair.peerId == peerId }?.let { discard(it, error = false) }
        refresh()
    }

    fun disable(peerId: String) {
        val saved = store.enrollment as? CompanionEnrollment.Approved
        val old = saved?.grant?.takeIf { it.pair.peerId == peerId }
        val open = attempt?.takeIf { it.session.peer.pair.peerId == peerId }
        if (old == null && open == null) return
        if (old != null) {
            revoke(old)
        }
        if (open != null) discard(open, error = false)
        failed = false
        refresh()
    }

    fun handle(peer: CompanionPeer, packet: Packet) {
        main.post {
            if (closed || bridge.companionOnline(peer.pair) !== peer) return@post
            when (packet.t) {
                "companionOffer" -> receiveOffer(peer, packet)
                "companionAck", "companionCancel" -> {
                    val open = attempt?.takeIf { it.session.peer === peer && it.requestId == packet.id }
                        ?: return@post
                    if (packet != Packet(packet.t, id = open.requestId)) return@post
                    if (packet.t == "companionAck") approve(open)
                    else discard(open, error = false, notifyPeer = false)
                }
                "companionRevoked" -> {
                    if (packet != Packet("companionRevoked")) return@post
                    attempt?.takeIf { it.session.peer === peer }?.let { discard(it, error = false, notifyPeer = false) }
                    (store.enrollment as? CompanionEnrollment.Approved)?.grant?.takeIf { it.pair == peer.pair }?.let(::revoke)
                }
            }
            refresh()
        }
    }

    private fun receiveOffer(peer: CompanionPeer, packet: Packet) {
        val session = bridge.companionSession(peer.pair)?.takeIf { it.peer === peer } ?: return
        val uuid = CompanionWire.service(packet.id) ?: return
        val seconds = packet.port?.takeIf { it in 1..60 } ?: return
        if (packet.name != null || packet.allow != null || packet.open != null) return
        if (store.enrollment is CompanionEnrollment.Approved || attempt?.service == uuid) return
        if (pendingRemoval.isNotEmpty() || store.enrollment == CompanionEnrollment.Unavailable) {
            bridge.sendCompanion(peer, Packet("companionDecision", id = uuid.toString(), allow = false))
            return
        }
        val key = CompanionWire.key(packet.value) ?: return
        attempt?.let { discard(it, error = false) }
        attempt = Attempt(session, uuid, key, SystemClock.elapsedRealtime() + seconds * 1_000L, generation.get())
        failed = false
    }

    @SuppressLint("MissingPermission")
    private fun maybeVerify(open: Attempt) {
        val info = open.association ?: return
        if (!open.accepted || open.gatt != null || open.proofPassed) return
        if (!isCurrent(open) || bluetoothPermission() != true || !hasAssociation(info.id)) {
            discard(open)
            return
        }
        val device = runCatching {
            info.associatedDevice?.bleDevice?.device
                ?: info.deviceMacAddress?.let { context.getSystemService(BluetoothManager::class.java)?.adapter?.getRemoteDevice(it.toString()) }
        }.getOrNull()
        if (device == null) {
            discard(open)
            return
        }
        open.gatt = CompanionGatt(main, open.service, CompanionProof(open.service, open.key)) { ok ->
            if (!ok || !isCurrent(open) || !hasAssociation(info.id)) discard(open)
            else {
                open.proofPassed = true
                val sent = bridge.sendCompanion(open.session.peer, Packet("companionDecision", id = open.requestId, allow = true),
                    valid = { isCurrent(open) && hasAssociation(info.id) }) { written ->
                    if (!written) main.post { discard(open); refresh() }
                }
                if (!sent) discard(open)
            }
            refresh()
        }
        if (open.gatt?.start(context, device) != true) discard(open)
    }

    private fun approve(open: Attempt) {
        val id = open.association?.id
        if (!open.proofPassed || id == null || !isCurrent(open) || !hasAssociation(id)) {
            discard(open)
            return
        }
        val grant = CompanionGrant(id, open.session.peer.pair, open.session.codeGrant)
        val saved = store.approve(grant, if (notificationPermission() == true) System.currentTimeMillis() else null) {
            !closed && generation.get() == open.generation && SystemClock.elapsedRealtime() < open.deadline
        }
        if (!saved || !isCurrent(open)) {
            if (saved) revoke(grant)
            discard(open)
            return
        }
        attempt = null
        open.key.fill(0)
        open.gatt?.close()
        val approval = store.enrollment as? CompanionEnrollment.Approved ?: return
        if (approval.grant == grant && approval.enabledSince != null) {
            VerificationCodeAccess.refreshAfterCompanionApproval(context, bridge, this, open.previousListener) {
                store.enrollment === approval && mayRecoverNotificationListener() && store.enrollment === approval
            }
        }
    }

    private fun sessionCurrent(open: Attempt): Boolean = !closed && generation.get() == open.generation &&
        SystemClock.elapsedRealtime() < open.deadline && bridge.companionSession(open.session.peer.pair) == open.session &&
        (!open.requested || bluetoothPermission() == true)

    private fun isCurrent(open: Attempt): Boolean = attempt === open && sessionCurrent(open)

    private fun discard(open: Attempt, error: Boolean = true, cancelSystem: Boolean = true, notifyPeer: Boolean = true) {
        if (attempt !== open) return
        attempt = null
        failed = error
        open.key.fill(0)
        open.gatt?.close()
        val associated = open.association
        if (associated != null) remove(associated.id)
        else if (open.requested && cancelSystem) runCatching {
            manager.buildAssociationCancellationIntent()?.sendIntent(context, 0, null, null, null)
        }
        if (notifyPeer) bridge.sendCompanion(open.session.peer, Packet("companionDecision", id = open.requestId, allow = false))
    }

    private fun revoke(grant: CompanionGrant, observed: CompanionAssociations? = null) {
        generation.incrementAndGet()
        store.revoke()
        VerificationCodeAccess.cancelCompanionListenerRefresh(this)
        remove(grant.associationId, observed)
        bridge.companionOnline(grant.pair)?.let { bridge.sendCompanion(it, Packet("companionTarget", allow = false)) }
    }

    private fun remove(id: Int, observed: CompanionAssociations? = null) {
        pendingRemoval.add(id)
        if (observed?.all?.contains(id) != false) {
            runCatching { manager.disassociate(id) }
        }
        if (associations()?.all?.contains(id) == false) pendingRemoval.remove(id)
    }

    private fun hasAssociation(id: Int) = associations()?.bluetooth?.contains(id) == true

    private fun associations(): CompanionAssociations? = runCatching {
        val associations = manager.myAssociations
        CompanionAssociations(associations.mapTo(mutableSetOf()) { it.id },
            associations.filter(::isOrdinaryBluetooth).mapTo(mutableSetOf()) { it.id })
    }.getOrNull()

    private fun isOrdinaryBluetooth(info: AssociationInfo) = !info.isSelfManaged && info.deviceProfile == null &&
        info.deviceMacAddress != null

    private fun notificationPermission(): Boolean? = runCatching { VerificationCodeAccess.permissionState(context) }.getOrNull()
    private fun bluetoothPermission(): Boolean? = runCatching {
        context.checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) == PackageManager.PERMISSION_GRANTED
    }.getOrNull()

    private fun pauseInputs() {
        reviewCutoff.accumulateAndGet(System.currentTimeMillis(), ::maxOf)
    }

    fun accessFor(postedAt: Long): CompanionCodeAccess? {
        val saved = store.enrollment as? CompanionEnrollment.Approved ?: return null
        if (closed || saved.enabledSince == null || postedAt <= reviewCutoff.get()) return null
        val notifications = notificationPermission()
        val bluetooth = bluetoothPermission()
        val current = bridge.companionSession(saved.grant.pair)
        val approval = store.keyPresent(saved)
        val associations = associations()
        if (notifications == null || bluetooth == null || approval == null || associations == null) pauseInputs()
        if (notifications != true || bluetooth != true) return null
        return companionCodeAccess(saved, current, associations, approval, postedAt)
            ?.takeIf { store.enrollment === saved && postedAt > reviewCutoff.get() }
    }

    fun stillAllows(access: CompanionCodeAccess, postedAt: Long): Boolean = accessFor(postedAt) == access

    fun close() {
        closed = true
        generation.incrementAndGet()
        main.removeCallbacks(refreshTask)
        main.post {
            VerificationCodeAccess.cancelCompanionListenerRefresh(this)
            attempt?.let { discard(it, error = false) }
        }
    }

    companion object {
        fun legacyAvailable(context: Context, store: CompanionGrantStore): Boolean {
            if (!store.isUnmanaged()) return false
            if (Build.VERSION.SDK_INT < 35 ||
                !context.packageManager.hasSystemFeature(PackageManager.FEATURE_COMPANION_DEVICE_SETUP)) return true
            val unlocked = runCatching {
                context.getSystemService(CompanionDeviceManager::class.java)?.myAssociations?.isEmpty() == true
            }.getOrDefault(false)
            return unlocked && store.isUnmanaged()
        }

        fun create(context: Context, bridge: LanBridge, store: CompanionGrantStore): CompanionPreview? {
            if (Build.VERSION.SDK_INT < 35 ||
                !context.packageManager.hasSystemFeature(PackageManager.FEATURE_COMPANION_DEVICE_SETUP) ||
                !context.packageManager.hasSystemFeature(PackageManager.FEATURE_BLUETOOTH_LE)) return null
            val service = context.getSystemService(CompanionDeviceManager::class.java) ?: return null
            return CompanionPreview(context, bridge, service, store)
        }
    }
}
