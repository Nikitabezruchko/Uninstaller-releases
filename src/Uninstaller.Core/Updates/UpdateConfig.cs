using System.Security.Cryptography;

namespace Uninstaller.Core.Updates;

/// <summary>ADR-016 p.1: built into the application; anything missing or unusable makes the whole feature inactive.</summary>
public sealed record UpdateConfig(Uri? ManifestUrl, ReadOnlyMemory<byte> PublicKey, AppVersion Current)
{
    public bool IsActive => ManifestUrl is not null && IsSecureUrl(ManifestUrl) && TryImportKey(PublicKey, out var key) && Release(key);

    public static UpdateConfig Create(string? manifestUrl, string? publicKeyBase64, string? informationalVersion)
    {
        var versionOk = AppVersion.TryParseInformational(informationalVersion, out var current);
        var url = versionOk && Uri.TryCreate(manifestUrl, UriKind.Absolute, out var parsed) ? parsed : null;
        byte[] key = [];
        if (!string.IsNullOrWhiteSpace(publicKeyBase64))
        {
            try
            {
                key = Convert.FromBase64String(publicKeyBase64.Trim());
            }
            catch (FormatException)
            {
                key = [];
            }
        }

        return new UpdateConfig(url, key, current);
    }

    internal static bool IsSecureUrl(Uri url) =>
        url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0 && url.Host.Length > 0;

    /// <summary>A SubjectPublicKeyInfo of an ECDSA P-256 key, consumed to the last byte.</summary>
    internal static bool TryImportKey(ReadOnlyMemory<byte> spki, out ECDsa key)
    {
        key = null!;
        if (spki.IsEmpty)
        {
            return false;
        }

        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportSubjectPublicKeyInfo(spki.Span, out var read);
            var oid = ecdsa.ExportParameters(false).Curve.Oid;
            if (read == spki.Length && ecdsa.KeySize == 256
                && (oid.Value == "1.2.840.10045.3.1.7" || oid.FriendlyName is "nistP256" or "ECDSA_P256"))
            {
                key = ecdsa;
                return true;
            }
        }
        catch (CryptographicException)
        {
            // not a key
        }

        ecdsa.Dispose();
        return false;
    }

    private static bool Release(ECDsa key)
    {
        key.Dispose();
        return true;
    }
}
