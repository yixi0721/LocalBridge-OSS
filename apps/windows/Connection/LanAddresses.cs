using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LocalBridge.Windows.Connection;

internal readonly record struct DiscoveryGateway(IPAddress Address, int InterfaceIndex);

internal static class LanAddresses
{
    internal readonly record struct Link(IPAddress Address, int PrefixLength, int Index);

    public static IPAddress[] Advertised() => Links().Select(link => link.Address).Distinct().Take(8).ToArray();

    public static bool IsLocal(IPAddress address, IPAddress? destination = null, int? interfaceIndex = null) =>
        IsLocal(address, destination, interfaceIndex, Links());

    internal static bool IsLocal(IPAddress address, IPAddress? destination, int? interfaceIndex, IEnumerable<Link> links)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        if (IPAddress.IsLoopback(address))
            return (destination is null || IPAddress.IsLoopback(destination)) &&
                (interfaceIndex is null || interfaceIndex == NetworkInterface.LoopbackInterfaceIndex);
        if (!IsUnicast(address)) return false;
        return links.Any(link => (destination is null || destination.Equals(link.Address)) &&
            (interfaceIndex is null || interfaceIndex == link.Index) && SameSubnet(link, address));
    }

    public static DiscoveryGateway[] HotspotGateways()
    {
        var gateways = new HashSet<DiscoveryGateway>();
        foreach (var (type, properties, index) in IPv4Adapters())
        {
            if (type != NetworkInterfaceType.Wireless80211 || !IsHardwareInterface(index)) continue;
            var links = IPv4Links(properties, index, preferredOnly: true).ToArray();
            var nextHops = properties.GatewayAddresses.Select(gateway => gateway.Address);
            gateways.UnionWith(OnLinkGateways(links, nextHops));
        }
        return gateways.ToArray();
    }

    internal static IEnumerable<DiscoveryGateway> OnLinkGateways(IEnumerable<Link> links, IEnumerable<IPAddress> nextHops)
    {
        foreach (var gateway in nextHops.Where(gateway => gateway.AddressFamily == AddressFamily.InterNetwork))
        {
            var peer = Value(gateway);
            foreach (var link in links)
            {
                if (link.PrefixLength is < 1 or > 30 || !SameSubnet(link, gateway)) continue;
                var local = Value(link.Address);
                var hostMask = uint.MaxValue >> link.PrefixLength;
                var network = local & ~hostMask;
                var broadcast = network | hostMask;
                // Android hotspot addresses use private IPv4 subnets with usable host addresses.
                if (!IsPrivate(network) || !IsPrivate(broadcast) || local == network || local == broadcast ||
                    peer == network || peer == broadcast || peer == local) continue;
                yield return new(gateway, link.Index);
            }
        }
    }

    private static bool IsUnicast(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork &&
        address.GetAddressBytes()[0] is > 0 and < 224;

    private static bool IsPrivate(uint address) => address >> 24 == 10 || address >> 20 == 0xac1 || address >> 16 == 0xc0a8;

    private static bool SameSubnet(Link link, IPAddress address) => link.PrefixLength is > 0 and <= 32 &&
        (Value(address) ^ Value(link.Address)) >>> (32 - link.PrefixLength) == 0;

    private static uint Value(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    private static IEnumerable<Link> IPv4Links(IPInterfaceProperties properties, int index, bool preferredOnly = false) =>
        properties.UnicastAddresses
            .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork && address.PrefixLength is > 0 and <= 32 &&
                (!preferredOnly || address.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred))
            .Select(address => new Link(address.Address, address.PrefixLength, index));

    private static IEnumerable<Link> Links() => IPv4Adapters()
        .SelectMany(adapter => IPv4Links(adapter.Properties, adapter.Index));

    private static IEnumerable<(NetworkInterfaceType Type, IPInterfaceProperties Properties, int Index)> IPv4Adapters()
    {
        NetworkInterface[] adapters;
        try
        {
            adapters = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            yield break;
        }

        foreach (var adapter in adapters.OrderByDescending(adapter => adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211))
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4) ||
                adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp) continue;
            IPInterfaceProperties properties;
            int index;
            try
            {
                properties = adapter.GetIPProperties();
                index = properties.GetIPv4Properties().Index;
            }
            catch (NetworkInformationException)
            {
                continue;
            }
            if (index > 0) yield return (adapter.NetworkInterfaceType, properties, index);
        }
    }

    private static bool IsHardwareInterface(int index)
    {
        var row = new InterfaceRow { Index = (uint)index };
        const byte hardwareInterface = 1;
        return GetIfEntry2(ref row) == 0 && (row.Flags & hardwareInterface) != 0;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIfEntry2(ref InterfaceRow row);

    // Windows MIB_IF_ROW2, including the inline buffers written by IP Helper.
    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceRow
    {
        public ulong Luid;
        public uint Index;
        public Guid InterfaceGuid;
        public InterfaceName Alias;
        public InterfaceName Description;
        public uint PhysicalAddressLength;
        public HardwareAddress PhysicalAddress;
        public HardwareAddress PermanentPhysicalAddress;
        public uint Mtu;
        public uint Type;
        public uint TunnelType;
        public uint MediaType;
        public uint PhysicalMediumType;
        public uint AccessType;
        public uint DirectionType;
        public byte Flags;
        public uint OperStatus;
        public uint AdminStatus;
        public uint MediaConnectState;
        public Guid NetworkGuid;
        public uint ConnectionType;
        public InterfaceStatistics Statistics;
    }

    [InlineArray(257)]
    private struct InterfaceName { private ushort _character; }

    [InlineArray(32)]
    private struct HardwareAddress { private byte _octet; }

    [InlineArray(20)]
    private struct InterfaceStatistics { private ulong _value; }
}
