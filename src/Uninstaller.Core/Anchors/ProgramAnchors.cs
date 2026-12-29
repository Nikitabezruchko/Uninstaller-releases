using System.Collections.Immutable;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Anchors;

/// <summary>Where a root of a removal target came from (F-027 FR-4, FR-8).</summary>
public enum AnchorRootSource
{
    InstallLocation,
    ExecutableFolder,
    PackageData,
    Contributor,
}

/// <summary>Trust of a root of a removal target (F-027 FR-8): only Full gives High evidence; the others give Low (F-029).</summary>
public enum RootTrust
{
    Full,

    /// <summary>Not confirmed, or a container of another program's root.</summary>
    Reduced,

    /// <summary>Evidently a folder of many programs ("D:\Games", the publisher's folder): the evidence never covers its contents (S-10).</summary>
    Shared,
}

/// <summary>An install root of a removal target: normalized and accepted by the anchor path policy (FR-7).</summary>
public sealed record AnchorRoot(NormalizedPath Path, AnchorRootSource Source)
{
    public NormalizedPath Path { get; init => field = value ?? throw new ArgumentNullException(nameof(Path)); }
        = Path ?? throw new ArgumentNullException(nameof(Path));
}

/// <summary>An additional anchor from an <see cref="IAnchorContributor"/> (FR-14): ("SteamAppId", "480"). Kind and Value are non-empty.</summary>
public sealed record ExtraAnchor
{
    /// <exception cref="ArgumentException">Kind or Value is null, empty or whitespace.</exception>
    public ExtraAnchor(string kind, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Kind = kind;
        Value = value;
    }

    public string Kind { get; }

    public string Value { get; }
}

/// <summary>
/// Everything that reliably points to one removal target (F-027 FR-4). Frozen at capture (FR-3, FR-10): never re-read. Immutable;
/// arrays are deduplicated and keep discovery order. Created only by <see cref="AnchorService"/> (or <see cref="Minimal"/>).
/// </summary>
public sealed class ProgramAnchors
{
    internal ProgramAnchors(
        ProgramId program,
        string displayName,
        ProgramTraits traits,
        ImmutableArray<AnchorRoot> roots,
        ImmutableArray<NormalizedPath> executables,
        ImmutableArray<string> productCodes,
        ImmutableArray<string> upgradeCodes,
        ImmutableArray<string> packageFamilyNames,
        ImmutableArray<RegistryPath> uninstallKeys,
        NameProfile name,
        ImmutableArray<ExtraAnchor> extra,
        ImmutableArray<ProgramId> relatedPrograms)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(name);
        Program = program;
        DisplayName = displayName;
        Traits = traits;
        Roots = roots.IsDefault ? [] : roots;
        Executables = executables.IsDefault ? [] : executables;
        ProductCodes = productCodes.IsDefault ? [] : productCodes;
        UpgradeCodes = upgradeCodes.IsDefault ? [] : upgradeCodes;
        PackageFamilyNames = packageFamilyNames.IsDefault ? [] : packageFamilyNames;
        UninstallKeys = uninstallKeys.IsDefault ? [] : uninstallKeys;
        Name = name;
        Extra = extra.IsDefault ? [] : extra;
        RelatedPrograms = relatedPrograms.IsDefault ? [] : relatedPrograms;
    }

    public ProgramId Program { get; }

    public string DisplayName { get; }

    /// <summary>Traits at capture: S-15 in F-028 uses them, never recomputed (P-07 review O-7).</summary>
    public ProgramTraits Traits { get; }

    /// <summary>Only roots accepted by the anchor path policy (FR-7). Trust is in the index (FR-8).</summary>
    public ImmutableArray<AnchorRoot> Roots { get; }

    public ImmutableArray<NormalizedPath> Executables { get; }

    /// <summary>Folders of uninstallers of this program that are run without arguments (never a launcher's).</summary>
    public ImmutableArray<NormalizedPath> DedicatedUninstallerFolders { get; internal init; } = [];

    /// <summary>File names (without extension) of the launcher that uninstalls the program, e.g. "steam". Not words of the program.</summary>
    internal ImmutableArray<string> LauncherWords { get; init; } = [];

    /// <summary>The Uninstall keys of the program itself, without those of its related records.</summary>
    internal ImmutableArray<RegistryPath> OwnUninstallKeys { get; init; } = [];

    /// <summary>The roots of the program itself, without those of its related records and contributors.</summary>
    internal ImmutableArray<AnchorRoot> OwnRoots { get; init; } = [];

    /// <summary>F-057 FR-12..FR-17: the anchors of a run whose uninstaller refused or is certainly gone. The narrow rules of it act only
    /// then; it says nothing about what may be removed without a selection.</summary>
    internal bool IsUninstallerUnusable { get; private init; }

    /// <summary>F-057 FR-12: the folder of a Chromium uninstaller of the program; set only together with
    /// <see cref="IsUninstallerUnusable"/>.</summary>
    internal string? ChromiumFolder { get; private init; }

    /// <summary>The same captured anchors, marked (nothing is read again, ADR-003 p.10).</summary>
    internal ProgramAnchors WithUnusableUninstaller(string? chromiumFolder) =>
        new(Program, DisplayName, Traits, Roots, Executables, ProductCodes, UpgradeCodes, PackageFamilyNames, UninstallKeys, Name, Extra, RelatedPrograms)
        {
            DedicatedUninstallerFolders = DedicatedUninstallerFolders,
            LauncherWords = LauncherWords,
            OwnUninstallKeys = OwnUninstallKeys,
            OwnRoots = OwnRoots,
            IsUninstallerUnusable = true,
            ChromiumFolder = chromiumFolder,
        };

    /// <summary>"{GUID}" upper case.</summary>
    public ImmutableArray<string> ProductCodes { get; }

    /// <summary>"{GUID}" upper case.</summary>
    public ImmutableArray<string> UpgradeCodes { get; }

    public ImmutableArray<string> PackageFamilyNames { get; }

    /// <summary>Uninstall keys of the target and of its related records (physical, with hive and view).</summary>
    public ImmutableArray<RegistryPath> UninstallKeys { get; }

    /// <summary>F-010 profile; "common publisher" is judged against the programs of the capture snapshot outside the targets (P-04 safety O-4).</summary>
    public NameProfile Name { get; }

    public ImmutableArray<ExtraAnchor> Extra { get; }

    /// <summary>FR-9: records that are part of this target, computed once at capture (one level, not transitive).</summary>
    public ImmutableArray<ProgramId> RelatedPrograms { get; }

    /// <summary>Only the id (no roots, no tokens): for the id-based constructor of RemovalTargets (model tests).</summary>
    internal static ProgramAnchors Minimal(ProgramId program)
    {
        ArgumentNullException.ThrowIfNull(program);
        return new ProgramAnchors(program, program.Value, ProgramTraits.None, [], [], [], [], [], [], NameProfile.Create(null, null, []), [], []);
    }

    public override string ToString() => $"{Program} ({DisplayName}): {Roots.Length} root(s), {Executables.Length} exe";
}
