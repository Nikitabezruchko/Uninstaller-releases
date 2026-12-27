namespace Uninstaller.Core.Launchers;

/// <summary>How a game is removed through its launcher (F-068 FR-8).</summary>
public enum LauncherRemovalKind
{
    /// <summary>The executable plus arguments built from a FIXED template and the validated game id.</summary>
    Command,

    /// <summary>The game has its own Uninstall entry (GOG, EA): F-044 as is.</summary>
    NativeUninstaller,

    /// <summary>The launcher is opened; the user removes the game in its window.</summary>
    Manual,
}

/// <summary>Removal descriptor of a game. For <see cref="LauncherRemovalKind.Command"/>: <paramref name="Executable"/> is the launcher's or
/// the game's exe; <paramref name="ArgumentsTemplate"/> is a constant of the provider's code with one <c>{id}</c> placeholder (never a manifest
/// string). The template may also carry tokens the provider itself validated against a strict whitelist (e.g. Riot's product and patchline,
/// <c>[a-z0-9_]{1,40}</c>) instead of <c>{id}</c>. For <see cref="LauncherRemovalKind.Manual"/> a null executable means the launcher's own exe.</summary>
public sealed record LauncherRemoval(LauncherRemovalKind Kind, string? Executable = null, string? ArgumentsTemplate = null);

/// <summary>A game as the launcher's manifests describe it. Strings are raw data and are validated by the framework.</summary>
/// <param name="InstallFolder">Raw folder from the manifest. Accepted only by FR-3.</param>
/// <param name="FolderIsOwn">True when the folder is the game's own (not a shared library/data folder of the launcher).</param>
/// <param name="IsGame">False for a record of the launcher that is not a game (it gets no Game trait).</param>
/// <param name="UninstallKeyName">The explicit merge key (FR-2): the name of the game's own Uninstall key, if it has one.</param>
public sealed record LauncherGame(
    string Id,
    string? DisplayName,
    string? Version = null,
    long? SizeBytes = null,
    string? InstallFolder = null,
    bool FolderIsOwn = false,
    string? UninstallKeyName = null,
    LauncherRemoval? Removal = null,
    bool IsGame = true);

/// <summary>What a provider found. All paths are raw (Text input).</summary>
/// <param name="Executable">Absolute path of the launcher's exe.</param>
/// <param name="UninstallKeyName">The explicit merge key of the launcher's own Uninstall entry.</param>
/// <param name="InstallFolder">The launcher's install folder (its own root; NOT a foreign holder root — F-069 may remove it).</param>
/// <param name="DataRoots">The launcher's data folders.</param>
/// <param name="LibraryRoots">Folders of all game libraries (any volume).</param>
/// <param name="ServiceFolderName">A single folder name used instead of a library given as a volume root; defaults to the provider id.</param>
public sealed record LauncherScan(
    bool Found,
    string? Executable = null,
    string? UninstallKeyName = null,
    string? InstallFolder = null,
    IReadOnlyList<string>? DataRoots = null,
    IReadOnlyList<string>? LibraryRoots = null,
    IReadOnlyList<LauncherGame>? Games = null,
    string? ServiceFolderName = null)
{
    public static LauncherScan NotFound { get; } = new(false);
}

/// <summary>
/// F-068 FR-1: a pluggable launcher (Steam, Epic, …). Read-only. Registered in DI; the catalog, the F-054 workflow and SafetyGuard know
/// none of them. An exception from <see cref="ScanAsync"/> marks only this provider's source as failed.
/// </summary>
public interface ILauncherProvider
{
    /// <summary>Short stable id of the launcher: letters, digits, '-' (used in program ids).</summary>
    string Id { get; }

    /// <summary>Roots that are known without reading anything (no I/O). They are protected even when <see cref="ScanAsync"/> fails.</summary>
    IReadOnlyList<string> DefaultRoots { get; }

    Task<LauncherScan> ScanAsync(CancellationToken ct);

    /// <summary>FR-10: the presence mark of the game (its manifest file, key or install record). An exception means "unknown" = present.</summary>
    Task<bool> IsPresentAsync(string gameId, CancellationToken ct);
}
