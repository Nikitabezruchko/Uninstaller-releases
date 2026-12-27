namespace Uninstaller.Core.Safety;

/// <summary>Marker of a quarantine folder (ADR-003 p.9): a file or folder with this name (any case) protects its folder.</summary>
public static class QuarantineMarker
{
    public const string FileName = ".uninstaller-quarantine";
}
