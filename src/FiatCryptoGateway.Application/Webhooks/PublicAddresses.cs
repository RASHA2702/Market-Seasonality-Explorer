using System.Net;
using System.Net.Sockets;

namespace FiatCryptoGateway.Application.Webhooks;

/// <summary>
/// Tells addresses on the public internet from the ones that only mean something on the gateway's own network. A merchant chooses where
/// its notifications go, and must not be able to make the gateway call what is open to the gateway and to nobody outside: its database,
/// another service next to it, or the address at which a cloud machine finds its own credentials.
/// </summary>
public static class PublicAddresses
{
    // The special-purpose blocks in IANA's registries that are not globally reachable, multicast, and what is reserved.
    private static readonly IPNetwork[] NotPublic =
    [
        IPNetwork.Parse("0.0.0.0/8"),        // this network
        IPNetwork.Parse("10.0.0.0/8"),       // private
        IPNetwork.Parse("100.64.0.0/10"),    // shared behind a carrier's NAT
        IPNetwork.Parse("127.0.0.0/8"),      // this machine
        IPNetwork.Parse("168.63.129.16/32"), // a machine's own host at Azure, although the block is a public one
        IPNetwork.Parse("169.254.0.0/16"),   // this link, and where cloud machines find their credentials
        IPNetwork.Parse("172.16.0.0/12"),    // private
        IPNetwork.Parse("192.0.0.0/24"),     // protocol assignments
        IPNetwork.Parse("192.0.2.0/24"),     // documentation
        IPNetwork.Parse("192.88.99.0/24"),   // 6to4 relays, withdrawn
        IPNetwork.Parse("192.168.0.0/16"),   // private
        IPNetwork.Parse("198.18.0.0/15"),    // benchmarks
        IPNetwork.Parse("198.51.100.0/24"),  // documentation
        IPNetwork.Parse("203.0.113.0/24"),   // documentation
        IPNetwork.Parse("224.0.0.0/4"),      // multicast
        IPNetwork.Parse("240.0.0.0/4"),      // reserved, and broadcast
        IPNetwork.Parse("2001::/23"),        // protocol assignments, among them Teredo, which carries an IPv4 address
        IPNetwork.Parse("2001:db8::/32"),    // documentation
        IPNetwork.Parse("2002::/16"),        // 6to4, which carries an IPv4 address
        IPNetwork.Parse("3fff::/20"),        // documentation
    ];

    // The only block IPv6 gives out for the public internet. Everything else is this machine, this link, private, or not in use.
    private static readonly IPNetwork PublicIPv6 = IPNetwork.Parse("2000::/3");

    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var plain = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return (plain.AddressFamily == AddressFamily.InterNetwork || PublicIPv6.Contains(plain)) &&
            !NotPublic.Any(network => network.Contains(plain));
    }
}
