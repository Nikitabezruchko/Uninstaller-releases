namespace Uninstaller.Core.Abstractions;

/// <summary>The embedded Authenticode signature of a file. Read-only; no network access.</summary>
public interface IFileSignatureReader
{
    /// <summary>The name of the signer when the signature is valid; null when there is none or it does not verify.</summary>
    string? SignerOf(string path);
}
