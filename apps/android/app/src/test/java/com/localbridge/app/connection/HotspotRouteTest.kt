package com.localbridge.app.connection

import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.net.ServerSocket
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class HotspotRouteTest {
    @Test fun hotspotUsesActualPrefixForBroadcastAndPeerSelection() {
        val source = address("10.34.72.21")
        val subnet = checkNotNull(Ipv4Subnet.hotspot(source, 27, address("10.34.72.31")))
        val route = LanRoute.Hotspot("fixture", 7, subnet)
        assertEquals(listOf(address("10.34.72.31")), route.broadcasts())
        assertTrue(route.allows(address("10.34.72.12")))
        assertFalse(route.allows(source))
        assertFalse(route.allows(address("10.34.72.0")))
        assertFalse(route.allows(address("10.34.72.31")))
        assertFalse(route.allows(address("10.34.72.33")))
        assertFalse(route.allows(address("10.35.72.12")))

        val changed = LanRoute.Hotspot("fixture", 7, Ipv4Subnet(address("172.28.3.22"), 16))
        val previousEndpoint = Endpoint("fixture", address("10.34.72.12"), 42000)
        val newEndpoint = previousEndpoint.copy(address = address("172.28.7.42"), port = 42001)
        assertEquals(listOf(LanDestination(newEndpoint, changed)), listOf(changed).destinations(listOf(previousEndpoint, newEndpoint)))
        assertNotEquals(route, changed)
    }

    @Test fun reconstructsMissingBroadcastAndRejectsInvalidSubnets() {
        val source = address("172.20.4.5")
        assertNull(Ipv4Subnet.hotspot(source, 24, address("172.20.5.255")))
        assertEquals(address("172.20.4.255"), Ipv4Subnet.hotspot(source, 24, null)?.broadcast)
        assertNull(Ipv4Subnet.hotspot(source, 11, null))
        assertNull(Ipv4Subnet.hotspot(source, 32, null))
        assertNull(Ipv4Subnet.hotspot(address("12.10.42.5"), 24, null))
        assertNull(Ipv4Subnet.hotspot(address("127.0.0.5"), 24, null))
    }

    @Test fun hotspotChecksSystemSourceAndBindsProbeDiscoveryAndTcpToLocalAddress() {
        val source = address("127.0.0.1")
        val peer = address("127.0.0.2")
        // Loopback exercises the real socket operations without requiring an external host.
        // Interface discovery rejects loopback before a route can be constructed in the app.
        val route = LanRoute.Hotspot("fixture", 1, Ipv4Subnet(source, 24))
        val otherSource = LanRoute.Hotspot("fixture", 1, Ipv4Subnet(address("127.0.0.3"), 24))
        DatagramSocket(null).use { socket ->
            route.bindDiscovery(socket)
            assertEquals(source, socket.localAddress)
            assertTrue(socket.localPort > 0)
        }
        DatagramSocket(null).use { socket ->
            route.bindProbe(socket, 0)
            assertEquals(source, socket.localAddress)
        }
        ServerSocket(0, 1, peer).use { server ->
            server.soTimeout = 3_000
            assertTrue(route.canSendTo(peer, server.localPort))
            assertFalse(otherSource.canSendTo(peer, server.localPort))
            route.openTcpSocket().use { socket ->
                socket.connect(InetSocketAddress(peer, server.localPort), 3_000)
                server.accept().use { incoming -> assertEquals(source, incoming.inetAddress) }
            }
        }
    }

    @Test fun probeRequiresExactAnonymousV1MessageAndPadding() {
        val bytes = """{"t":"probe","v":1}""".padEnd(LanWire.hotspotProbeSize).toByteArray(Charsets.US_ASCII)
        assertTrue(LanWire.isHotspotProbe(bytes.copyOf(bytes.size + 1), bytes.size))
        assertFalse(LanWire.isHotspotProbe(bytes, bytes.size - 1))
        assertFalse(LanWire.isHotspotProbe(bytes, bytes.size + 1))
        val identified = """{"t":"probe","v":1,"id":"extra"}""".padEnd(bytes.size).toByteArray(Charsets.US_ASCII)
        assertFalse(LanWire.isHotspotProbe(identified, identified.size))
        bytes[bytes.lastIndex] = 1
        assertFalse(LanWire.isHotspotProbe(bytes, bytes.size))
    }

    private fun address(value: String) = checkNotNull(literalAddress(value))
}
