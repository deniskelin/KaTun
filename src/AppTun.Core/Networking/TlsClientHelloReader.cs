using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AppTun.Core.Networking;

public sealed record TlsClientHelloReadResult(byte[] Prefix, string? ServerName);

/// <summary>
/// Reads the initial TLS records of a connection and extracts the ClientHello server name.
/// The raw bytes read are returned so that the caller can replay them to the upstream socket.
/// </summary>
public static class TlsClientHelloReader
{
    // A TLS record carries at most 16 KiB, plus record headers. A ClientHello can be split
    // across several handshake records, so allow enough room for a realistic accumulation.
    public const int DefaultMaximumBytes = 32 * 1024;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    private const int RecordHeaderLength = 5;
    private const int HandshakeHeaderLength = 4;
    private const byte HandshakeContentType = 0x16;
    private const byte ClientHelloType = 0x01;
    private const int ServerNameExtension = 0;
    private const int HostNameType = 0;

    public static async Task<TlsClientHelloReadResult> ReadAsync(
        Stream stream,
        int maximumBytes = DefaultMaximumBytes,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maximumBytes < RecordHeaderLength + HandshakeHeaderLength)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        var readTimeout = timeout ?? DefaultTimeout;
        if (readTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        var rented = ArrayPool<byte>.Shared.Rent(maximumBytes);
        var count = 0;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(readTimeout);
            try
            {
                while (count < maximumBytes)
                {
                    var headerStart = count;
                    var headerEnd = Math.Min(maximumBytes, headerStart + RecordHeaderLength);
                    await ReadUntilAsync(headerEnd, timeoutCts.Token);
                    if (count - headerStart < RecordHeaderLength) break;
                    if (rented[headerStart] != HandshakeContentType || rented[headerStart + 1] != 0x03) break;

                    var recordLength = (rented[headerStart + 3] << 8) | rented[headerStart + 4];
                    if (recordLength <= 0) break;
                    var recordEnd = Math.Min(maximumBytes, count + recordLength);
                    await ReadUntilAsync(recordEnd, timeoutCts.Token);

                    TryParseClientHello(rented.AsSpan(0, count), out _, out var complete);
                    if (complete || count < recordEnd) break;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Fall back to the original IP and replay any bytes already read.
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }

            var prefix = rented.AsSpan(0, count).ToArray();
            var serverName = TryGetServerName(prefix);
            return new TlsClientHelloReadResult(prefix, serverName);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        async Task ReadUntilAsync(int target, CancellationToken readCancellationToken)
        {
            while (count < target)
            {
                var read = await stream.ReadAsync(rented.AsMemory(count, target - count), readCancellationToken);
                if (read == 0) return;
                count += read;
            }
        }
    }

    /// <summary>
    /// Parses one or more consecutive TLS records and returns the ClientHello SNI when present.
    /// The handshake message may be split across multiple handshake records.
    /// </summary>
    public static string? TryGetServerName(ReadOnlySpan<byte> data)
    {
        TryParseClientHello(data, out var serverName, out _);
        return serverName;
    }

    private static bool TryParseClientHello(ReadOnlySpan<byte> data, out string? serverName, out bool complete)
    {
        serverName = null;
        complete = false;
        byte[]? rented = null;
        try
        {
            var handshakeLengthTotal = 0;
            var offset = 0;
            while (offset + RecordHeaderLength <= data.Length)
            {
                if (data[offset] != HandshakeContentType || data[offset + 1] != 0x03)
                {
                    complete = true;
                    return true;
                }

                var recordLength = (data[offset + 3] << 8) | data[offset + 4];
                if (recordLength <= 0)
                {
                    complete = true;
                    return true;
                }

                var payloadStart = offset + RecordHeaderLength;
                var payloadEnd = payloadStart + recordLength;
                if (payloadEnd > data.Length) return false;

                rented ??= ArrayPool<byte>.Shared.Rent(Math.Max(data.Length, RecordHeaderLength));
                data.Slice(payloadStart, recordLength).CopyTo(rented.AsSpan(handshakeLengthTotal));
                handshakeLengthTotal += recordLength;
                offset = payloadEnd;

                if (handshakeLengthTotal < HandshakeHeaderLength) continue;
                if (rented[0] != ClientHelloType)
                {
                    complete = true;
                    return true;
                }

                var handshakeLength = (rented[1] << 16) | (rented[2] << 8) | rented[3];
                if (handshakeLength < 34)
                {
                    complete = true;
                    return true;
                }

                if (handshakeLengthTotal < HandshakeHeaderLength + handshakeLength) continue;
                serverName = ReadServerNameFromHandshake(rented.AsSpan(0, HandshakeHeaderLength + handshakeLength));
                complete = true;
                return true;
            }

            return false;
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static string? ReadServerNameFromHandshake(ReadOnlySpan<byte> handshake)
    {
        var end = handshake.Length;
        if (end < HandshakeHeaderLength + 34 + 1) return null;

        var offset = HandshakeHeaderLength + 34;
        if (offset >= end) return null;

        var sessionLength = handshake[offset++];
        if (!TryAdvance(handshake, ref offset, sessionLength, end)) return null;

        if (!TryReadUInt16(handshake, ref offset, end, out var cipherLength)) return null;
        if (cipherLength is <= 0 or > 32_768 || !TryAdvance(handshake, ref offset, cipherLength, end)) return null;

        if (offset >= end) return null;
        var compressionLength = handshake[offset++];
        if (!TryAdvance(handshake, ref offset, compressionLength, end)) return null;

        if (!TryReadUInt16(handshake, ref offset, end, out var extensionsLength)) return null;
        var extensionsEnd = offset + extensionsLength;
        if (extensionsEnd > end) return null;

        while (offset + 4 <= extensionsEnd)
        {
            if (!TryReadUInt16(handshake, ref offset, extensionsEnd, out var extensionType)) return null;
            if (!TryReadUInt16(handshake, ref offset, extensionsEnd, out var extensionLength)) return null;
            var extensionEnd = offset + extensionLength;
            if (extensionEnd > extensionsEnd) return null;

            if (extensionType == ServerNameExtension)
                return ReadServerName(handshake[offset..extensionEnd]);

            offset = extensionEnd;
        }

        return null;
    }

    private static string? ReadServerName(ReadOnlySpan<byte> extension)
    {
        if (extension.Length < 2) return null;
        var listLength = (extension[0] << 8) | extension[1];
        var listEnd = 2 + listLength;
        if (listEnd > extension.Length) return null;

        var offset = 2;
        while (offset + 3 <= listEnd)
        {
            var nameType = extension[offset++];
            var nameLength = (extension[offset] << 8) | extension[offset + 1];
            offset += 2;
            if (nameLength == 0 || offset + nameLength > listEnd) return null;
            if (nameType == HostNameType)
                return NormalizeHostName(Encoding.ASCII.GetString(extension.Slice(offset, nameLength)));
            offset += nameLength;
        }

        return null;
    }

    private static bool TryReadUInt16(ReadOnlySpan<byte> data, ref int offset, int end, out int value)
    {
        if (offset + 2 > end)
        {
            value = 0;
            return false;
        }

        value = (data[offset] << 8) | data[offset + 1];
        offset += 2;
        return true;
    }

    private static bool TryAdvance(ReadOnlySpan<byte> data, ref int offset, int length, int end)
    {
        if (length < 0 || offset + length > end) return false;
        offset += length;
        return true;
    }

    private static string? NormalizeHostName(string value)
    {
        var name = value.Trim().TrimEnd('.');
        if (name.Length is 0 or > 253) return null;
        if (IPAddress.TryParse(name, out _)) return null;

        var labels = name.Split('.');
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63) return null;
            if (label[0] == '-' || label[^1] == '-') return null;
            foreach (var character in label)
            {
                if (character is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-'))
                    return null;
            }
        }

        return name.ToLowerInvariant();
    }
}
