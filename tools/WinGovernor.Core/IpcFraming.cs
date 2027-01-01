using System.Buffers.Binary;
using System.Text.Json;

namespace WinGovernor.Core;

/// <summary>
/// Length-prefixed UTF-8 JSON framing (4-byte little-endian int32 length + payload).
/// </summary>
public static class IpcFraming
{
    private const int HeaderSizeBytes = 4;

    public static async Task WriteMessageAsync<T>(
        Stream stream,
        T message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(message);

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, IpcJson.Options);
        if (payload.Length <= 0 || payload.Length > IpcProtocol.MaxMessageBytes)
        {
            throw new InvalidDataException(
                $"IPC payload length {payload.Length} exceeds allowed range (1..{IpcProtocol.MaxMessageBytes}).");
        }

        byte[] header = new byte[HeaderSizeBytes];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);

        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T?> ReadMessageAsync<T>(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        byte[] header = new byte[HeaderSizeBytes];
        int headerRead = 0;

        while (headerRead < HeaderSizeBytes)
        {
            int n = await stream
                .ReadAsync(header.AsMemory(headerRead, HeaderSizeBytes - headerRead), cancellationToken)
                .ConfigureAwait(false);

            if (n == 0)
            {
                if (headerRead == 0)
                {
                    return default;
                }

                throw new InvalidDataException("Unexpected end of stream while reading IPC frame header.");
            }

            headerRead += n;
        }

        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (payloadLength <= 0 || payloadLength > IpcProtocol.MaxMessageBytes)
        {
            throw new InvalidDataException(
                $"IPC frame length {payloadLength} is outside allowed bounds (1..{IpcProtocol.MaxMessageBytes}).");
        }

        byte[] payload = new byte[payloadLength];
        try
        {
            await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Unexpected end of stream while reading IPC frame payload.", ex);
        }

        try
        {
            T? deserialized = JsonSerializer.Deserialize<T>(payload, IpcJson.Options);
            if (deserialized is null)
            {
                throw new InvalidDataException("IPC frame payload deserialized to null.");
            }

            return deserialized;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("IPC frame payload is not valid JSON.", ex);
        }
    }
}
