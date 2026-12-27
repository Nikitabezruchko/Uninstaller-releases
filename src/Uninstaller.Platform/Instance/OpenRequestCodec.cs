using System.Buffers.Binary;
using System.Text;

namespace Uninstaller.Platform.Instance;

/// <summary>F-078: one message of the single-instance channel — a version byte, an int32 length and strict UTF-8.</summary>
internal static class OpenRequestCodec
{
    public const byte Version = 1;
    public const int MaxBytes = 32_767 * 3;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Null — the text cannot be encoded or is too long.</summary>
    public static byte[]? Encode(string path)
    {
        try
        {
            var length = Utf8.GetByteCount(path);
            if (length is 0 or > MaxBytes)
            {
                return null;
            }

            var message = new byte[5 + length];
            message[0] = Version;
            BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(1), length);
            Utf8.GetBytes(path, message.AsSpan(5));
            return message;
        }
        catch (EncoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>Null — not a message of this format. The length is checked before the buffer is allocated.</summary>
    /// <exception cref="EndOfStreamException">The message is cut off.</exception>
    public static async Task<string?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (header[0] != Version || length is <= 0 or > MaxBytes)
        {
            return null;
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        try
        {
            return Utf8.GetString(body);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
