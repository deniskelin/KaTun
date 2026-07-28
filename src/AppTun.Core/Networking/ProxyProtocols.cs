using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AppTun.Core.Configuration;

namespace AppTun.Core.Networking;

public sealed record ProxyCredentials(string Username, string Password);
public sealed record Socks5CommandReply(string Host, int Port);

public static class Socks5Protocol
{
    public static async Task NegotiateAsync(Stream stream, ProxyCredentials? credentials, CancellationToken cancellationToken)
    {
        var offer = credentials is null ? new byte[] { 5, 1, 0 } : new byte[] { 5, 2, 0, 2 };
        await stream.WriteAsync(offer, cancellationToken);
        var response = new byte[2];
        await StreamIO.ReadExactlyAsync(stream, response, cancellationToken);
        if (response[0] != 5) throw new IOException("SOCKS server returned an invalid version.");
        if (response[1] == 0xFF) throw new UnauthorizedAccessException("SOCKS server rejected all authentication methods.");
        if (response[1] == 2)
        {
            if (credentials is null) throw new UnauthorizedAccessException("SOCKS server requires username/password authentication.");
            var user = Encoding.UTF8.GetBytes(credentials.Username); var password = Encoding.UTF8.GetBytes(credentials.Password);
            if (user.Length is 0 or > 255 || password.Length > 255) throw new ArgumentException("SOCKS credentials must encode to 1-255 bytes.");
            var request = new byte[3 + user.Length + password.Length];
            request[0] = 1; request[1] = (byte)user.Length; user.CopyTo(request, 2); request[2 + user.Length] = (byte)password.Length; password.CopyTo(request, 3 + user.Length);
            await stream.WriteAsync(request, cancellationToken);
            await StreamIO.ReadExactlyAsync(stream, response, cancellationToken);
            if (response[0] != 1 || response[1] != 0) throw new UnauthorizedAccessException("SOCKS username/password authentication failed.");
        }
        else if (response[1] != 0) throw new IOException($"SOCKS server selected unsupported authentication method {response[1]}.");
    }

    public static async Task<Socks5CommandReply> SendCommandAsync(Stream stream, byte command, string host, int port, CancellationToken cancellationToken)
    {
        var address = EncodeAddress(host, port, command == 3);
        var request = new byte[3 + address.Length]; request[0] = 5; request[1] = command; address.CopyTo(request, 3);
        await stream.WriteAsync(request, cancellationToken);
        var header = new byte[4]; await StreamIO.ReadExactlyAsync(stream, header, cancellationToken);
        if (header[0] != 5 || header[2] != 0) throw new IOException("SOCKS server returned an invalid command response.");
        if (header[1] != 0) throw new SocketException(MapSocksError(header[1]));
        var bound = await ReadAddressAsync(stream, header[3], cancellationToken);
        return bound;
    }

    public static byte[] EncodeAddress(string host, int port, bool allowZeroPort = false)
    {
        if (port < (allowZeroPort ? 0 : 1) || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (IPAddress.TryParse(host, out var ip)) return EncodeAddress(ip, port, allowZeroPort);
        var address = Encoding.ASCII.GetBytes(host);
        if (address.Length is 0 or > 255) throw new ArgumentException("SOCKS host name must be 1-255 ASCII bytes.");
        var result = new byte[1 + 1 + address.Length + 2]; result[0] = 3; result[1] = (byte)address.Length;
        address.CopyTo(result, 2); BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(2 + address.Length), (ushort)port); return result;
    }

    public static byte[] EncodeAddress(IPAddress address, int port, bool allowZeroPort = false)
    {
        if (port < (allowZeroPort ? 0 : 1) || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var addressLength = address.AddressFamily == AddressFamily.InterNetwork ? 4 : address.AddressFamily == AddressFamily.InterNetworkV6 ? 16 : throw new ArgumentException("SOCKS requires an IPv4 or IPv6 address.", nameof(address));
        var result = new byte[1 + addressLength + 2];
        result[0] = addressLength == 4 ? (byte)1 : (byte)4;
        if (!address.TryWriteBytes(result.AsSpan(1, addressLength), out var written) || written != addressLength)
            throw new ArgumentException("Could not encode the SOCKS address.", nameof(address));
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(1 + addressLength), (ushort)port);
        return result;
    }

    private static async Task<Socks5CommandReply> ReadAddressAsync(Stream stream, byte type, CancellationToken cancellationToken)
    {
        int length;
        if (type == 1) length = 4; else if (type == 4) length = 16; else if (type == 3) { var size = new byte[1]; await StreamIO.ReadExactlyAsync(stream, size, cancellationToken); length = size[0]; } else throw new IOException("SOCKS server returned an invalid address type.");
        var bytes = new byte[length + 2]; await StreamIO.ReadExactlyAsync(stream, bytes, cancellationToken);
        var host = type == 3 ? Encoding.ASCII.GetString(bytes, 0, length) : new IPAddress(bytes.AsSpan(0, length)).ToString();
        return new(host, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(length)));
    }
    private static int MapSocksError(byte error) => error switch { 2 => 10013, 3 => 10051, 4 => 10065, 5 => 10061, 6 => 10060, 7 => 10045, 8 => 10047, _ => 10022 };
}

public static class HttpConnectProtocol
{
    public static async Task NegotiateAsync(Stream stream, string host, int port, ProxyCredentials? credentials, CancellationToken cancellationToken)
    {
        var authority = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
        var auth = credentials is null ? "" : $"Proxy-Authorization: Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials.Username + ":" + credentials.Password))}\r\n";
        var bytes = Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\nProxy-Connection: Keep-Alive\r\n{auth}\r\n");
        await stream.WriteAsync(bytes, cancellationToken);
        var header = await ReadHeaderAsync(stream, cancellationToken);
        var firstLine = header.Split("\r\n", 2, StringSplitOptions.None)[0];
        var parts = firstLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !parts[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase) || !int.TryParse(parts[1], out var status)) throw new IOException("HTTP proxy returned an invalid response.");
        if (status is < 200 or >= 300) throw new HttpRequestException($"HTTP CONNECT failed with status {status}.");
    }
    private static async Task<string> ReadHeaderAsync(Stream stream, CancellationToken cancellationToken)
    {
        var bytes = new List<byte>(256);
        var one = new byte[1];
        while (bytes.Count < 32768)
        {
            await StreamIO.ReadExactlyAsync(stream, one, cancellationToken); bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes[^4] == 13 && bytes[^3] == 10 && bytes[^2] == 13 && bytes[^1] == 10) return Encoding.ASCII.GetString(bytes.ToArray());
        }
        throw new IOException("HTTP proxy response headers exceeded 32 KiB.");
    }
}

public sealed class ProxyConnector(ProxySettings settings, string password, TimeSpan timeout)
{
    public async Task<TcpClient> ConnectAsync(string destinationHost, int destinationPort, CancellationToken cancellationToken = default)
    {
        ValidateHost(settings.Host);
        if (destinationPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(destinationPort));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeoutCts.CancelAfter(timeout);
        var client = new TcpClient(AddressFamily.InterNetworkV6); client.Client.DualMode = true;
        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, timeoutCts.Token);
            var credentials = string.IsNullOrEmpty(settings.Username) ? null : new ProxyCredentials(settings.Username, password);
            if (settings.Protocol == ProxyProtocol.Socks5) { await Socks5Protocol.NegotiateAsync(client.GetStream(), credentials, timeoutCts.Token); await Socks5Protocol.SendCommandAsync(client.GetStream(), 1, destinationHost, destinationPort, timeoutCts.Token); }
            else await HttpConnectProtocol.NegotiateAsync(client.GetStream(), destinationHost, destinationPort, credentials, timeoutCts.Token);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    public static void ValidateHost(string host)
    {
        ConfigValidator.ValidateProxyHost(host);
    }

    public static void ValidateLoopback(string host) => ValidateHost(host);
}
