using System.Security.Cryptography;

namespace Uninstaller.Core.Updates;

/// <summary>FR-5: size and SHA-256 of the signed manifest, read through the given stream.</summary>
internal static class UpdatePackage
{
    public static async Task<bool> MatchesAsync(Stream content, UpdateManifest manifest, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > manifest.Size)
            {
                return false;
            }

            hash.AppendData(buffer, 0, read);
        }

        return total == manifest.Size
            && string.Equals(Convert.ToHexString(hash.GetHashAndReset()), manifest.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
