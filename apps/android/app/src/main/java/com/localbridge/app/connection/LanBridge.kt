package com.localbridge.app.connection

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.Uri
import android.os.Build
import android.os.SystemClock
import android.util.Log
import java.io.Closeable
import java.io.File
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.net.ProtocolException
import java.net.Socket
import java.net.SocketTimeoutException
import java.nio.ByteBuffer
import java.security.GeneralSecurityException
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Locale
import java.util.UUID
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.ExecutionException
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.TimeUnit
import java.util.concurrent.TimeoutException
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLHandshakeException
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow

internal data class NearbyDevice(val id: String, val name: String)
internal data class ConnectedDevice(val id: String, val name: String, val permissions: DevicePermissions, val online: Boolean,
    val textReady: Boolean = false, val codeReady: Boolean = false)
internal data class PairingPrompt(val requestId: String, val name: String, val code: String)
internal data class VerificationCodeTarget(val id: String, val revision: Long)

internal object LanConnectionLog {
    private const val tag = "LocalBridgeConnection"

    fun state(event: String) { Log.i(tag, event) }

    fun heartbeat(event: String) {
        if (Log.isLoggable(tag, Log.DEBUG)) Log.d(tag, event)
    }
}

internal data class BridgeSnapshot(
    val devices: List<ConnectedDevice>,
    val nearby: List<NearbyDevice>,
    val invitation: NearbyDevice?,
    val prompt: PairingPrompt?,
    val pairing: Boolean,
    val issue: String?,
)

internal class LanBridge(
    context: Context,
    private val discoveryPort: Int = LanWire.discoveryPort,
    private val discoveryTargets: List<Inet4Address>? = null,
    storageName: String = "localbridge-devices-v1.json",
    keyAlias: String = "localbridge-device-v1",
    name: String = Build.MODEL,
    receiveStorage: AndroidReceiveStorage = AndroidReceiveStorage(context),
    private val hotspotProbePort: Int? = LanWire.hotspotProbePort.takeIf { discoveryPort == LanWire.discoveryPort },
) : Closeable {
    private data class Computer(val device: NearbyDevice, val destination: LanDestination, val open: Boolean, val seenAt: Long)
    private class PeerSocket(val destination: LanDestination, val socket: Socket) {
        val route: LanRoute get() = destination.route
        // Guarded by gate. Zero means the TLS session has not entered heartbeat negotiation.
        var pongDeadline = 0L
    }
    private class CodeLink(val channel: Channel)
    private class Attempt(val id: String) {
        val requestId: String = UUID.randomUUID().toString()
        val decision = CompletableFuture<Boolean>()
        var prompt: PairingPrompt? = null
        var canceled = false
    }

    private val appContext = context.applicationContext
    private val localName = LanWire.name(name) ?: "Android"
    private val manager = context.getSystemService(ConnectivityManager::class.java)
    private val identity = DeviceIdentity(keyAlias)
    private val trust = DeviceTrust(File(context.noBackupFilesDir, storageName))
    private val sources = AndroidTransferSources(context.contentResolver)
    val files = FileTransfers(File(context.noBackupFilesDir, "$storageName-transfers"), receiveStorage)
    val texts = TextTransfers(File(context.noBackupFilesDir, "$storageName-texts"))
    private val workers = Executors.newCachedThreadPool()
    private val watchdog = Executors.newSingleThreadScheduledExecutor()
    private val listeners = CopyOnWriteArrayList<() -> Unit>()
    private val gate = Any()
    private var observedRoutes = emptySet<LanRoute>()
    private val computers = mutableMapOf<String, Computer>()
    private val connections = mutableMapOf<String, PeerSocket>()
    private val datagrams = mutableMapOf<LanRoute, DatagramSocket>()
    private val hotspotProbes = mutableMapOf<LanRoute.Hotspot, DatagramSocket>()
    private val blockedNetworks = ConcurrentHashMap.newKeySet<Network>()
    private val dialing = mutableSetOf<String>()
    private val online = mutableSetOf<String>()
    private val textReady = mutableSetOf<String>()
    private val codeLinks = mutableMapOf<String, CodeLink>()
    private val companionPeers = mutableMapOf<String, CompanionPeer>()
    private val sendingCode = AtomicBoolean()
    private var codeTargetRevision = 0L
    private var codeTargetSince = System.currentTimeMillis()
    private val scanRequested = AtomicBoolean(true)
    private val discoveryWake = ArrayBlockingQueue<Unit>(1)
    private var invitation: Computer? = null
    private var attempt: Attempt? = null
    private var pairingOpen = false
    private var issue: String? = null
    @Volatile private var closed = false
    // QR pairing can start before the discovery thread receives its first broadcast.
    @Volatile private var tetheredInterfaces = runCatching { registerTethering(null)?.let(::downstreamInterfaces) }
        .getOrNull().orEmpty()
    private val companionGrant = CompanionGrantStore(CompanionGrantStore.file(appContext, storageName))
    private val codeMode = MutableStateFlow(verificationCodeModeNow())
    val verificationCodeMode = codeMode.asStateFlow()
    val companion = CompanionPreview.create(appContext, this, companionGrant)
    val id: String get() = identity.id

    init { workers.execute(::discover) }

    val snapshot: BridgeSnapshot get() = synchronized(gate) {
        BridgeSnapshot(
            trust.devices.values.filterNot { it.revoked }.map {
                ConnectedDevice(it.id, it.name, it.permissions, it.id in online, it.id in textReady, it.id in codeLinks)
            }.sortedBy { it.name },
            computers.values.filter { it.open && trust.devices[it.device.id]?.revoked != false }
                .map { it.device }.sortedBy { it.name },
            invitation?.device, attempt?.prompt, attempt != null, issue,
        )
    }

    val hasOnlinePeer: Boolean get() = synchronized(gate) { online.isNotEmpty() }

    val backgroundComputerName: String? get() = synchronized(gate) {
        val target = trust.codeTarget
        if (target != null) target.takeIf { it.id in online }?.name
        else trust.devices.values.filter { it.id in online && !it.revoked }.minByOrNull { it.name }?.name
    }

    fun addListener(listener: () -> Unit) { listeners.add(listener) }
    fun removeListener(listener: () -> Unit) { listeners.remove(listener) }
    private fun changed() {
        companion?.scheduleRefresh()
        listeners.forEach { it() }
    }

    fun setPairingOpen(open: Boolean) {
        synchronized(gate) {
            if (pairingOpen == open) return
            pairingOpen = open
            if (!open) invitation = null
            issue = null
        }
        reconnect()
        changed()
    }

    fun reconnect() {
        scanRequested.set(true)
        discoveryWake.offer(Unit)
    }

    fun pairNearby(deviceId: String): Boolean {
        val candidate = synchronized(gate) {
            invitation?.takeIf { it.device.id == deviceId }
                ?: computers[deviceId]?.takeIf { it.open }
        } ?: return false
        return beginPair(listOf(candidate.destination.endpoint), candidate.destination)
    }

    fun dismissInvitation() {
        synchronized(gate) { invitation = null }
        changed()
    }

    fun pairFromQr(content: String): Boolean {
        val endpoints = pairingEndpoints(content)
        if (endpoints.isEmpty()) {
            report("invalidQr")
            return false
        }
        return beginPair(endpoints)
    }

    private fun beginPair(endpoints: List<Endpoint>, discovered: LanDestination? = null): Boolean {
        val routes = usableRoutes()
        val local = routes.destinations(endpoints, discovered)
        if (local.isEmpty() || discovered != null && discovered !in local) {
            report("unreachable")
            return false
        }
        val id = local.first().endpoint.id
        synchronized(gate) {
            if (closed || attempt != null || id in dialing || trust.devices[id]?.revoked == false) return false
            Attempt(id).also {
                dialing.add(id)
                attempt = it
                issue = null
                invitation = null
                workers.execute { runPeer(id, local, request = it) }
            }
        }
        changed()
        return true
    }

    fun respondToPairing(requestId: String, allow: Boolean): Boolean = synchronized(gate) {
        val current = attempt?.takeIf { it.requestId == requestId && it.prompt != null } ?: return false
        current.decision.complete(allow)
    }

    fun cancelPairing() {
        synchronized(gate) {
            val current = attempt ?: return
            current.canceled = true
            if (!current.decision.complete(false) || current.prompt == null) connections[current.id]?.socket?.closeQuietly()
        }
    }

    fun rename(id: String, name: String): Boolean {
        val label = LanWire.name(name) ?: return false
        return update(id) { it.copy(name = label) }
    }

    fun setPermissions(id: String, permissions: DevicePermissions): Boolean {
        if (!update(id) { it.copy(permissions = permissions) }) return false
        if (!permissions.files) files.denyIncoming(id)
        return true
    }

    fun sendDocuments(id: String, uris: List<Uri>): UUID? = sendFiles(id) { sources.documents(uris) }
    fun sendSelection(id: String, documents: List<Uri>, folders: List<Uri>): UUID? = sendFiles(id) {
        sources.documents(documents) + folders.flatMap(sources::directory)
    }

    fun sendFiles(id: String, sources: () -> List<TransferSource>): UUID? = synchronized(gate) {
        val device = trust.devices[id]?.takeUnless { it.revoked } ?: return@synchronized null
        files.send(id, device.association, device.name, sources)
    }

    fun resendFiles(record: FileTransferRecord): UUID? = synchronized(gate) {
        val device = trust.devices[record.peer]?.takeUnless { it.revoked } ?: return@synchronized null
        files.resend(record.id, record.incoming, device.id, device.association, device.name)
    }

    fun sendText(id: String, text: String): UUID? = synchronized(gate) {
        val device = trust.devices[id]?.takeUnless { it.revoked || id !in textReady } ?: return@synchronized null
        texts.send(id, device.association, device.name, text)
    }

    val hasVerificationCodeTarget: Boolean get() = synchronized(gate) { !closed && trust.codeTarget != null }

    val verificationCodeTarget: VerificationCodeTarget? get() = synchronized(gate) {
        if (closed) null else trust.codeTarget?.let { VerificationCodeTarget(it.id, codeTargetRevision) }
    }

    fun usesLegacyVerificationCodes(): Boolean = CompanionPreview.legacyAvailable(appContext, companionGrant)

    private fun verificationCodeModeNow() =
        if (usesLegacyVerificationCodes()) VerificationCodeMode.Legacy else VerificationCodeMode.CompanionRequired

    fun refreshVerificationCodeMode() {
        codeMode.value = verificationCodeModeNow()
    }

    fun verificationCodeAccessAt(postedAt: Long): CompanionCodeAccess? {
        if (usesLegacyVerificationCodes()) return CompanionCodeAccess.Legacy
        return companion?.accessFor(postedAt)
    }

    fun stillAllowsVerificationCode(access: CompanionCodeAccess, postedAt: Long): Boolean =
        when (access) {
            CompanionCodeAccess.Legacy -> usesLegacyVerificationCodes()
            is CompanionCodeAccess.Guarded -> companion?.stillAllows(access, postedAt) == true
        }

    fun companionSelection(): CompanionPair? = synchronized(gate) {
        if (closed) null else trust.codeTarget?.let { CompanionPair(it.id, it.association) }
    }

    fun companionOnline(pair: CompanionPair): CompanionPeer? = synchronized(gate) {
        companionPeers[pair.peerId]?.takeIf { !closed && it.pair == pair }
    }

    fun companionSession(pair: CompanionPair): CompanionSession? =
        companionConnection().current?.takeIf { it.peer.pair == pair }

    fun companionConnection(): CompanionConnection = synchronized(gate) {
        val selected = if (closed) null else trust.codeTarget?.let { CompanionPair(it.id, it.association) }
        val peer = selected?.let { companionPeers[it.peerId] }?.takeIf { it.pair == selected }
        val grant = peer?.codeGrant
        val link = when {
            peer == null -> CompanionLink.Offline
            peer.supported == false -> CompanionLink.Unsupported
            peer.supported == null -> CompanionLink.Negotiating
            peer.codeAllowed == false -> CompanionLink.PermissionDenied
            grant == null || codeLinks[peer.pair.peerId]?.channel !== peer.channel -> CompanionLink.Negotiating
            else -> CompanionLink.Ready
        }
        val session = if (link == CompanionLink.Ready && peer != null && grant != null)
            CompanionSession(peer, grant, peer.readyAt) else null
        CompanionConnection(selected, link, session)
    }

    fun sendCompanion(peer: CompanionPeer, packet: Packet, valid: () -> Boolean = { true },
        complete: (Boolean) -> Unit = {}): Boolean {
        if (companionOnline(peer.pair) !== peer) return false
        return try {
            workers.execute {
                val sent = try {
                    peer.channel.writeIf {
                        if (companionOnline(peer.pair) !== peer || !valid()) null else packet
                    }
                } catch (_: IOException) {
                    peer.channel.close()
                    false
                }
                complete(sent)
            }
            true
        } catch (_: RejectedExecutionException) {
            false
        }
    }

    private fun advertiseCompanionSelection() {
        val preview = companion ?: return
        synchronized(gate) { companionPeers.values.filter { it.supported == true } }.forEach { peer ->
            try {
                workers.execute {
                    try {
                        peer.channel.writeIf {
                            if (companionOnline(peer.pair) !== peer) null
                            else Packet("companionTarget", allow = preview.selected(peer.pair))
                        }
                    } catch (_: IOException) { peer.channel.close() }
                }
            } catch (_: RejectedExecutionException) { }
        }
    }

    fun sendVerificationCode(
        value: String,
        postedAt: Long = System.currentTimeMillis(),
        expectedTarget: VerificationCodeTarget? = null,
        onWriteFinished: ((Boolean) -> Unit)? = null,
        companionAccess: CompanionCodeAccess? = null,
        accessGranted: () -> Boolean = { true },
    ): Boolean {
        if (value.length !in 4..8 || value.any { it !in '0'..'9' }) return false
        fun hasCompanionAccess(): Boolean =
            stillAllowsVerificationCode(companionAccess ?: CompanionCodeAccess.Legacy, postedAt)
        if (!hasCompanionAccess()) return false
        val expires = SystemClock.elapsedRealtime() + 750
        synchronized(gate) {
            val target = trust.codeTarget ?: return false
            val link = codeLinks[target.id] ?: return false
            if (expectedTarget != null && (expectedTarget.id != target.id || expectedTarget.revision != codeTargetRevision)) return false
            if (closed || postedAt < codeTargetSince || !sendingCode.compareAndSet(false, true)) return false
            val revision = codeTargetRevision
            try {
                workers.execute {
                    var written = false
                    try {
                        written = link.channel.tryWriteVerificationCode(value) {
                            accessGranted() && hasCompanionAccess() && synchronized(gate) {
                                !closed && SystemClock.elapsedRealtime() < expires &&
                                    codeTargetRevision == revision && trust.codeTarget?.id == target.id &&
                                    codeLinks[target.id] === link
                            }
                        }
                    } catch (_: IOException) {
                        link.channel.close()
                    } catch (_: InterruptedException) {
                        Thread.currentThread().interrupt()
                    } finally {
                        sendingCode.set(false)
                        onWriteFinished?.let { runCatching { it(written) } }
                    }
                }
            } catch (_: RejectedExecutionException) {
                sendingCode.set(false)
                return false
            }
            return true
        }
    }

    fun clearHistory(): CompletableFuture<Boolean> = files.clearHistory().thenCombine(texts.clearHistory()) { file, text -> file && text }

    fun unpair(id: String): Boolean {
        val association = synchronized(gate) { trust.devices[id]?.association }
        if (!update(id) { it.copy(revoked = true, permissions = DevicePermissions()) }) return false
        if (association != null) {
            files.forget(id, association)
            texts.forget(id, association)
        }
        synchronized(gate) { connections[id]?.socket?.closeQuietly() }
        reconnect()
        return true
    }

    private fun update(id: String, transform: (SavedDevice) -> SavedDevice): Boolean {
        val targetChanged: Boolean
        try {
            synchronized(gate) {
                val device = trust.devices[id]?.takeUnless { it.revoked } ?: return false
                val previousTarget = trust.codeTarget?.id
                trust.put(transform(device))
                targetChanged = previousTarget != trust.codeTarget?.id
                if (targetChanged) {
                    codeTargetRevision++
                    codeTargetSince = System.currentTimeMillis()
                    companion?.targetChanged()
                }
            }
        } catch (_: IOException) {
            report("storage")
            return false
        }
        if (targetChanged) advertiseCompanionSelection()
        changed()
        return true
    }

    private fun report(reason: String) {
        synchronized(gate) { issue = reason }
        changed()
    }

    private fun isBlocked(route: LanRoute): Boolean = route.network?.let(blockedNetworks::contains) == true

    private fun usableRoutes() = LanRoute.available(manager, tetheredInterfaces).filterNot(::isBlocked)

    private fun registerTethering(receiver: BroadcastReceiver?): Intent? {
        val filter = IntentFilter(tetherStateChanged)
        return if (Build.VERSION.SDK_INT >= 33) {
            // This protected action can be sent by the system network stack package.
            appContext.registerReceiver(receiver, filter, Context.RECEIVER_EXPORTED)
        } else {
            appContext.registerReceiver(receiver, filter)
        }
    }

    private fun downstreamInterfaces(intent: Intent): Set<String>? {
        if (intent.action != tetherStateChanged) return null
        val tethered = intent.getStringArrayListExtra("tetherArray")
        val localOnly = intent.getStringArrayListExtra("android.net.extra.ACTIVE_LOCAL_ONLY")
            ?: intent.getStringArrayListExtra("localOnlyArray")
        if (tethered == null && localOnly == null) return null
        return (tethered.orEmpty() + localOnly.orEmpty()).toSet()
    }

    private fun watchTethering(): BroadcastReceiver? {
        // On Android 8–15 the system sticky broadcast reports active downstream interfaces,
        // including hotspot links without Internet access or an app-visible Network.
        val receiver = object : BroadcastReceiver() {
            override fun onReceive(context: Context, intent: Intent) {
                tetheredInterfaces = downstreamInterfaces(intent) ?: return
                discoveryWake.offer(Unit)
            }
        }
        return runCatching {
            registerTethering(receiver)
            receiver
        }.getOrNull()
    }

    private fun discover() {
        val callback = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) {
                LanConnectionLog.state("lan_available")
                reconnect()
            }
            override fun onLost(network: Network) {
                blockedNetworks.remove(network)
                LanConnectionLog.state("lan_lost")
                discoveryWake.offer(Unit)
            }
            override fun onLinkPropertiesChanged(network: Network, linkProperties: LinkProperties) {
                discoveryWake.offer(Unit)
            }
            override fun onCapabilitiesChanged(network: Network, networkCapabilities: NetworkCapabilities) {
                discoveryWake.offer(Unit)
            }
            override fun onBlockedStatusChanged(network: Network, blocked: Boolean) {
                if (blocked && blockedNetworks.add(network)) {
                    LanConnectionLog.state("lan_blocked")
                    discoveryWake.offer(Unit)
                } else if (!blocked && blockedNetworks.remove(network)) {
                    LanConnectionLog.state("lan_unblocked")
                    reconnect()
                }
            }
        }
        val request = NetworkRequest.Builder()
            .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .addTransportType(NetworkCapabilities.TRANSPORT_ETHERNET)
            .addTransportType(NetworkCapabilities.TRANSPORT_VPN)
            .removeCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
            .build()
        val watchingNetworks = runCatching { manager.registerNetworkCallback(request, callback) }.isSuccess
        val watchingTethering = watchTethering()
        var previousRoutes = emptySet<LanRoute>()
        var lastScanAt = -discoveryInterval
        var nextScanAt = 0L
        var retryInterval = discoveryInterval
        var wasWaitingForPeer = false
        try {
            while (!closed) {
                val now = SystemClock.elapsedRealtime()
                val requested = scanRequested.getAndSet(false)
                val routes = usableRoutes()
                val routeSet = routes.toSet()
                val hotspotRoutes = routes.filterIsInstance<LanRoute.Hotspot>()
                val routesChanged = routeSet != previousRoutes
                if (routesChanged) {
                    previousRoutes = routeSet
                    LanConnectionLog.state("lan_routes_changed available=${routes.isNotEmpty()} hotspot=${hotspotRoutes.isNotEmpty()}")
                    removeOldRoutes(routeSet)
                }
                checkHotspotConnections()
                hotspotProbePort?.let { port -> hotspotRoutes.forEach { watchHotspotProbes(it, port) } }
                val (open, waitingForPeer) = synchronized(gate) {
                    pairingOpen to trust.devices.values.any { it.id !in online }
                }
                if (requested || routesChanged) {
                    nextScanAt = now
                    retryInterval = discoveryInterval
                } else if (waitingForPeer && !wasWaitingForPeer) {
                    nextScanAt = maxOf(now, lastScanAt + discoveryInterval)
                    retryInterval = discoveryInterval
                }
                wasWaitingForPeer = waitingForPeer

                if (routes.isNotEmpty() && now >= nextScanAt && (open || waitingForPeer || requested || routesChanged)) {
                    expireNearby(now)
                    scan(routes)
                    scheduleReconnects(routes)
                    lastScanAt = now
                    nextScanAt = now + if (open) discoveryInterval else retryInterval
                    if (waitingForPeer && !open) {
                        LanConnectionLog.state("retry_window_ms=$retryInterval")
                        retryInterval = (retryInterval * 2).coerceAtMost(maxRetryInterval)
                    }
                }

                val nextRetryAt = if (routes.isNotEmpty() && (open || waitingForPeer)) nextScanAt else Long.MAX_VALUE
                val checkInterfaces = tetheredInterfaces.isNotEmpty()
                val nextCheckAt = if (watchingNetworks && !checkInterfaces) nextRetryAt
                    else minOf(nextRetryAt, now + maxRetryInterval)
                if (nextCheckAt == Long.MAX_VALUE) discoveryWake.take()
                else discoveryWake.poll((nextCheckAt - SystemClock.elapsedRealtime()).coerceAtLeast(0), TimeUnit.MILLISECONDS)
            }
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
        } finally {
            if (watchingNetworks) runCatching { manager.unregisterNetworkCallback(callback) }
            if (watchingTethering != null) runCatching { appContext.unregisterReceiver(watchingTethering) }
        }
    }

    private fun removeOldRoutes(routes: Set<LanRoute>) {
        val stale: Map<String, PeerSocket>
        val changedNearby = synchronized(gate) {
            observedRoutes = routes
            datagrams.keys.filterNot { it in routes }.forEach { datagrams.remove(it)?.close() }
            hotspotProbes.keys.filterNot { it in routes }.forEach { hotspotProbes.remove(it)?.close() }
            stale = connections.filterValues { it.route !in routes }
            val removed = computers.values.removeAll { it.destination.route !in routes }
            val staleInvite = invitation?.let { it.destination.route !in routes } == true
            if (staleInvite) invitation = null
            removed || staleInvite
        }
        stale.forEach { (id, connection) -> endPeer(id, connection, "lan_route_lost") }
        if (changedNearby) changed()
    }

    private fun checkHotspotConnections() {
        val peers = synchronized(gate) { connections.filterValues { it.route is LanRoute.Hotspot } }
        for ((id, connection) in peers) {
            val endpoint = connection.destination.endpoint
            if (!connection.route.canSendTo(endpoint.address, endpoint.port)) endPeer(id, connection, "lan_route_lost")
        }
    }

    private fun watchHotspotProbes(link: LanRoute.Hotspot, port: Int) = synchronized(gate) {
        if (closed || hotspotProbes[link]?.isClosed == false) return@synchronized
        val socket = try { DatagramSocket(null) } catch (_: IOException) { return@synchronized }
        try {
            link.bindProbe(socket, port)
        } catch (_: IOException) {
            socket.close()
            return@synchronized
        }
        hotspotProbes[link] = socket
        workers.execute { receiveHotspotProbes(link, socket) }
    }

    private fun receiveHotspotProbes(link: LanRoute.Hotspot, socket: DatagramSocket) {
        socket.use {
            val data = ByteArray(LanWire.hotspotProbeSize + 1)
            val datagram = DatagramPacket(data, data.size)
            var nextProbe = 0L
            try {
                while (!closed) {
                    datagram.length = data.size
                    socket.receive(datagram)
                    val address = datagram.address as? Inet4Address ?: continue
                    if (datagram.port != discoveryPort || !link.allows(address) ||
                        !LanWire.isHotspotProbe(data, datagram.length)) continue
                    val now = SystemClock.elapsedRealtime()
                    if (now < nextProbe) continue
                    nextProbe = now + hotspotProbeInterval
                    val open = synchronized(gate) {
                        if (closed || hotspotProbes[link] !== socket) return
                        pairingOpen.takeIf { it || trust.devices.values.any { peer -> peer.id !in online } }
                    } ?: continue
                    val scan = scanPacket(open)
                    if (scan.size > datagram.length || !link.canSendTo(address, discoveryPort)) continue
                    val discovery = synchronized(gate) {
                        if (hotspotProbes[link] !== socket) return
                        discoverySocket(link)
                    } ?: continue
                    try { discovery.send(DatagramPacket(scan, scan.size, address, discoveryPort)) }
                    catch (_: IOException) { }
                }
            } catch (_: IOException) {
                // A stopped hotspot or closed bridge releases this listener.
            }
        }
    }

    private fun discoverySocket(link: LanRoute): DatagramSocket? = synchronized(gate) {
        if (closed) return null
        datagrams[link]?.takeUnless { it.isClosed }?.let { return it }
        val opened = try { DatagramSocket(null) } catch (_: IOException) { return null }
        try {
            link.bindDiscovery(opened)
            opened.broadcast = true
        } catch (_: IOException) {
            opened.close()
            return null
        }
        datagrams[link] = opened
        workers.execute { receiveDiscovery(opened, link) }
        opened
    }

    private fun receiveDiscovery(socket: DatagramSocket, link: LanRoute) {
        socket.use {
            val data = ByteArray(LanWire.maxDatagram + 1)
            val packet = DatagramPacket(data, data.size)
            try {
                while (!closed) {
                    packet.length = data.size
                    socket.receive(packet)
                    acceptPresence(packet, link, socket)
                }
            } catch (_: IOException) {
                // The next discovery cycle can reopen a socket on a route that is still available.
            }
        }
    }

    private fun scan(routes: List<LanRoute>) {
        if (routes.isEmpty()) return
        val (open, savedAddresses) = synchronized(gate) {
            pairingOpen to trust.devices.values.filterNot { it.id in online }.map { it.endpoint.address }
        }
        val data = scanPacket(open)
        for (route in routes) {
            val socket = discoverySocket(route) ?: continue
            val broadcastTargets = discoveryTargets?.filter(route::allows) ?: route.broadcasts()
            // A saved address can still answer discovery when its TCP port changes and broadcasts are lost.
            val targets = (savedAddresses.filter(route::allows) + broadcastTargets).distinct()
            for (address in targets) {
                if (!route.canSendTo(address, discoveryPort)) continue
                try { socket.send(DatagramPacket(data, data.size, address, discoveryPort)) }
                catch (_: IOException) { }
            }
        }
    }

    private fun scanPacket(open: Boolean) = LanWire.encode(Packet("scan", id = id, name = localName, open = open))

    private fun acceptPresence(datagram: DatagramPacket, link: LanRoute, socket: DatagramSocket) {
        val address = datagram.address as? Inet4Address ?: return
        if (datagram.length > LanWire.maxDatagram || datagram.port != discoveryPort || !link.allows(address)) return
        val packet = try { LanWire.decode(datagram.data, datagram.length) } catch (_: IOException) { return }
        val remoteId = packet.id?.takeIf { LanWire.isId(it) && it != id } ?: return
        val name = LanWire.name(packet.name) ?: return
        val port = packet.port?.takeIf { it in 1..65535 } ?: return
        val open = packet.open ?: return
        if (packet.t != "device" && (packet.t != "invite" || packet.value != id)) return
        val destination = LanDestination(Endpoint(remoteId, address, port), link)
        val device = Computer(NearbyDevice(remoteId, name), destination, open, SystemClock.elapsedRealtime())
        val updated = synchronized(gate) {
            if (closed || datagrams[link] !== socket) return
            if (computers.size >= 64 && remoteId !in computers && remoteId !in trust.devices) return
            val previous = computers.put(remoteId, device)
            if (packet.t == "invite" && pairingOpen && attempt == null && trust.devices[remoteId]?.revoked != false) {
                invitation = device
                true
            } else {
                previous?.device != device.device || previous?.open != open
            }
        }
        if (updated) changed()
    }

    private fun expireNearby(now: Long) {
        val expired = synchronized(gate) {
            val removed = computers.values.removeAll { now - it.seenAt >= 11_000 }
            val staleInvite = invitation?.let { now - it.seenAt >= 20_000 } == true
            if (staleInvite) invitation = null
            removed || staleInvite
        }
        if (expired) changed()
    }

    private fun scheduleReconnects(routes: List<LanRoute>) = synchronized(gate) {
        if (closed) return@synchronized
        for (device in trust.devices.values) {
            if (device.id in dialing) continue
            val advertised = computers[device.id]?.destination?.takeIf { it.route in routes }
            val endpoints = listOfNotNull(advertised?.endpoint, device.endpoint)
            val destinations = routes.destinations(endpoints, advertised)
            if (destinations.isEmpty()) continue
            dialing.add(device.id)
            workers.execute { runPeer(device.id, destinations, saved = device) }
        }
    }

    private fun canDial(destination: LanDestination): Boolean {
        val (endpoint, link) = destination
        return link.allows(endpoint.address) && link in usableRoutes() && link.canSendTo(endpoint.address, endpoint.port)
    }

    private fun runPeer(id: String, destinations: List<LanDestination>, request: Attempt? = null, saved: SavedDevice? = null) {
        var result: String? = "unreachable"
        try {
            for (destination in destinations) {
                val (endpoint, link) = destination
                if (closed || request?.decision?.isDone == true) break
                val beforeDial = synchronized(gate) { observedRoutes }
                if (!canDial(destination)) continue
                var authenticated = false
                try {
                    val socket = link.openTcpSocket()
                    socket.use { tcp ->
                        val connection = PeerSocket(destination, tcp)
                        synchronized(gate) {
                            if (closed || request?.decision?.isDone == true) throw IOException("LocalBridge connection canceled")
                            // Route removal and connection registration share the same lock.
                            if (isBlocked(link) || observedRoutes != beforeDial && link !in observedRoutes)
                                throw IOException("LocalBridge route changed")
                            connections[id] = connection
                        }
                        try {
                            if (!canDial(destination)) throw IOException("LocalBridge route changed")
                            LanConnectionLog.state("connect_attempt")
                            tcp.connect(InetSocketAddress(endpoint.address, endpoint.port), 3_000)
                            tcp.tcpNoDelay = true
                            tcp.soTimeout = 8_000
                            identity.wrap(tcp, endpoint).use { tls ->
                                tls.startHandshake()
                                authenticated = true
                                val channel = Channel(tls)
                                result = if (request != null) pair(channel, endpoint, request, connection)
                                    else resume(channel, endpoint, checkNotNull(saved), connection)
                            }
                        } finally {
                            endPeer(id, connection, "transport_ended")
                        }
                    }
                    break
                } catch (_: SSLHandshakeException) {
                    result = "identity"
                } catch (_: GeneralSecurityException) {
                    result = "identity"
                } catch (_: IOException) {
                    if (authenticated) { result = "pairEnded"; break }
                } catch (_: ExecutionException) {
                    result = "pairEnded"
                    break
                } catch (_: TimeoutException) {
                    result = "pairEnded"
                    break
                } catch (_: RejectedExecutionException) {
                    break
                }
            }
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
        } finally {
            val notify = synchronized(gate) {
                dialing.remove(id)
                val pairingEnded = request != null && attempt === request
                if (pairingEnded) {
                    attempt = null
                    issue = result
                }
                pairingEnded
            }
            discoveryWake.offer(Unit)
            if (notify) changed()
        }
    }

    private fun endPeer(id: String, connection: PeerSocket, reason: String, requireExpired: Boolean = false) {
        val wasOnline = synchronized(gate) {
            if (connections[id] !== connection) return
            if (requireExpired && SystemClock.elapsedRealtime() < connection.pongDeadline) return
            connections.remove(id)
            codeLinks.remove(id)
            companionPeers.remove(id)
            textReady.remove(id)
            online.remove(id)
        }
        connection.socket.closeQuietly()
        LanConnectionLog.state("session_ended reason=$reason was_online=$wasOnline")
        if (wasOnline) changed()
    }

    private fun pair(channel: Channel, endpoint: Endpoint, attempt: Attempt, connection: PeerSocket): String? {
        channel.write(Packet("pair", name = localName))
        val opening = channel.read()
        if (opening.t == "denied") return "unavailable"
        val serverName = LanWire.name(opening.name) ?: return "pairEnded"
        val serverCommit = opening.value?.takeIf(LanWire::isId) ?: return "pairEnded"
        if (opening.t != "commit") return "pairEnded"
        val nonce = ByteArray(32).also(SecureRandom()::nextBytes)
        channel.write(Packet("commit", value = LanWire.hex(LanWire.pairHash("commit/client", endpoint.id, id, nonce))))
        val reveal = channel.read()
        val serverNonce = reveal.value?.takeIf(LanWire::isId)?.let(LanWire::bytes) ?: return "pairEnded"
        if (reveal.t != "reveal" || !MessageDigest.isEqual(LanWire.bytes(serverCommit),
                LanWire.pairHash("commit/server", endpoint.id, id, serverNonce))) return "identity"
        channel.write(Packet("reveal", value = LanWire.hex(nonce)))

        val comparison = LanWire.pairHash("compare", endpoint.id, id, serverNonce, nonce)
        val digits = (ByteBuffer.wrap(comparison).int.toLong() and 0xffffffffL) % 1_000_000
        val device = SavedDevice(endpoint.id, serverName,
            LanWire.hex(LanWire.pairHash("association", endpoint.id, id, serverNonce, nonce)), endpoint)
        channel.timeout(92_000)
        val remote = CompletableFuture.supplyAsync({
            channel.read().let { it.t == "decision" && it.allow == true }
        }, workers)
        remote.whenComplete { allow, error -> if (error != null || allow != true) attempt.decision.complete(false) }
        synchronized(gate) { attempt.prompt = PairingPrompt(attempt.requestId, serverName, String.format(Locale.ROOT, "%06d", digits)) }
        changed()
        val allow = attempt.decision.get(90, TimeUnit.SECONDS)
        channel.write(Packet("decision", allow = allow))
        if (!allow || !remote.get(90, TimeUnit.SECONDS)) return "pairEnded"

        try {
            synchronized(gate) {
                if (attempt.canceled) return "pairEnded"
                trust.put(device)
            }
        }
        catch (_: IOException) { return "storage" }
        channel.timeout(8_000)
        channel.write(Packet("save"))
        active(channel, device, connection, attempt)
        return null
    }

    private fun resume(channel: Channel, endpoint: Endpoint, saved: SavedDevice, connection: PeerSocket): String? {
        val device = saved.copy(endpoint = endpoint)
        channel.write(Packet(if (device.revoked) "forget" else "resume", value = device.association))
        active(channel, device, connection)
        return null
    }

    private fun active(channel: Channel, saved: SavedDevice, connection: PeerSocket, request: Attempt? = null) {
        val ready = channel.read()
        if (ready.t == "revoked") { removeMatching(saved); return }
        if (ready.t != "ready" || saved.revoked) throw ProtocolException("LocalBridge session not approved")
        val companionPeer = companion?.let { CompanionPeer(CompanionPair(saved.id, saved.association), channel) }
        synchronized(gate) {
            if (connections[saved.id] !== connection) return
            val latest = trust.devices[saved.id]?.takeIf { it.association == saved.association && !it.revoked } ?: return
            if (latest.endpoint != saved.endpoint) trust.put(latest.copy(endpoint = saved.endpoint))
            connection.pongDeadline = SystemClock.elapsedRealtime() + heartbeatTimeout
            if (companionPeer != null) companionPeers[saved.id] = companionPeer
        }
        LanConnectionLog.state("session_ready")
        channel.timeout(heartbeatTimeout.toInt())
        val supportsFiles = ready.value == "files"
        fun ping(): Packet = Packet("ping", name = TransferText.capability, value = if (supportsFiles) "files" else null,
            open = true, id = companionPeer?.let { CompanionWire.capability },
            allow = companionPeer?.let { companion?.selected(it.pair) })
        fun sendPing() {
            if (channel.writeIf { if (connection.socket.isClosed) null else ping() })
                LanConnectionLog.heartbeat("ping_sent")
        }
        fun permissions(): DevicePermissions? = synchronized(gate) {
            trust.devices[saved.id]?.takeIf { !closed && !it.revoked && it.association == saved.association }?.permissions
        }
        val link = if (supportsFiles) FileLink(saved.id, saved.association, saved.name, ::permissions, channel::writeFile, channel::close) else null
        var textLink: TextLink? = null
        val expiry = watchdog.scheduleWithFixedDelay({
            endPeer(saved.id, connection, "pong_timeout", requireExpired = true)
        }, 1_000, 1_000, TimeUnit.MILLISECONDS)
        val heartbeat = workers.submit {
            try {
                while (!closed && !connection.socket.isClosed) {
                    Thread.sleep(heartbeatInterval)
                    sendPing()
                }
            } catch (_: IOException) { endPeer(saved.id, connection, "ping_write_failed") }
              catch (_: InterruptedException) { }
        }
        try {
            sendPing()
            if (link != null) files.attach(link)
            discoveryWake.offer(Unit)
            changed()
            while (!closed) {
                val message = channel.readActive(supportsFiles, textLink != null)
                if (synchronized(gate) { connections[saved.id] !== connection }) return
                if (message.file != null) { files.onFrame(checkNotNull(link), message.file); continue }
                val packet = message.packet ?: throw ProtocolException("Missing LocalBridge session message")
                when (packet.t) {
                    "pong" -> {
                        var updated = synchronized(gate) {
                            if (connections[saved.id] !== connection) return
                            val now = SystemClock.elapsedRealtime()
                            if (now >= connection.pongDeadline) {
                                throw SocketTimeoutException("LocalBridge heartbeat expired")
                            }
                            connection.pongDeadline = now + heartbeatTimeout
                            LanConnectionLog.heartbeat("pong_received")
                            val becameOnline = online.add(saved.id)
                            if (request != null && attempt === request) attempt = null
                            if (becameOnline) LanConnectionLog.state("session_online")
                            var capabilityChanged = false
                            if (companionPeer != null) {
                                val supported = packet.id == CompanionWire.capability
                                val grant = packet.name?.takeIf { supported && packet.allow == true && CompanionWire.service(it) != null }
                                capabilityChanged = supported != companionPeer.supported ||
                                    packet.allow != companionPeer.codeAllowed || grant != companionPeer.codeGrant
                                if (capabilityChanged) companionPeer.readyAt = System.currentTimeMillis()
                                companionPeer.supported = supported
                                companionPeer.codeAllowed = packet.allow
                                companionPeer.codeGrant = grant
                            }
                            val codeChanged = if (packet.allow == true && permissions() != null) {
                                if (saved.id in codeLinks) false
                                else { codeLinks[saved.id] = CodeLink(channel); true }
                            } else codeLinks.remove(saved.id) != null
                            becameOnline || capabilityChanged || codeChanged
                        }
                        if (packet.value == TransferText.capability && textLink == null) {
                            val linked = TextLink(saved.id, saved.association, saved.name, { permissions()?.text }, channel::write, channel::close)
                            textLink = linked
                            if (!texts.attach(linked)) return
                            synchronized(gate) {
                                if (connections[saved.id] === connection) textReady.add(saved.id)
                            }
                            updated = true
                        }
                        if (updated) changed()
                    }
                    "text", "textAck" -> {
                        val linked = textLink ?: throw ProtocolException("LocalBridge text capability missing")
                        texts.onPacket(linked, packet)
                    }
                    "companionOffer", "companionAck", "companionCancel", "companionRevoked" -> {
                        val peer = companionPeer?.takeIf { it.supported == true }
                            ?: throw ProtocolException("LocalBridge companion capability missing")
                        if (packet.t == "companionRevoked" && packet == Packet("companionRevoked")) {
                            synchronized(gate) {
                                peer.codeGrant = null
                                peer.codeAllowed = false
                                codeLinks.remove(saved.id)
                            }
                        }
                        companion?.handle(peer, packet)
                    }
                    "revoked" -> { removeMatching(saved); return }
                    else -> throw ProtocolException("Unexpected LocalBridge session message")
                }
            }
        } catch (error: SocketTimeoutException) {
            endPeer(saved.id, connection, "read_timeout")
            throw error
        } finally {
            endPeer(saved.id, connection, "session_closed")
            expiry.cancel(false)
            heartbeat.cancel(true)
            if (link != null) files.detach(link)
            textLink?.let(texts::detach)
        }
    }

    private fun removeMatching(device: SavedDevice) {
        val removed = synchronized(gate) {
            val current = trust.devices[device.id]
            if (current?.association == device.association && (!current.revoked || device.revoked)) {
                val wasCodeTarget = trust.codeTarget?.id == device.id
                trust.remove(device.id)
                if (wasCodeTarget) {
                    codeTargetRevision++
                    codeTargetSince = System.currentTimeMillis()
                    companion?.targetChanged()
                }
                true
            } else false
        }
        if (removed) {
            files.forget(device.id, device.association)
            texts.forget(device.id, device.association)
            discoveryWake.offer(Unit)
        }
        changed()
    }

    override fun close() {
        synchronized(gate) {
            if (closed) return
            closed = true
            datagrams.values.forEach { it.close() }
            datagrams.clear()
            hotspotProbes.values.forEach { it.close() }
            hotspotProbes.clear()
            connections.values.forEach { it.socket.closeQuietly() }
            attempt?.decision?.complete(false)
            watchdog.shutdownNow()
            workers.shutdownNow()
        }
        companion?.close()
        files.close()
        texts.close()
    }

    private fun Socket.closeQuietly() {
        try { close() } catch (_: IOException) { }
    }

    private companion object {
        const val tetherStateChanged = "android.net.conn.TETHER_STATE_CHANGED"
        const val hotspotProbeInterval = 1_000L
        const val discoveryInterval = 3_000L
        const val maxRetryInterval = 30_000L
        const val heartbeatInterval = 3_000L
        const val heartbeatTimeout = 12_000L
    }
}
