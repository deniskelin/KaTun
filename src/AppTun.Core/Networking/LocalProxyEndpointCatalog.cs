using System.Net;
using Microsoft.Win32;
using AppTun.Core.Configuration;

namespace AppTun.Core.Networking;

public static class LocalProxyEndpointCatalog
{
    public static bool IsServerEndpoint(ServerProfile server, IPEndPoint endpoint)
    {
        return server.Port == endpoint.Port &&
               TryGetLoopbackAddress(server.Host, out var address) &&
               address.Equals(endpoint.Address);
    }

    public static IReadOnlySet<IPEndPoint> Discover(IEnumerable<ServerProfile> servers)
    {
        var result = new HashSet<IPEndPoint>();
        foreach (var server in servers)
        {
            if (TryGetLoopbackAddress(server.Host, out var address))
                result.Add(new IPEndPoint(address, server.Port));
        }

        AddWindowsProxyEndpoints(result);
        return result;
    }

    private static void AddWindowsProxyEndpoints(ISet<IPEndPoint> endpoints)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings",
                writable: false);
            if (key?.GetValue("ProxyEnable") is not int enabled || enabled == 0) return;
            if (key.GetValue("ProxyServer") is not string proxyServer) return;

            foreach (var entry in proxyServer.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var value = entry;
                var separator = value.IndexOf('=');
                if (separator >= 0) value = value[(separator + 1)..];
                if (!TryParseHostPort(value, out var host, out var port) ||
                    !TryGetLoopbackAddress(host, out var address)) continue;
                endpoints.Add(new IPEndPoint(address, port));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Proxy discovery is an optional compatibility aid. It must never prevent
            // normal filtering from starting when the registry is inaccessible.
        }
    }

    private static bool TryParseHostPort(string value, out string host, out int port)
    {
        host = "";
        port = 0;
        value = value.Trim();
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) value = value[7..];
        if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) value = value[8..];

        if (value.StartsWith('['))
        {
            var closing = value.IndexOf(']');
            if (closing < 0 || closing + 1 >= value.Length || value[closing + 1] != ':') return false;
            host = value[1..closing];
            return int.TryParse(value[(closing + 2)..], out port) && port is > 0 and <= 65_535;
        }

        var separator = value.LastIndexOf(':');
        if (separator <= 0 || separator == value.Length - 1) return false;
        host = value[..separator];
        return int.TryParse(value[(separator + 1)..], out port) && port is > 0 and <= 65_535;
    }

    private static bool TryGetLoopbackAddress(string host, out IPAddress address)
    {
        if (IPAddress.TryParse(host, out address!) && IPAddress.IsLoopback(address)) return true;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            address = IPAddress.Loopback;
            return true;
        }
        address = IPAddress.None;
        return false;
    }
}
