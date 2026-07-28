using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace AppTun.Core.Networking;

public sealed record Socks5Datagram(string Host, int Port, byte[] Payload);

public static class Socks5UdpCodec
{
    public static byte[] Encode(string host, int port, ReadOnlySpan<byte> payload)
    {
        var address = Socks5Protocol.EncodeAddress(host, port); var result = new byte[3 + address.Length + payload.Length];
        address.CopyTo(result, 3); payload.CopyTo(result.AsSpan(3 + address.Length)); return result;
    }

    public static byte[] Encode(IPEndPoint endpoint, ReadOnlySpan<byte> payload)
    {
        var address = endpoint.Address.IsIPv4MappedToIPv6 ? endpoint.Address.MapToIPv4() : endpoint.Address;
        var addressLength = address.AddressFamily == AddressFamily.InterNetwork ? 4 : address.AddressFamily == AddressFamily.InterNetworkV6 ? 16 : throw new ArgumentException("SOCKS requires an IPv4 or IPv6 endpoint.", nameof(endpoint));
        if (endpoint.Port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(endpoint));
        var result = new byte[3 + 1 + addressLength + 2 + payload.Length];
        result[3] = addressLength == 4 ? (byte)1 : (byte)4;
        if (!address.TryWriteBytes(result.AsSpan(4, addressLength), out var written) || written != addressLength)
            throw new ArgumentException("Could not encode the SOCKS endpoint.", nameof(endpoint));
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4 + addressLength, 2), (ushort)endpoint.Port);
        payload.CopyTo(result.AsSpan(6 + addressLength));
        return result;
    }

    public static Socks5Datagram Decode(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 7 || packet[0] != 0 || packet[1] != 0) throw new InvalidDataException("Invalid SOCKS5 UDP reserved field.");
        if (packet[2] != 0) throw new NotSupportedException("Fragmented SOCKS5 UDP datagrams are not supported.");
        var type = packet[3]; var offset = 4; string host;
        if (type == 1) { Ensure(packet, offset, 4 + 2); host = new IPAddress(packet.Slice(offset, 4)).ToString(); offset += 4; }
        else if (type == 4) { Ensure(packet, offset, 16 + 2); host = new IPAddress(packet.Slice(offset, 16)).ToString(); offset += 16; }
        else if (type == 3) { Ensure(packet, offset, 1); var size = packet[offset++]; Ensure(packet, offset, size + 2); host = System.Text.Encoding.ASCII.GetString(packet.Slice(offset, size)); offset += size; }
        else throw new InvalidDataException("Invalid SOCKS5 UDP address type.");
        var port = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2)); offset += 2;
        return new(host, port, packet[offset..].ToArray());
    }
    private static void Ensure(ReadOnlySpan<byte> packet, int offset, int count) { if (offset + count > packet.Length) throw new InvalidDataException("Truncated SOCKS5 UDP datagram."); }
}

public sealed class Socks5UdpAssociation : IAsyncDisposable
{
    private readonly TcpClient _control;
    private readonly UdpClient _udp;
    public IPEndPoint Relay { get; }
    private Socks5UdpAssociation(TcpClient control, UdpClient udp, IPEndPoint relay) { _control = control; _udp = udp; Relay = relay; }

    public static async Task<Socks5UdpAssociation> CreateAsync(string proxyHost, int proxyPort, ProxyCredentials? credentials, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ProxyConnector.ValidateLoopback(proxyHost);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); cts.CancelAfter(timeout);
        var control = new TcpClient(AddressFamily.InterNetworkV6); control.Client.DualMode = true;
        try
        {
            await control.ConnectAsync(proxyHost, proxyPort, cts.Token); await Socks5Protocol.NegotiateAsync(control.GetStream(), credentials, cts.Token);
            var relay = await Socks5Protocol.SendCommandAsync(control.GetStream(), 3, "0.0.0.0", 0, cts.Token);
            if (!IPAddress.TryParse(relay.Host, out var relayAddress)) throw new IOException("SOCKS5 proxy returned a non-IP UDP relay address.");
            if (relayAddress.Equals(IPAddress.Any) || relayAddress.Equals(IPAddress.IPv6Any)) { relayAddress = ((IPEndPoint)control.Client.RemoteEndPoint!).Address; if (relayAddress.IsIPv4MappedToIPv6) relayAddress = relayAddress.MapToIPv4(); }
            if (relay.Port == 0) throw new IOException("SOCKS5 proxy returned an unusable UDP relay port."); var relayEndpoint = new IPEndPoint(relayAddress, relay.Port);
            var udp = new UdpClient(relayEndpoint.AddressFamily); udp.Connect(relayEndpoint); return new(control, udp, relayEndpoint);
        }
        catch { control.Dispose(); throw; }
    }
    public async ValueTask SendAsync(string host, int port, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) => await _udp.SendAsync(Socks5UdpCodec.Encode(host, port, payload.Span), cancellationToken);
    public async ValueTask SendAsync(IPEndPoint endpoint, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) => await _udp.SendAsync(Socks5UdpCodec.Encode(endpoint, payload.Span), cancellationToken);
    public async Task<Socks5Datagram> ReceiveAsync(CancellationToken cancellationToken) => Socks5UdpCodec.Decode((await _udp.ReceiveAsync(cancellationToken)).Buffer);
    public ValueTask DisposeAsync() { _udp.Dispose(); _control.Dispose(); return ValueTask.CompletedTask; }
}
