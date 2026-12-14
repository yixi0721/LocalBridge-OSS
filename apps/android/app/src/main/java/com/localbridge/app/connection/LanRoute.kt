package com.localbridge.app.connection

import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import java.io.IOException
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.Proxy
import java.net.Socket
import java.nio.ByteBuffer

internal data class Endpoint(val id: String, val address: Inet4Address, val port: Int)

internal data class LanDestination(val endpoint: Endpoint, val route: LanRoute)

internal data class Ipv4Subnet(val address: Inet4Address, val prefixLength: Int) {
    private val mask = -1 shl (32 - prefixLength)
    private val networkBits = address.bits() and mask
    val broadcast: Inet4Address? get() = if (prefixLength <= 30) ipv4(networkBits or mask.inv()) else null
    val isPrivate: Boolean get() = ipv4(networkBits).isSiteLocalAddress && broadcast?.isSiteLocalAddress == true

    fun contains(peer: Inet4Address): Boolean = (peer.bits() and mask) == networkBits

    fun containsHost(peer: Inet4Address): Boolean = peer.bits() != networkBits && peer != broadcast && contains(peer)

    companion object {
        fun hotspot(address: Inet4Address, prefixLength: Int, broadcast: InetAddress?): Ipv4Subnet? {
            if (prefixLength !in 1..30 || !address.isSiteLocalAddress) return null
            val subnet = Ipv4Subnet(address, prefixLength)
            if (!subnet.isPrivate || !subnet.containsHost(address)) return null
            // Some shared links omit this field. Use the broadcast computed from their subnet.
            if (broadcast != subnet.broadcast && broadcast?.isAnyLocalAddress == false) return null
            return subnet
        }
    }
}

internal sealed class LanRoute(private val addresses: Set<Ipv4Subnet>) {
    open val network: Network? get() = null

    fun allows(address: Inet4Address): Boolean = matchingPrefix(address) != null

    open fun matchingPrefix(address: Inet4Address): Int? {
        val value = address.bits()
        val first = value ushr 24
        if (first == 0 || first == 127 || first >= 224) return null
        return addresses.filter { it.contains(address) }.maxOfOrNull { it.prefixLength }
    }

    fun broadcasts(): List<Inet4Address> = addresses.mapNotNull { it.broadcast }.distinct()

    open fun canSendTo(address: Inet4Address, port: Int): Boolean = true
    abstract fun bindDiscovery(socket: DatagramSocket)
    abstract fun openTcpSocket(): Socket

    data class Managed(override val network: Network, private val subnets: Set<Ipv4Subnet>) : LanRoute(subnets) {
        override fun bindDiscovery(socket: DatagramSocket) {
            socket.bind(InetSocketAddress(0))
            network.bindSocket(socket)
        }

        override fun openTcpSocket(): Socket = network.socketFactory.createSocket()
    }

    data class Hotspot(val interfaceName: String, val interfaceIndex: Int, private val subnet: Ipv4Subnet) : LanRoute(setOf(subnet)) {
        override fun matchingPrefix(address: Inet4Address): Int? =
            subnet.prefixLength.takeIf { address != subnet.address && subnet.containsHost(address) }

        override fun canSendTo(address: Inet4Address, port: Int): Boolean {
            if (address != subnet.broadcast && !allows(address)) return false
            // UDP connect selects the route and source without sending data. Reject routes
            // chosen by a VPN or another interface before sending through a source-bound socket.
            return runCatching {
                DatagramSocket().use { socket ->
                    socket.broadcast = true
                    socket.connect(InetSocketAddress(address, port))
                    socket.localAddress == subnet.address
                }
            }.getOrDefault(false)
        }

        override fun bindDiscovery(socket: DatagramSocket) = bindProbe(socket, 0)

        fun bindProbe(socket: DatagramSocket, port: Int) {
            socket.bind(InetSocketAddress(subnet.address, port))
        }

        override fun openTcpSocket(): Socket {
            val socket = Socket(Proxy.NO_PROXY)
            try {
                socket.bind(InetSocketAddress(subnet.address, 0))
                return socket
            } catch (error: IOException) {
                runCatching { socket.close() }
                throw error
            }
        }
    }

    private data class NetworkState(val network: Network, val capabilities: NetworkCapabilities?, val link: LinkProperties?) {
        fun subnets(): List<Ipv4Subnet> = link?.linkAddresses.orEmpty().mapNotNull { entry ->
            val address = entry.address as? Inet4Address ?: return@mapNotNull null
            if (entry.prefixLength in 1..32) Ipv4Subnet(address, entry.prefixLength) else null
        }

        fun managedRoute(): Managed? {
            val caps = capabilities ?: return null
            // A VPN can also advertise its underlying Wi-Fi or Ethernet transport.
            if (caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN) ||
                !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) ||
                !(caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
                    caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET))) return null
            val subnets = subnets().toSet()
            return if (subnets.isEmpty()) null else Managed(network, subnets)
        }
    }

    companion object {
        @Suppress("DEPRECATION")
        fun available(manager: ConnectivityManager, tetheredInterfaces: Set<String> = emptySet()): List<LanRoute> {
            val active = manager.activeNetwork
            val states = (listOfNotNull(active) + manager.allNetworks).distinct().map { network ->
                NetworkState(network, manager.getNetworkCapabilities(network), manager.getLinkProperties(network))
            }
            val managed = states.mapNotNull(NetworkState::managedRoute)
            if (tetheredInterfaces.isEmpty()) return managed
            val assignedInterfaces = states.mapNotNull { it.link?.interfaceName }.toSet()
            val assignedAddresses = states.flatMap { state -> state.subnets().map { it.address } }.toSet()
            val hotspots = hotspotRoutes(tetheredInterfaces, assignedInterfaces, assignedAddresses)
            return managed + hotspots
        }

        private fun hotspotRoutes(
            tetheredInterfaces: Set<String>, assignedInterfaces: Set<String>, assignedAddresses: Set<Inet4Address>,
        ): List<Hotspot> {
            // Some Android builds hide interface information from apps. Managed routes still work.
            return (tetheredInterfaces - assignedInterfaces).flatMap { interfaceName ->
                runCatching {
                    val iface = NetworkInterface.getByName(interfaceName) ?: return@runCatching emptyList()
                    if (!iface.isUp || iface.isLoopback || iface.isPointToPoint) return@runCatching emptyList()
                    iface.interfaceAddresses.mapNotNull { entry ->
                        val address = entry.address as? Inet4Address ?: return@mapNotNull null
                        if (address in assignedAddresses) return@mapNotNull null
                        val subnet = Ipv4Subnet.hotspot(address, entry.networkPrefixLength.toInt(), entry.broadcast)
                            ?: return@mapNotNull null
                        Hotspot(iface.name, iface.index, subnet)
                    }
                }.getOrNull().orEmpty()
            }.distinct()
        }
    }
}

internal fun List<LanRoute>.destinations(endpoints: List<Endpoint>, preferred: LanDestination? = null): List<LanDestination> {
    val matching = endpoints.flatMap { endpoint ->
        mapNotNull { route -> route.matchingPrefix(endpoint.address)?.let { prefix -> route to prefix } }
            .sortedByDescending { it.second }
            .map { (route, _) -> LanDestination(endpoint, route) }
    }
    // A reply received on this link is stronger evidence than matching IPv4 prefixes on multiple links.
    return (listOfNotNull(preferred?.takeIf { it in matching }) + matching).distinct()
}

private fun InetAddress.bits(): Int = ByteBuffer.wrap(address).int

private fun ipv4(bits: Int): Inet4Address =
    InetAddress.getByAddress(ByteBuffer.allocate(4).putInt(bits).array()) as Inet4Address

internal fun literalAddress(value: String): Inet4Address? {
    val parts = value.split('.')
    if (parts.size != 4) return null
    val bytes = parts.map { part ->
        part.toIntOrNull()?.takeIf { it in 0..255 && part == it.toString() }?.toByte() ?: return null
    }.toByteArray()
    return InetAddress.getByAddress(bytes) as Inet4Address
}

internal fun pairingEndpoints(content: String): List<Endpoint> {
    val prefix = "localbridge://pair/v1/"
    if (content.length > 256 || !content.startsWith(prefix)) return emptyList()
    val parts = content.removePrefix(prefix).split('/')
    if (parts.size != 3) return emptyList()
    val port = parts[0].toIntOrNull()?.takeIf { it in 1..65535 && parts[0] == it.toString() } ?: return emptyList()
    val id = parts[1].takeIf(LanWire::isId) ?: return emptyList()
    val addresses = parts[2].split(',')
    if (addresses.size > 8) return emptyList()
    return addresses.map { Endpoint(id, literalAddress(it) ?: return emptyList(), port) }
}
