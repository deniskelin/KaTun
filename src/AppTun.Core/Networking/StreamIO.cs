namespace AppTun.Core.Networking;

public static class StreamIO
{
    public static async ValueTask ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], cancellationToken);
            if (read == 0) throw new EndOfStreamException($"Unexpected EOF after {offset} of {buffer.Length} bytes.");
            offset += read;
        }
    }
}
