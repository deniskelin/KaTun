using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using AppTun.Core.Configuration;

namespace AppTun.Core.Networking;

public static class LocalProxyEndpointCatalog
{
    private const int MaximumPacBytes = 256 * 1024;
    private static readonly HttpClient PacClient = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly Regex PacProxyPattern = new(
        @"\b(?:PROXY|HTTPS|SOCKS5?|SOCKS)\s+([^\s;""',]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(200));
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

    /// <summary>
    /// Parses a local PAC file referenced by the current user's AutoConfigURL setting.
    /// Remote HTTP(S) PAC documents are handled by <see cref="DiscoverPacEndpointsAsync"/>.
    /// </summary>
    public static IReadOnlySet<IPEndPoint> DiscoverPacEndpoints()
    {
        var result = new HashSet<IPEndPoint>();
        try
        {
            var url = ReadAutoConfigUrl();
            if (string.IsNullOrWhiteSpace(url)) return result;
            string? localPath = null;
            if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) localPath = uri.LocalPath;
            }
            else if (!url.Contains("://", StringComparison.Ordinal) && File.Exists(url))
            {
                localPath = url;
            }
            if (localPath is null || !File.Exists(localPath)) return result;
            var info = new FileInfo(localPath);
            if (info.Length is <= 0 or > MaximumPacBytes) return result;
            AddPacScriptEndpoints(File.ReadAllText(localPath), result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UriFormatException or
                                       System.Security.SecurityException or ArgumentException)
        {
            // PAC discovery is an optional compatibility aid.
        }
        return result;
    }

    public static async Task<IReadOnlySet<IPEndPoint>> DiscoverPacEndpointsAsync(
        CancellationToken cancellationToken = default)
    {
        var result = new HashSet<IPEndPoint>();
        string? url;
        try { url = ReadAutoConfigUrl(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return result;
        }
        if (string.IsNullOrWhiteSpace(url)) return result;
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return DiscoverPacEndpoints();
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var response = await PacClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return result;
            if (response.Content.Headers.ContentLength is > MaximumPacBytes) return result;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            var buffer = new char[MaximumPacBytes];
            var read = 0;
            while (read < buffer.Length)
            {
                var chunk = await reader.ReadAsync(buffer.AsMemory(read, buffer.Length - read), timeout.Token)
                    .ConfigureAwait(false);
                if (chunk == 0) break;
                read += chunk;
            }
            AddPacScriptEndpoints(new string(buffer, 0, read), result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or
                                       OperationCanceledException or UriFormatException)
        {
            // PAC fetching must never block filtering.
        }
        return result;
    }

    private static void AddPacScriptEndpoints(string script, ISet<IPEndPoint> endpoints)
    {
        try
        {
            foreach (Match match in PacProxyPattern.Matches(script))
            {
                var value = match.Groups[1].Value;
                if (TryParseHostPort(value, out var host, out var port) &&
                    TryGetLoopbackAddress(host, out var address))
                    endpoints.Add(new IPEndPoint(address, port));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Ignore malformed or pathological PAC scripts.
        }
    }

    private static string? ReadAutoConfigUrl()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Internet Settings",
            writable: false);
        return key?.GetValue("AutoConfigURL") as string;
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
