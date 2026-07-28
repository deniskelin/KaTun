using System.Net;
using System.Net.Sockets;
using System.Text;
using AppTun.Core.Configuration;
using AppTun.Core.Logging;
using AppTun.Core.Networking;

namespace AppTun.WinUI.Services;

internal sealed class Socks5AuthRelay : IDisposable
{
    private readonly ILogService _logs;
    private readonly ProxySettings _settings;
    private readonly string _password;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);
    private Task _acceptTask = Task.CompletedTask;
    private int _connectionId;
    private int _totalConnections;
    private int _activeConnections;
    private bool _disposed;

    public int LocalPort => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public Socks5AuthRelay(ILogService logs, ProxySettings settings, string password)
    {
        _logs = logs;
        _settings = settings;
        _password = password;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            _listener.Start();
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Error, "Socks5Relay", $"Failed to bind relay listener: {ex.Message}");
            throw;
        }
    }

    public void Start()
    {
        _logs.Write(AppLogLevel.Information, "Socks5Relay", $"Listening on 127.0.0.1:{LocalPort} for proxy {_settings.Host}:{_settings.Port}");
        _acceptTask = AcceptLoopAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _listener.Stop();
        try { _acceptTask.GetAwaiter().GetResult(); } catch { }
        var active = Interlocked.CompareExchange(ref _activeConnections, 0, 0);
        if (active > 0)
            _logs.Write(AppLogLevel.Information, "Socks5Relay", $"Relay stopped with {active} active connections");
        else
            _logs.Write(AppLogLevel.Information, "Socks5Relay", $"Relay stopped, {_totalConnections} total connections handled");
        _cts.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                var id = Interlocked.Increment(ref _connectionId);
                Interlocked.Increment(ref _totalConnections);
                Interlocked.Increment(ref _activeConnections);
                _ = HandleConnectionAsync(client, id);
            }
        }
        catch (OperationCanceledException)
        {
            _logs.Write(AppLogLevel.Trace, "Socks5Relay", "Accept loop cancelled");
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Error, "Socks5Relay", $"Accept loop terminated: {ex.Message}");
        }
    }

    private async Task HandleConnectionAsync(TcpClient localClient, int id)
    {
        try
        {
            _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] Accepted from {localClient.Client.RemoteEndPoint}");
            using var local = localClient;
            var localStream = local.GetStream();

            var firstByte = new byte[1];
            await ReadExactlyAsync(localStream, firstByte, _cts.Token);

            if (firstByte[0] == 5)
            {
                // SOCKS5 — version already read, continue with remaining handshake
                await ReadLocalHandshakeAfterVersion(localStream, id, _cts.Token);
                var (command, destHost, destPort) = await ReadSocksCommand(localStream, id, _cts.Token);

                if (command == 1)
                {
                    _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] CONNECT {destHost}:{destPort}");
                    await HandleConnectAsync(localStream, id, destHost, destPort, _cts.Token);
                }
                else if (command == 3)
                {
                    _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] UDP ASSOCIATE");
                    await HandleUdpAssociateAsync(localStream, id, _cts.Token);
                }
                else
                {
                    _logs.Write(AppLogLevel.Warning, "Socks5Relay", $"[conn {id}] Unsupported command 0x{command:X2}");
                    await localStream.WriteAsync(new byte[] { 5, 7, 0, 1, 0, 0, 0, 0, 0, 0 }, _cts.Token);
                }
            }
            else
            {
                // HTTP CONNECT — first byte is 'C' from "CONNECT"
                _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] HTTP detected");
                await HandleHttpConnectAsync(localStream, firstByte[0], id, _cts.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Warning, "Socks5Relay", $"[conn {id}] Error: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _activeConnections);
        }
    }

    private async Task ReadLocalHandshakeAfterVersion(NetworkStream stream, int id, CancellationToken ct)
    {
        var nmethods = new byte[1];
        await ReadExactlyAsync(stream, nmethods, ct);
        var methods = new byte[nmethods[0]];
        await ReadExactlyAsync(stream, methods, ct);
        if (!methods.Contains((byte)0))
        {
            _logs.Write(AppLogLevel.Warning, "Socks5Relay", $"[conn {id}] No acceptable auth method");
            await stream.WriteAsync(new byte[] { 5, 0xFF }, ct);
            throw new InvalidOperationException("No acceptable auth method");
        }
        await stream.WriteAsync(new byte[] { 5, 0 }, ct);
        _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] Local handshake OK");
    }

    private static async Task<(byte command, string host, int port)> ReadSocksCommand(NetworkStream stream, int id, CancellationToken ct)
    {
        var head = new byte[4];
        await ReadExactlyAsync(stream, head, ct);
        var addrType = head[3];
        int addrLen;
        if (addrType == 1) addrLen = 4;
        else if (addrType == 4) addrLen = 16;
        else if (addrType == 3)
        {
            var lenBuf = new byte[1];
            await ReadExactlyAsync(stream, lenBuf, ct);
            addrLen = lenBuf[0];
        }
        else throw new InvalidDataException($"Invalid SOCKS address type {addrType}");
        var addrBytes = new byte[addrLen];
        await ReadExactlyAsync(stream, addrBytes, ct);
        string host;
        if (addrType == 1) host = new IPAddress(addrBytes).ToString();
        else if (addrType == 4) host = new IPAddress(addrBytes).ToString();
        else host = System.Text.Encoding.ASCII.GetString(addrBytes);
        var portBytes = new byte[2];
        await ReadExactlyAsync(stream, portBytes, ct);
        var port = (portBytes[0] << 8) | portBytes[1];
        return (head[1], host, port);
    }

    private async Task HandleConnectAsync(NetworkStream localStream, int id, string destHost, int destPort, CancellationToken ct)
    {
        using var targetClient = new TcpClient(AddressFamily.InterNetworkV6);
        targetClient.Client.DualMode = true;
        try
        {
            await targetClient.ConnectAsync(_settings.Host, _settings.Port, ct);
            _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] Connected to proxy");
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Warning, "Socks5Relay", $"[conn {id}] Proxy unreachable: {ex.Message}");
            await localStream.WriteAsync(new byte[] { 5, 4, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
            throw;
        }

        var targetStream = targetClient.GetStream();
        var credentials = new ProxyCredentials(_settings.Username, _password);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_timeout);
            await Socks5Protocol.NegotiateAsync(targetStream, credentials, timeoutCts.Token);
            _logs.Write(AppLogLevel.Information, "Socks5Relay", $"[conn {id}] Proxy auth OK");
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Warning, "Socks5Relay", $"[conn {id}] Proxy auth failed: {ex.Message}");
            await localStream.WriteAsync(new byte[] { 5, 1, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
            throw;
        }

        Socks5CommandReply proxyReply;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_timeout);
            proxyReply = await Socks5Protocol.SendCommandAsync(targetStream, 1, destHost, destPort, timeoutCts.Token);
            _logs.Write(AppLogLevel.Information, "Socks5Relay", $"[conn {id}] Proxy CONNECT bound to {proxyReply.Host}:{proxyReply.Port}");
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Warning, "Socks5Relay", $"[conn {id}] Proxy CONNECT rejected: {ex.Message}");
            await localStream.WriteAsync(new byte[] { 5, 5, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
            throw;
        }

        var boundReply = Socks5Protocol.EncodeAddress(proxyReply.Host, proxyReply.Port);
        var replyBytes = new byte[3 + boundReply.Length];
        replyBytes[0] = 5; replyBytes[1] = 0;
        boundReply.CopyTo(replyBytes, 3);
        await localStream.WriteAsync(replyBytes, ct);
        _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] Reply sent to local");
        _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] TCP pipe started");
        await PipeAsync(localStream, targetStream, id, ct);
    }

    private async Task HandleHttpConnectAsync(NetworkStream localStream, byte firstByte, int id, CancellationToken ct)
    {
        var header = await ReadHttpHeader(localStream, firstByte, ct);
        var firstLine = header.Split("\r\n", 2, StringSplitOptions.None)[0];
        var parts = firstLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !parts[0].StartsWith("CONNECT", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected HTTP CONNECT request");

        var authority = parts[1];
        var colonIndex = authority.LastIndexOf(':');
        if (colonIndex < 0) throw new InvalidDataException("Invalid CONNECT authority");
        var destHost = authority[..colonIndex];
        if (!int.TryParse(authority[(colonIndex + 1)..], out var destPort))
            throw new InvalidDataException("Invalid CONNECT port");

        _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] HTTP CONNECT {destHost}:{destPort}");

        using var targetClient = new TcpClient(AddressFamily.InterNetworkV6);
        targetClient.Client.DualMode = true;
        try
        {
            await targetClient.ConnectAsync(_settings.Host, _settings.Port, ct);
            _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] Connected to proxy");
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Warning, "Socks5Relay", $"[conn {id}] Proxy unreachable: {ex.Message}");
            await localStream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\n\r\n"), ct);
            throw;
        }

        var targetStream = targetClient.GetStream();
        var credentials = new ProxyCredentials(_settings.Username, _password);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_timeout);
            await Socks5Protocol.NegotiateAsync(targetStream, credentials, timeoutCts.Token);
            _logs.Write(AppLogLevel.Information, "Socks5Relay", $"[conn {id}] Proxy auth OK");
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Warning, "Socks5Relay", $"[conn {id}] Proxy auth failed: {ex.Message}");
            await localStream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 407 Proxy Authentication Required\r\n\r\n"), ct);
            throw;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_timeout);
            var reply = await Socks5Protocol.SendCommandAsync(targetStream, 1, destHost, destPort, timeoutCts.Token);
            _logs.Write(AppLogLevel.Information, "Socks5Relay", $"[conn {id}] Proxy CONNECT bound to {reply.Host}:{reply.Port}");
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Warning, "Socks5Relay", $"[conn {id}] Proxy CONNECT rejected: {ex.Message}");
            await localStream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 504 Gateway Timeout\r\n\r\n"), ct);
            throw;
        }

        await localStream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"), ct);
        _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] HTTP reply sent to local");
        _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] TCP pipe started");
        await PipeAsync(localStream, targetStream, id, ct);
    }

    private async Task<string> ReadHttpHeader(NetworkStream stream, byte firstByte, CancellationToken ct)
    {
        var bytes = new List<byte>(512) { firstByte };
        var one = new byte[1];
        while (bytes.Count < 32768)
        {
            await ReadExactlyAsync(stream, one, ct);
            bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes[^4] == 13 && bytes[^3] == 10 && bytes[^2] == 13 && bytes[^1] == 10)
                return Encoding.ASCII.GetString(bytes.ToArray());
        }
        throw new IOException("HTTP request header exceeded 32 KiB.");
    }

    private async Task HandleUdpAssociateAsync(NetworkStream localStream, int id, CancellationToken ct)
    {
        Socks5UdpAssociation association;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_timeout);
            var credentials = new ProxyCredentials(_settings.Username, _password);
            association = await Socks5UdpAssociation.CreateAsync(_settings.Host, _settings.Port, credentials, _timeout, timeoutCts.Token);
            _logs.Write(AppLogLevel.Information, "Socks5Relay", $"[conn {id}] UDP relay to proxy at {association.Relay}");
        }
        catch (Exception ex)
        {
            _logs.Write(AppLogLevel.Warning, "Socks5Relay", $"[conn {id}] UDP relay failed: {ex.Message}");
            await localStream.WriteAsync(new byte[] { 5, 1, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
            throw;
        }

        using var localUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var localPort = ((IPEndPoint)localUdp.Client.LocalEndPoint!).Port;
        _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] Local UDP on 127.0.0.1:{localPort}");

        await localStream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, (byte)(localPort >> 8), (byte)localPort }, ct);
        _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] UDP reply sent to local");
        _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] UDP pipe started");

        var pipeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var upPkts = 0;
        var downPkts = 0;
        IPEndPoint? lastClientEp = null;

        var upTask = Task.Run(async () =>
        {
            try
            {
                while (!pipeCts.IsCancellationRequested)
                {
                    var result = await localUdp.ReceiveAsync(pipeCts.Token);
                    if (lastClientEp is null || !lastClientEp.Equals(result.RemoteEndPoint))
                    {
                        _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] UDP client EP changed: {result.RemoteEndPoint}");
                        lastClientEp = result.RemoteEndPoint;
                    }
                    var datagram = Socks5UdpCodec.Decode(result.Buffer);
                    await association.SendAsync(datagram.Host, datagram.Port, datagram.Payload, pipeCts.Token);
                    Interlocked.Increment(ref upPkts);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
            catch (Exception ex)
            {
                _logs.Write(AppLogLevel.Warning, "Socks5Relay", $"[conn {id}] Bad UDP datagram: {ex.Message}");
            }
            finally { pipeCts.Cancel(); }
        }, ct);

        var downTask = Task.Run(async () =>
        {
            try
            {
                while (!pipeCts.IsCancellationRequested)
                {
                    var datagram = await association.ReceiveAsync(pipeCts.Token);
                    if (lastClientEp is null) continue;
                    var encoded = Socks5UdpCodec.Encode(datagram.Host, datagram.Port, datagram.Payload);
                    await localUdp.SendAsync(encoded, lastClientEp, pipeCts.Token);
                    Interlocked.Increment(ref downPkts);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
            catch (Exception ex)
            {
                _logs.Write(AppLogLevel.Warning, "Socks5Relay", $"[conn {id}] UDP download error: {ex.Message}");
            }
            finally { pipeCts.Cancel(); }
        }, ct);

        await Task.WhenAny(Task.Delay(Timeout.InfiniteTimeSpan, pipeCts.Token));
        pipeCts.Dispose();
        association.DisposeAsync().AsTask().GetAwaiter().GetResult();

        _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] UDP closed, ↑{upPkts}pkts ↓{downPkts}pkts");
    }

    private async Task PipeAsync(NetworkStream local, NetworkStream target, int id, CancellationToken ct)
    {
        var pipeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long upBytes = 0, downBytes = 0;

        var upTask = Task.Run(async () =>
        {
            try
            {
                var buffer = new byte[8192];
                while (!pipeCts.IsCancellationRequested)
                {
                    var read = await target.ReadAsync(buffer, pipeCts.Token);
                    if (read == 0) { _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] proxy closed"); break; }
                    await local.WriteAsync(buffer.AsMemory(0, read), pipeCts.Token);
                    Interlocked.Add(ref upBytes, read);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
            catch (Exception ex)
            {
                _logs.Write(AppLogLevel.Warning, "Socks5Relay", $"[conn {id}] Upstream error: {ex.Message}");
            }
            finally { pipeCts.Cancel(); }
        }, ct);

        var downTask = Task.Run(async () =>
        {
            try
            {
                var buffer = new byte[8192];
                while (!pipeCts.IsCancellationRequested)
                {
                    var read = await local.ReadAsync(buffer, pipeCts.Token);
                    if (read == 0) { _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] local closed"); break; }
                    await target.WriteAsync(buffer.AsMemory(0, read), pipeCts.Token);
                    Interlocked.Add(ref downBytes, read);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
            catch (Exception ex)
            {
                _logs.Write(AppLogLevel.Warning, "Socks5Relay", $"[conn {id}] Downstream error: {ex.Message}");
            }
            finally { pipeCts.Cancel(); }
        }, ct);

        await Task.WhenAny(Task.Delay(Timeout.InfiniteTimeSpan, pipeCts.Token));
        pipeCts.Dispose();
        _logs.Write(AppLogLevel.Trace, "Socks5Relay", $"[conn {id}] TCP closed, ↓{downBytes}B ↑{upBytes}B");
    }

    private static async Task ReadExactlyAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), ct);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
    }
}
