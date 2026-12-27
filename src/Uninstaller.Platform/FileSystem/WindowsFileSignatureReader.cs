using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.FileSystem;

public sealed class WindowsFileSignatureReader : IFileSignatureReader
{
    public string? SignerOf(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!WinTrust.IsTrusted(path))
        {
            return null;
        }

        try
        {
            // Obsolete for loading certificate FILES; X509CertificateLoader cannot take the signer out of a signed executable.
#pragma warning disable SYSLIB0057
            using var signature = X509Certificate.CreateFromSignedFile(path);
            using var certificate = new X509Certificate2(signature);
#pragma warning restore SYSLIB0057
            var name = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
