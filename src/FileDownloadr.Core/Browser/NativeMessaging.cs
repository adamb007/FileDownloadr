namespace FileDownloadr.Core.Browser;

/// <summary>
/// How browsers talk to a native messaging host, also used between the host and the app: each message is UTF-8 JSON
/// after its length, four bytes in the computer's own byte order.
/// </summary>
public static class NativeMessaging
{
    /// <summary>
    /// The longest message taken in. Browsers allow 64 MiB towards a host; a download's details, cookies included,
    /// are far smaller.
    /// </summary>
    public const int MaxIncomingBytes = 1024 * 1024;

    /// <summary>The longest message a browser takes from a host.</summary>
    public const int MaxOutgoingBytes = 1024 * 1024;

    /// <summary>Reads one message, or returns null if the other side closed the stream between messages.</summary>
    /// <exception cref="InvalidDataException">The message was cut off or is longer than <paramref name="maxBytes"/>.</exception>
    public static async Task<byte[]?> ReadAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        int read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);
        if (read == 0)
            return null;
        if (read < header.Length)
            throw new InvalidDataException("A message was cut off.");

        uint length = BitConverter.ToUInt32(header);
        if (length > maxBytes)
            throw new InvalidDataException($"A message of {length} bytes is longer than allowed ({maxBytes}).");

        var message = new byte[length];
        read = await stream.ReadAtLeastAsync(message, message.Length, throwOnEndOfStream: false, cancellationToken)
            .ConfigureAwait(false);
        if (read < message.Length)
            throw new InvalidDataException("A message was cut off.");
        return message;
    }

    /// <summary>Writes one message and flushes it.</summary>
    /// <exception cref="ArgumentException">The message is longer than <see cref="MaxOutgoingBytes"/>.</exception>
    public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        if (message.Length > MaxOutgoingBytes)
            throw new ArgumentException($"A message of {message.Length} bytes is longer than a browser takes.", nameof(message));

        // One write, so a reader never sees the length without the message.
        var frame = new byte[4 + message.Length];
        BitConverter.TryWriteBytes(frame, (uint)message.Length);
        message.CopyTo(frame.AsMemory(4));
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
