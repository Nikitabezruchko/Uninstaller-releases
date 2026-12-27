namespace Uninstaller.Core.Abstractions;

/// <summary>Whose installations of a product are queried (F-018 FR-3).</summary>
public enum MsiContext
{
    /// <summary>Per-machine installations.</summary>
    Machine,

    /// <summary>Installations of the process user (managed and unmanaged).</summary>
    CurrentUser,
}

/// <summary>What Windows Installer knows about an installed product. Empty strings are reported as null.</summary>
public sealed record MsiProductInfo(string? InstallLocation, DateOnly? InstallDate, string? Publisher, string? Version);

/// <summary>Windows Installer, READ-ONLY (F-018 NFR-2; the architecture guard test allows only Get*/Enumerate* members).</summary>
public interface IMsiInstaller
{
    /// <summary>Null — the product is unknown / not installed in this context. Nothing is changed.</summary>
    /// <exception cref="SystemIoException">Other/Busy — the query itself failed (service, API error).</exception>
    MsiProductInfo? GetProductInfo(string productCode, MsiContext context);

    /// <summary>False — no user of the computer and no per-machine installation has the product: proven.</summary>
    /// <exception cref="SystemIoException">Other/Busy — cannot tell (Windows answers to an administrator only).</exception>
    bool GetIsKnownToAnyUser(string productCode);
}
