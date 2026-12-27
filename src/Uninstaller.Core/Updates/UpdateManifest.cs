using System.Security.Cryptography;
using System.Text.Json;

namespace Uninstaller.Core.Updates;

public sealed record UpdateManifest(AppVersion Version, Uri Package, string Sha256, long Size, string NotesRu, string NotesEn);

/// <summary>ADR-016 p.2, p.3: the signature is verified over the decoded bytes, then THOSE bytes are parsed.</summary>
public static class UpdateManifestCodec
{
    public const int MaxEnvelopeBytes = 64 * 1024;
    public const long MaxPackageBytes = 200L * 1024 * 1024;
    public const int MaxNotesLength = 4000;
    private const string Product = "Uninstaller";

    public static bool TryRead(ReadOnlyMemory<byte> envelope, ReadOnlyMemory<byte> publicKey, out UpdateManifest? manifest, out string reason)
    {
        manifest = null;
        if (envelope.Length > MaxEnvelopeBytes)
        {
            reason = "the answer is too large";
            return false;
        }

        if (!UpdateConfig.TryImportKey(publicKey, out var key))
        {
            reason = "the built-in key is unusable";
            return false;
        }

        try
        {
            using (key)
            {
                byte[] body;
                byte[] signature;
                using (var document = JsonDocument.Parse(envelope))
                {
                    body = document.RootElement.GetProperty("manifest").GetBytesFromBase64();
                    signature = document.RootElement.GetProperty("signature").GetBytesFromBase64();
                }

                if (!key.VerifyData(body, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                {
                    reason = "the signature does not match";
                    return false;
                }

                manifest = Parse(body, out reason);
                return manifest is not null;
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or CryptographicException or ArgumentException)
        {
            reason = "the manifest cannot be read";
            return false;
        }
    }

    private static UpdateManifest? Parse(byte[] body, out string reason)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.GetProperty("format").GetInt32() != 1 || root.GetProperty("product").GetString() != Product)
        {
            reason = "another format or product";
            return null;
        }

        if (!AppVersion.TryParse(root.GetProperty("version").GetString(), out var version))
        {
            reason = "bad version";
            return null;
        }

        if (!Uri.TryCreate(root.GetProperty("url").GetString(), UriKind.Absolute, out var url) || !UpdateConfig.IsSecureUrl(url))
        {
            reason = "the package address is not https";
            return null;
        }

        var size = root.GetProperty("size").GetInt64();
        if (size is <= 0 or > MaxPackageBytes)
        {
            reason = "the package size is out of range";
            return null;
        }

        var hash = root.GetProperty("sha256").GetString();
        if (hash is not { Length: 64 } || !hash.All(char.IsAsciiHexDigit))
        {
            reason = "bad SHA-256";
            return null;
        }

        var notes = root.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.Object ? n : (JsonElement?)null;
        reason = string.Empty;
        return new UpdateManifest(version, url, hash.ToLowerInvariant(), size, Note(notes, "ru"), Note(notes, "en"));
    }

    private static string Note(JsonElement? notes, string language)
    {
        var text = notes is { } n && n.TryGetProperty(language, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;
        return text.Length <= MaxNotesLength ? text : text[..MaxNotesLength];
    }
}
