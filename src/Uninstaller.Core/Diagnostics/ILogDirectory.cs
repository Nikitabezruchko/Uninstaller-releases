namespace Uninstaller.Core.Diagnostics;

/// <summary>Provides the directory of the diagnostic log; called once, from the background writer thread.</summary>
public interface ILogDirectory
{
    /// <summary>The "logs" directory path, or null — the log stays disabled for this run (FR-6).</summary>
    string? Prepare();

    /// <summary>After <see cref="Prepare"/> returned null: the reason was an unsafe "logs" entry (a link or a file), not an unusable data directory.</summary>
    bool IsFolderUnsafe { get; }
}
