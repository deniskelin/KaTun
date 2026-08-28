using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AppTun.Core.Networking;

public sealed record LocalProxyRelayResult(TcpClient Upstream, string Protocol, string Host, int Port);

/// <summary>
/// Accepts a connection that was originally opened to a local HTTP or SOCKS5
/// proxy, extracts its real destination, and lets the runtime replace that
/// proxy hop with the selected upstream server.
/// </summary>
public static class LocalProxyRelay
{
    private const int MaximumHttpHeaderBytes = 32 * 1024;

    public static async Task<LocalProxyRelayResult> EstablishAsync(
        TcpClient client,
        ProxyConnector connector,
        CancellationToken cancellationToken)
    {
        var stream = client.GetStream();
        var first = new byte[1];
        await StreamIO.ReadExactlyAsync(stream, first, cancellationToken);

        return first[0] switch
        {
            5 => await EstablishSocks5Async(stream, connector, first[0], cancellationToken),
            _ => await EstablishHttpAsync(stream, connector, first, cancellationToken)
        };
    }

    private static async Task<LocalProxyRelayResult> EstablishHttpAsync(
        NetworkStream clientStream,
        ProxyConnector connector,
        byte[] firstByte,
        CancellationToken cancellationToken)
    {
        var header = await ReadHttpHeaderAsync(clientStream, firstByte, cancellationToken);
        var requestLine = header.Split("\r\n", 2, StringSplitOptions.None)[0];
        var parts = requestLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase) ||
            !TryParseAuthority(parts[1], out var host, out var port))
        {
            await WriteAsciiAsync(clientStream,
                "HTTP/1.1 405 Method Not Allowed\r\nConnection: close\r\n\r\n",
                cancellationToken);
            throw new IOException("The local HTTP proxy request was not an HTTP CONNECT request.");
        }

        try
        {
            var upstream = await connector.ConnectAsync(host, port, cancellationToken);
            await WriteAsciiAsync(clientStream,
                "HTTP/1.1 200 Connection Established\r\n\r\n",
                cancellationToken);
            return new(upstream, "HTTP CONNECT", host, port);
        }
        catch
        {
            try
            {
                await WriteAsciiAsync(clientStream,
                    "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n",
                    cancellationToken);
            }
            catch { }
            throw;
        }
    }

    private static async Task<LocalProxyRelayResult> EstablishSocks5Async(
        NetworkStream clientStream,
        ProxyConnector connector,
        byte version,
        CancellationToken cancellationToken)
    {
        if (version != 5) throw new IOException("The local proxy request used an unsupported SOCKS version.");
        var methodCount = new byte[1];
        await StreamIO.ReadExactlyAsync(clientStream, methodCount, cancellationToken);
        if (methodCount[0] == 0)
        {
            await WriteBytesAsync(clientStream, [5, 0xFF], cancellationToken);
            throw new IOException("The local SOCKS5 proxy request did not offer any authentication methods.");
        }

        var methods = new byte[methodCount[0]];
        await StreamIO.ReadExactlyAsync(clientStream, methods, cancellationToken);
        if (!methods.Contains((byte)0))
        {
            await WriteBytesAsync(clientStream, [5, 0xFF], cancellationToken);
            throw new UnauthorizedAccessException("The local SOCKS5 proxy request requires unsupported authentication.");
        }

        await WriteBytesAsync(clientStream, [5, 0], cancellationToken);
        var requestHeader = new byte[4];
        await StreamIO.ReadExactlyAsync(clientStream, requestHeader, cancellationToken);
        if (requestHeader[0] != 5 || requestHeader[2] != 0)
            throw new IOException("The local SOCKS5 proxy request was invalid.");

        if (requestHeader[1] != 1)
        {
            await WriteSocksReplyAsync(clientStream, 7, cancellationToken);
            throw new NotSupportedException("The local SOCKS5 proxy request was not CONNECT.");
        }

        var destination = await ReadSocksAddressAsync(clientStream, requestHeader[3], cancellationToken);
        try
        {
            var upstream = await connector.ConnectAsync(destination.Host, destination.Port, cancellationToken);
            await WriteSocksReplyAsync(clientStream, 0, cancellationToken);
            return new(upstream, "SOCKS5", destination.Host, destination.Port);
        }
        catch
        {
            try { await WriteSocksReplyAsync(clientStream, 1, cancellationToken); }
            catch { }
            throw;
        }
    }

    private static async Task<string> ReadHttpHeaderAsync(
        NetworkStream stream,
        byte[] firstByte,
        CancellationToken cancellationToken)
    {
        var bytes = new List<byte>(512);
        bytes.AddRange(firstByte);
        var one = new byte[1];
        while (bytes.Count < MaximumHttpHeaderBytes)
        {
            await StreamIO.ReadExactlyAsync(stream, one, cancellationToken);
            bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes[^4] == 13 && bytes[^3] == 10 && bytes[^2] == 13 && bytes[^1] == 10)
                return Encoding.ASCII.GetString(bytes.ToArray());
        }
        throw new IOException("The local HTTP proxy request headers exceeded 32 KiB.");
    }

    private static async Task<(string Host, int Port)> ReadSocksAddressAsync(
        NetworkStream stream,
        byte addressType,
        CancellationToken cancellationToken)
    {
        string host;
        if (addressType == 1)
        {
            var bytes = new byte[4];
            await StreamIO.ReadExactlyAsync(stream, bytes, cancellationToken);
            host = new IPAddress(bytes).ToString();
        }
        else if (addressType == 3)
        {
            var length = new byte[1];
            await StreamIO.ReadExactlyAsync(stream, length, cancellationToken);
            if (length[0] == 0) throw new IOException("The local SOCKS5 proxy request contained an empty host name.");
            var bytes = new byte[length[0]];
            await StreamIO.ReadExactlyAsync(stream, bytes, cancellationToken);
            host = Encoding.ASCII.GetString(bytes);
        }
        else if (addressType == 4)
        {
            var bytes = new byte[16];
            await StreamIO.ReadExactlyAsync(stream, bytes, cancellationToken);
            host = new IPAddress(bytes).ToString();
        }
        else
        {
            throw new IOException("The local SOCKS5 proxy request used an invalid address type.");
        }

        var portBytes = new byte[2];
        await StreamIO.ReadExactlyAsync(stream, portBytes, cancellationToken);
        var port = BinaryPrimitives.ReadUInt16BigEndian(portBytes);
        if (port == 0) throw new IOException("The local SOCKS5 proxy request used an invalid port.");
        return (host, port);
    }

    private static bool TryParseAuthority(string authority, out string host, out int port)
    {
        host = "";
        port = 0;
        authority = authority.Trim();
        if (authority.Length == 0 || authority.Any(char.IsWhiteSpace)) return false;

        if (authority[0] == '[')
        {
            var closing = authority.IndexOf(']');
            if (closing < 0 || closing + 1 >= authority.Length || authority[closing + 1] != ':') return false;
            host = authority[1..closing];
            return IPAddress.TryParse(host, out _) && int.TryParse(authority[(closing + 2)..], out port) && port is > 0 and <= 65_535;
        }

        var separator = authority.LastIndexOf(':');
        if (separator <= 0 || separator == authority.Length - 1) return false;
        host = authority[..separator];
        return int.TryParse(authority[(separator + 1)..], out port) && port is > 0 and <= 65_535;
    }

    private static async Task WriteSocksReplyAsync(NetworkStream stream, byte result, CancellationToken cancellationToken) =>
        await WriteBytesAsync(stream, [5, result, 0, 1, 0, 0, 0, 0, 0, 0], cancellationToken);

    private static Task WriteAsciiAsync(NetworkStream stream, string value, CancellationToken cancellationToken) =>
        WriteBytesAsync(stream, Encoding.ASCII.GetBytes(value), cancellationToken);

    private static async Task WriteBytesAsync(NetworkStream stream, byte[] value, CancellationToken cancellationToken) =>
        await stream.WriteAsync(value, cancellationToken);
}
