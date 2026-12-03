using System.Buffers.Binary;
using System.IO;
using System.Text.Json;

namespace FastDownloadManager.Services;

internal static class NativeMessagingProtocol
{
    private const int MaximumMessageSize = 1024 * 1024;

    public static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        byte[] header = new byte[4];
        int headerBytes = await ReadExactlyOrEofAsync(stream, header, cancellationToken);
        if (headerBytes == 0)
            return null;
        if (headerBytes != header.Length)
            throw new InvalidDataException("Native message length header was incomplete.");

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaximumMessageSize)
            throw new InvalidDataException($"Native message length {length} is invalid.");

        byte[] body = new byte[length];
        if (await ReadExactlyOrEofAsync(stream, body, cancellationToken) != length)
            throw new InvalidDataException("Native message body was incomplete.");
        return body;
    }

    public static async Task WriteFrameAsync(Stream stream, object message, CancellationToken cancellationToken = default)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message);
        await WriteRawFrameAsync(stream, body, cancellationToken);
    }

    public static async Task WriteRawFrameAsync(Stream stream, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default)
    {
        if (body.Length > MaximumMessageSize)
            throw new InvalidDataException("Native message exceeds the maximum supported size.");
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static async Task<int> ReadExactlyOrEofAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int readTotal = 0;
        while (readTotal < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[readTotal..], cancellationToken);
            if (read == 0)
                break;
            readTotal += read;
        }
        return readTotal;
    }
}
