using System.Collections.Concurrent;
using System.Net;

namespace AppTun.Core.Networking;

internal sealed class DnsRequestTracker
{
    private const int MaximumEntries = 1024;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<RequestKey, RequestState> _requests = new();
    private readonly ConcurrentQueue<RequestKey> _order = new();
    private int _count, _orderCount;

    public bool Track(ReadOnlySpan<byte> payload, IPEndPoint upstream, IPEndPoint original)
    {
        if (!DnsIdentity.TryRead(payload, out var identity)) return false;
        var key = new RequestKey(identity, upstream);
        var replacement = new RequestState(original, DateTime.UtcNow + Lifetime);
        while (true)
        {
            if (_requests.TryGetValue(key, out var current))
            {
                if (_requests.TryUpdate(key, replacement, current)) break;
            }
            else if (_requests.TryAdd(key, replacement))
            {
                Interlocked.Increment(ref _count);
                break;
            }
        }
        _order.Enqueue(key);
        Interlocked.Increment(ref _orderCount);
        Trim();
        return true;
    }

    public bool TryResolve(ReadOnlySpan<byte> payload, IPEndPoint upstream, out IPEndPoint original)
    {
        original = default!;
        if (!DnsIdentity.TryRead(payload, out var identity)) return false;
        var key = new RequestKey(identity, upstream);
        if (!_requests.TryRemove(key, out var state)) return false;
        Interlocked.Decrement(ref _count);
        if (state.ExpiresAt < DateTime.UtcNow) return false;
        original = state.Original;
        return true;
    }

    private void Trim()
    {
        var now = DateTime.UtcNow;
        while (_order.TryPeek(out var key) && (Volatile.Read(ref _orderCount) > MaximumEntries * 2 || Volatile.Read(ref _count) > MaximumEntries || !_requests.TryGetValue(key, out var state) || state.ExpiresAt < now))
        {
            if (_order.TryDequeue(out key)) Interlocked.Decrement(ref _orderCount);
            if (_requests.TryGetValue(key, out state) && (state.ExpiresAt < now || Volatile.Read(ref _count) > MaximumEntries) && _requests.TryRemove(key, out _))
                Interlocked.Decrement(ref _count);
        }
    }

    private readonly record struct RequestKey(DnsIdentity Identity, IPEndPoint Upstream);
    private sealed record RequestState(IPEndPoint Original, DateTime ExpiresAt);

    private readonly record struct DnsIdentity(ushort TransactionId, ulong NameHash, ushort Type, ushort Class)
    {
        public static bool TryRead(ReadOnlySpan<byte> packet, out DnsIdentity identity)
        {
            identity = default;
            if (packet.Length < 12 || ReadUInt16(packet, 4) == 0) return false;
            var offset = 12;
            if (!TryHashName(packet, ref offset, out var nameHash) || offset + 4 > packet.Length) return false;
            identity = new(ReadUInt16(packet, 0), nameHash, ReadUInt16(packet, offset), ReadUInt16(packet, offset + 2));
            return true;
        }

        private static bool TryHashName(ReadOnlySpan<byte> packet, ref int offset, out ulong hash)
        {
            const ulong offsetBasis = 14_695_981_039_346_656_037;
            const ulong prime = 1_099_511_628_211;
            hash = offsetBasis;
            var cursor = offset;
            var jumped = false;
            var steps = 0;
            while (steps++ < 128)
            {
                if (cursor >= packet.Length) return false;
                var length = packet[cursor++];
                if (length == 0)
                {
                    if (!jumped) offset = cursor;
                    hash = (hash ^ 0) * prime;
                    return true;
                }
                if ((length & 0xC0) == 0xC0)
                {
                    if (cursor >= packet.Length) return false;
                    var pointer = ((length & 0x3F) << 8) | packet[cursor++];
                    if (pointer >= packet.Length) return false;
                    if (!jumped) offset = cursor; cursor = pointer; jumped = true; continue;
                }
                if ((length & 0xC0) != 0 || cursor + length > packet.Length) return false;
                hash = (hash ^ length) * prime;
                for (var index = 0; index < length; index++)
                {
                    var value = packet[cursor + index];
                    if (value is >= (byte)'A' and <= (byte)'Z') value += 32;
                    hash = (hash ^ value) * prime;
                }
                cursor += length;
            }
            return false;
        }
        private static ushort ReadUInt16(ReadOnlySpan<byte> bytes, int offset) => (ushort)((bytes[offset] << 8) | bytes[offset + 1]);
    }
}
