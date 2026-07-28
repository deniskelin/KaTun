using System.Buffers;
using System.Net;
using System.Net.Sockets;

namespace AppTun.Core.Networking;

public static class NetworkUtilities
{
    public static bool IsLoopbackOrLan(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!address.TryWriteBytes(b, out var written) || written != b.Length) return true;
            return b[0] == 10 || b[0] == 127 || b[0] >= 224 || (b[0] == 100 && b[1] is >= 64 and <= 127) || (b[0] == 169 && b[1] == 254) || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 198 && b[1] is 18 or 19);
        }
        Span<byte> v6 = stackalloc byte[16];
        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast ||
               !address.TryWriteBytes(v6, out var v6Written) || v6Written != v6.Length || (v6[0] & 0xFE) == 0xFC;
    }
}

public static class DuplexPump
{
    public static async Task RunAsync(TcpClient left, TcpClient right, Action<int, int>? transferred, TimeSpan idleTimeout, CancellationToken cancellationToken)
    {
        if (idleTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(idleTimeout));
        var leftStream = left.GetStream(); var rightStream = right.GetStream();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); linked.CancelAfter(idleTimeout);
        using var registration = linked.Token.Register(() => { left.Dispose(); right.Dispose(); });
        async Task Copy(Stream source, Stream destination, TcpClient destinationClient, bool upload)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
            try
            {
                while (true)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(0, 32 * 1024), linked.Token); if (read == 0) break;
                    await destination.WriteAsync(buffer.AsMemory(0, read), linked.Token); transferred?.Invoke(upload ? read : 0, upload ? 0 : read); linked.CancelAfter(idleTimeout);
                }
                try { destinationClient.Client?.Shutdown(SocketShutdown.Send); } catch (SocketException) { } catch (ObjectDisposedException) { }
            }
            catch (Exception ex) when (linked.IsCancellationRequested && ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
            catch { linked.Cancel(); throw; }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        await Task.WhenAll(Copy(leftStream, rightStream, right, true), Copy(rightStream, leftStream, left, false));
        cancellationToken.ThrowIfCancellationRequested();
    }
}
