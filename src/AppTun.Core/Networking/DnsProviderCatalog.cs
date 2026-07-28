using System.Net;
using System.Net.Sockets;
using AppTun.Core.Configuration;

namespace AppTun.Core.Networking;

public static class DnsProviderCatalog
{
    private static readonly IReadOnlyDictionary<DnsProvider, string[]> Catalog = new Dictionary<DnsProvider, string[]>
    {
        [DnsProvider.Google] = ["8.8.8.8", "8.8.4.4", "2001:4860:4860::8888", "2001:4860:4860::8844"],
        [DnsProvider.Cloudflare] = ["1.1.1.1", "1.0.0.1", "2606:4700:4700::1111", "2606:4700:4700::1001"],
        [DnsProvider.AliDns] = ["223.5.5.5", "223.6.6.6", "2400:3200::1", "2400:3200:baba::1"],
        [DnsProvider.TencentDnsPod] = ["119.29.29.29"]
    };

    public static IReadOnlyList<IPAddress> Resolve(DnsSettings settings)
    {
        if (settings.Provider == DnsProvider.System) return [];
        IEnumerable<string> values = settings.Provider == DnsProvider.Custom
            ? settings.CustomServers
            : Catalog.TryGetValue(settings.Provider, out var known) ? known : throw new InvalidDataException("Unknown DNS provider.");
        var result = new List<IPAddress>();
        foreach (var value in values)
        {
            if (!IPAddress.TryParse(value?.Trim(), out var address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.IsIPv6Multicast || address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes()[0] >= 224)
                throw new InvalidDataException($"Invalid custom DNS server address: {value}");
            if (!result.Contains(address)) result.Add(address);
        }
        if (result.Count == 0) throw new InvalidDataException("At least one custom DNS server address is required.");
        return result;
    }

    public static IPEndPoint Select(DnsSettings settings, AddressFamily family, int sequence)
    {
        var matches = Resolve(settings).Where(x => x.AddressFamily == family).ToArray();
        if (matches.Length == 0) throw new InvalidOperationException($"{settings.Provider} has no configured {family} DNS server.");
        return new IPEndPoint(matches[(int)((uint)sequence % (uint)matches.Length)], 53);
    }
}
