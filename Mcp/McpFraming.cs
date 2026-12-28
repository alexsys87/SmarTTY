using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SmarTTY.Mcp;

/// <summary>
/// Length-prefixed UTF-8 JSON frames over the named pipe: a 4-byte little-endian payload length followed by the JSON text.
/// The stdio side of the bridge speaks newline-delimited JSON instead.
/// </summary>
public static class McpFraming
{
    public static async Task WriteFrameAsync(Stream stream, string json, CancellationToken cancellationToken = default)
    {
        if (stream == null)
        {
            throw new ArgumentNullException(nameof(stream));
        }
        byte[] payload = Encoding.UTF8.GetBytes(json ?? "");
        if (payload.Length > McpProtocol.MaxFrameLength)
        {
            throw new InvalidDataException("The MCP frame is too large (" + payload.Length + " bytes).");
        }
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload.AsMemory(0, payload.Length), cancellationToken).ConfigureAwait(false);
        }
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads one frame. Returns null on a clean end of stream before a frame header; throws on a truncated frame or an invalid length.</summary>
    public static async Task<byte[]> ReadFrameAsync(Stream stream, int maxLength = McpProtocol.MaxFrameLength, CancellationToken cancellationToken = default)
    {
        if (stream == null)
        {
            throw new ArgumentNullException(nameof(stream));
        }
        byte[] header = new byte[4];
        int headerRead = await ReadUpToAsync(stream, header, 4, cancellationToken).ConfigureAwait(false);
        if (headerRead == 0)
        {
            return null;
        }
        if (headerRead < 4)
        {
            throw new EndOfStreamException("The stream ended in the middle of an MCP frame header.");
        }
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 0 || length > maxLength)
        {
            throw new InvalidDataException("Invalid MCP frame length " + length + " (maximum " + maxLength + ").");
        }
        byte[] payload = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            int read = await stream.ReadAsync(payload.AsMemory(offset, length - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("The stream ended in the middle of an MCP frame.");
            }
            offset += read;
        }
        return payload;
    }

    private static async Task<int> ReadUpToAsync(Stream stream, byte[] buffer, int count, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, count - total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            total += read;
        }
        return total;
    }
}
