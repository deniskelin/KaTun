using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace AppTun.Core.Networking;

/// <summary>
/// Caches IP-to-hostname mappings from observed DNS responses and bounded background
/// reverse-DNS lookups without blocking the data path.
/// </summary>
internal sealed class HostnameResolverCache : IDisposable
{
    private const int MaximumEntries = 2_048;
    private const int MaximumConcurrentPtrLookups = 4;
    private static readonly TimeSpan PositiveTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan NegativeTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PtrTimeout = TimeSpan.FromMilliseconds(1500);

    private readonly ConcurrentDictionary<IPAddress, CacheEntry> _cache = new();
    private readonly ConcurrentDictionary<IPAddress, byte> _inFlight = new();
    private readonly ConcurrentQueue<IPAddress> _order = new();
    private readonly SemaphoreSlim _lookupGate = new(MaximumConcurrentPtrLookups, MaximumConcurrentPtrLookups);
    private readonly object _lifecycleGate = new();
    private CancellationTokenSource _sessionCts = new();
    private int _disposed;

    public void RecordDnsResponse(ReadOnlySpan<byte> payload)
    {
        if (Volatile.Read(ref _disposed) != 0 || payload.Length < 12) return;
        if ((payload[2] & 0x80) == 0 || (payload[3] & 0x0F) != 0) return;

        var questionCount = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(4, 2));
        var answerCount = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(6, 2));
        if (questionCount == 0 || answerCount == 0) return;

        var offset = 12;
        if (!TryReadDomainName(payload, ref offset, out var questionName) ||
            offset + 4 > payload.Length)
            return;
        offset += 4;

        for (var q = 1; q < questionCount; q++)
        {
            if (!TrySkipDomainName(payload, ref offset) || offset + 4 > payload.Length)
                return;
            offset += 4;
        }

        if (string.IsNullOrEmpty(questionName)) return;

        var count = Math.Min((int)answerCount, 32);
        var expiresAt = DateTime.UtcNow + PositiveTtl;
        for (var i = 0; i < count; i++)
        {
            if (!TrySkipDomainName(payload, ref offset) || offset + 10 > payload.Length)
                return;

            var recordType = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset, 2));
            var recordClass = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset + 2, 2));
            var dataLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset + 8, 2));
            offset += 10;

            if (offset + dataLength > payload.Length) return;

            if (recordClass == 1 &&
                ((recordType == 1 && dataLength == 4) || (recordType == 28 && dataLength == 16)))
            {
                var address = NormalizeAddress(new IPAddress(payload.Slice(offset, dataLength)));
                if (!NetworkUtilities.IsLoopbackOrLan(address))
                    Store(address, questionName, expiresAt);
            }

            offset += dataLength;
        }
    }

    public string? ResolveCachedOrQueue(IPAddress? address)
    {
        if (address is null || Volatile.Read(ref _disposed) != 0) return null;
        var normalized = NormalizeAddress(address);
        var now = DateTime.UtcNow;

        if (_cache.TryGetValue(normalized, out var entry))
        {
            if (entry.ExpiresAt > now)
                return entry.HostName;
        }

        if (NetworkUtilities.IsLoopbackOrLan(normalized))
            return null;

        if (_inFlight.TryAdd(normalized, 0))
        {
            CancellationToken token;
            lock (_lifecycleGate)
            {
                token = Volatile.Read(ref _disposed) == 0
                    ? _sessionCts.Token
                    : CancellationToken.None;
            }

            if (token.CanBeCanceled)
                _ = LookupPtrAsync(normalized, token);
            else
                _inFlight.TryRemove(normalized, out _);
        }

        return entry?.HostName;
    }

    public void Reset()
    {
        lock (_lifecycleGate)
        {
            var previous = _sessionCts;
            _sessionCts = new CancellationTokenSource();
            previous.Cancel();
            previous.Dispose();
        }
        _cache.Clear();
        _inFlight.Clear();
        while (_order.TryDequeue(out _)) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_lifecycleGate)
        {
            _sessionCts.Cancel();
            _sessionCts.Dispose();
        }
        _lookupGate.Dispose();
    }

    private async Task LookupPtrAsync(IPAddress address, CancellationToken sessionToken)
    {
        var acquired = false;
        try
        {
            await _lookupGate.WaitAsync(sessionToken).ConfigureAwait(false);
            acquired = true;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            timeoutCts.CancelAfter(PtrTimeout);

            var entry = await Dns.GetHostEntryAsync(address.ToString(), timeoutCts.Token).ConfigureAwait(false);
            var host = NormalizeHostname(entry.HostName);
            if (!string.IsNullOrEmpty(host) && !IPAddress.TryParse(host, out _))
                Store(address, host, DateTime.UtcNow + PositiveTtl);
            else
                Store(address, null, DateTime.UtcNow + NegativeTtl);
        }
        catch (OperationCanceledException) when (sessionToken.IsCancellationRequested) { }
        catch
        {
            if (!sessionToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                Store(address, null, DateTime.UtcNow + NegativeTtl);
        }
        finally
        {
            if (acquired)
            {
                try { _lookupGate.Release(); } catch (ObjectDisposedException) { }
            }
            _inFlight.TryRemove(address, out _);
        }
    }

    private void Store(IPAddress address, string? hostName, DateTime expiresAt)
    {
        var entry = new CacheEntry(hostName, expiresAt);
        if (_cache.TryAdd(address, entry))
        {
            _order.Enqueue(address);
            Trim();
        }
        else
        {
            _cache[address] = entry;
        }
    }

    private void Trim()
    {
        while (_cache.Count > MaximumEntries && _order.TryDequeue(out var oldest))
            _cache.TryRemove(oldest, out _);
    }

    private static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static string? NormalizeHostname(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim().TrimEnd('.');
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static bool TrySkipDomainName(ReadOnlySpan<byte> packet, ref int offset)
    {
        var cursor = offset;
        var steps = 0;
        while (steps++ < 128)
        {
            if (cursor >= packet.Length) return false;
            var length = packet[cursor++];
            if (length == 0)
            {
                offset = cursor;
                return true;
            }
            if ((length & 0xC0) == 0xC0)
            {
                if (cursor >= packet.Length) return false;
                offset = cursor + 1;
                return true;
            }
            if ((length & 0xC0) != 0 || cursor + length > packet.Length) return false;
            cursor += length;
        }
        return false;
    }

    private static bool TryReadDomainName(ReadOnlySpan<byte> packet, ref int offset, out string name)
    {
        name = string.Empty;
        var cursor = offset;
        var jumped = false;
        var jumps = 0;
        var steps = 0;
        var builder = new StringBuilder(64);

        while (steps++ < 128)
        {
            if (cursor >= packet.Length) return false;
            var length = packet[cursor++];
            if (length == 0)
            {
                if (!jumped) offset = cursor;
                name = builder.ToString();
                return true;
            }
            if ((length & 0xC0) == 0xC0)
            {
                if (cursor >= packet.Length || ++jumps > 16) return false;
                var pointer = ((length & 0x3F) << 8) | packet[cursor++];
                if (pointer >= packet.Length) return false;
                if (!jumped) offset = cursor;
                cursor = pointer;
                jumped = true;
                continue;
            }
            if ((length & 0xC0) != 0 || cursor + length > packet.Length || builder.Length + length + 1 > 255)
                return false;
            if (builder.Length > 0) builder.Append('.');
            builder.Append(Encoding.ASCII.GetString(packet.Slice(cursor, length)).ToLowerInvariant());
            cursor += length;
        }

        return false;
    }

    private sealed record CacheEntry(string? HostName, DateTime ExpiresAt);
}
