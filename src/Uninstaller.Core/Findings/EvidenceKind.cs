using System.Reflection;

namespace Uninstaller.Core.Findings;

/// <summary>S-01 category of an evidence code; it caps the confidence (F-009 FR-5).</summary>
public enum EvidenceCategory
{
    /// <summary>Install root, program exe, MSI ProductCode, AppX family — max High.</summary>
    ProgramAnchor = 1,

    /// <summary>Exact program / non-common publisher name in a standard location — max Medium.</summary>
    ExactNameStandardLocation,

    /// <summary>Name token, exact name outside a standard location, common publisher (S-07) — max Low.</summary>
    WeakMatch,
}

/// <summary>Category of an <see cref="EvidenceKind"/> member. Every member MUST carry it (checked by a test).</summary>
[AttributeUsage(AttributeTargets.Field)]
public sealed class EvidenceCategoryAttribute(EvidenceCategory category) : Attribute
{
    public EvidenceCategory Category { get; } = category;
}

/// <summary>Evidence code (not text: F-059 localizes it). Extensible: a new code is declared together with its category.</summary>
public enum EvidenceKind
{
    /// <summary>Data: <see cref="EvidenceDataKeys.Root"/>.</summary>
    [EvidenceCategory(EvidenceCategory.ProgramAnchor)]
    PathInsideInstallRoot = 1,

    /// <summary>Data: <see cref="EvidenceDataKeys.Exe"/>.</summary>
    [EvidenceCategory(EvidenceCategory.ProgramAnchor)]
    ValueReferencesProgramExe,

    /// <summary>Data: <see cref="EvidenceDataKeys.ProductCode"/>.</summary>
    [EvidenceCategory(EvidenceCategory.ProgramAnchor)]
    MsiProductCode,

    /// <summary>Data: <see cref="EvidenceDataKeys.PackageFamilyName"/>.</summary>
    [EvidenceCategory(EvidenceCategory.ProgramAnchor)]
    PackageFamilyName,

    /// <summary>Data: <see cref="EvidenceDataKeys.Name"/>.</summary>
    [EvidenceCategory(EvidenceCategory.ExactNameStandardLocation)]
    ExactProgramName,

    /// <summary>Non-common publisher. Data: <see cref="EvidenceDataKeys.Name"/>.</summary>
    [EvidenceCategory(EvidenceCategory.ExactNameStandardLocation)]
    ExactPublisherName,

    /// <summary>S-07. Data: <see cref="EvidenceDataKeys.Name"/>.</summary>
    [EvidenceCategory(EvidenceCategory.WeakMatch)]
    CommonPublisherName,

    /// <summary>Data: <see cref="EvidenceDataKeys.Tokens"/> ("a;b").</summary>
    [EvidenceCategory(EvidenceCategory.WeakMatch)]
    NameToken,

    /// <summary>F-030: the Uninstall key of the target or of its related record. No data.</summary>
    [EvidenceCategory(EvidenceCategory.ProgramAnchor)]
    UninstallEntryKey,

    /// <summary>F-030: a value of the key points inside a fully trusted root of the target. Data: <see cref="EvidenceDataKeys.Root"/>,
    /// <see cref="EvidenceDataKeys.ValueName"/>, <see cref="EvidenceDataKeys.ReferencedPaths"/>.</summary>
    [EvidenceCategory(EvidenceCategory.ProgramAnchor)]
    ValueReferencesInstallRoot,

    /// <summary>F-029: the UAC VirtualStore mirror of a root of the target. Data: <see cref="EvidenceDataKeys.Root"/>.</summary>
    [EvidenceCategory(EvidenceCategory.ProgramAnchor)]
    VirtualStoreMirror,

    /// <summary>F-029: a root of the target with reduced trust (F-027 FR-8) or inside it. Data: <see cref="EvidenceDataKeys.Root"/>.</summary>
    [EvidenceCategory(EvidenceCategory.WeakMatch)]
    PathInsideUnconfirmedRoot,

    /// <summary>F-035: the shortcut's stored target is the program's exe or a file inside its fully trusted root.
    /// Data: <see cref="EvidenceDataKeys.ShortcutTarget"/>.</summary>
    [EvidenceCategory(EvidenceCategory.ProgramAnchor)]
    ShortcutTargetsProgramFile,

    /// <summary>F-034 FR-3: the StartupApproved mark of a startup entry of the target found in the same search. Data:
    /// <see cref="EvidenceDataKeys.Exe"/>, <see cref="EvidenceDataKeys.ValueName"/>, <see cref="EvidenceDataKeys.SourceLocation"/>,
    /// <see cref="EvidenceDataKeys.MarkBytes"/>.</summary>
    [EvidenceCategory(EvidenceCategory.ProgramAnchor)]
    StartupMark,

    /// <summary>F-036: the open command of a ProgID / URL scheme / verb (or the ProgID a file extension points to) runs the program's own
    /// exe or a file strictly inside its fully trusted root. Data: <see cref="EvidenceDataKeys.Exe"/> or <see cref="EvidenceDataKeys.Root"/>,
    /// <see cref="EvidenceDataKeys.Binding"/> = command, and for a reset <see cref="EvidenceDataKeys.ProgId"/>.</summary>
    [EvidenceCategory(EvidenceCategory.ProgramAnchor)]
    AssociationHandler,

    /// <summary>F-032: the service runs, in its own process, the program's own exe or a file strictly inside its fully trusted root.
    /// Data: <see cref="EvidenceDataKeys.Exe"/> or <see cref="EvidenceDataKeys.Root"/>, <see cref="EvidenceDataKeys.Binding"/> = command,
    /// <see cref="EvidenceDataKeys.ServiceCommand"/> (the raw command the ownership was proved by, for the re-check, FR-5).</summary>
    [EvidenceCategory(EvidenceCategory.ProgramAnchor)]
    ServiceExecutable,

    /// <summary>F-033: ONE action of a task that starts the program's own exe or a file strictly inside its fully trusted root (a task
    /// has such evidence for EVERY action). Data: <see cref="EvidenceDataKeys.Exe"/> or <see cref="EvidenceDataKeys.Root"/>,
    /// <see cref="EvidenceDataKeys.Binding"/> = command, <see cref="EvidenceDataKeys.TaskCommand"/>, <see cref="EvidenceDataKeys.TaskArguments"/>
    /// and <see cref="EvidenceDataKeys.TaskIndex"/> (what the ownership was proved by, for the re-check, FR-5).</summary>
    [EvidenceCategory(EvidenceCategory.ProgramAnchor)]
    TaskAction,

    /// <summary>F-037: a LOCAL firewall rule that names the program's own exe (or a file strictly inside its fully trusted root) as its application.
    /// Data: <see cref="EvidenceDataKeys.Exe"/> or <see cref="EvidenceDataKeys.Root"/> + <see cref="EvidenceDataKeys.ReferencedPaths"/>,
    /// <see cref="EvidenceDataKeys.Binding"/> = command, <see cref="EvidenceDataKeys.FirewallApplication"/>, <see cref="EvidenceDataKeys.FirewallDirection"/>
    /// and <see cref="EvidenceDataKeys.FirewallAction"/> (what the ownership was proved by, for the re-check, FR-5).</summary>
    [EvidenceCategory(EvidenceCategory.ProgramAnchor)]
    FirewallApplication,

    /// <summary>F-071: a folder of a game's saves in My Games / Saved Games / LocalLow matched by the game's name. Data: the name
    /// evidence keys, <see cref="EvidenceDataKeys.OneDrive"/> when the folder lives in OneDrive.</summary>
    [EvidenceCategory(EvidenceCategory.WeakMatch)]
    SaveGameLocation,

    /// <summary>F-071 FR-5: a folder of the game found by name (F-029) contains saves (a save folder or a *.sav / *.save file).</summary>
    [EvidenceCategory(EvidenceCategory.WeakMatch)]
    SavesContainer,

    /// <summary>F-072: a subfolder named exactly after the AppID of the target (anchor read before the uninstall) in a shared folder of a Steam
    /// emulator. Data: <see cref="EvidenceDataKeys.SteamAppId"/>, <see cref="EvidenceDataKeys.Root"/> (the shared folder).</summary>
    [EvidenceCategory(EvidenceCategory.ExactNameStandardLocation)]
    SteamEmulatorAppId,

    /// <summary>F-070: a shared folder / service / driver of an anti-cheat from the catalog that the target used (a marker file in its root,
    /// anchor read before the uninstall) and no remaining program uses. Data: <see cref="EvidenceDataKeys.AntiCheat"/>,
    /// <see cref="EvidenceDataKeys.Marker"/>, <see cref="EvidenceDataKeys.Root"/> (the shared folder) and, for a service,
    /// <see cref="EvidenceDataKeys.ServiceCommand"/> (re-checked at the removal).</summary>
    [EvidenceCategory(EvidenceCategory.ExactNameStandardLocation)]
    AntiCheatShared,

    /// <summary>F-029 FR-1a: the folder of %LocalAppData% that the program's own <c>resources\app-update.yml</c> (read before the
    /// uninstall) declares as its updater cache. Data: <see cref="EvidenceDataKeys.Name"/>, <see cref="EvidenceDataKeys.Root"/>.</summary>
    [EvidenceCategory(EvidenceCategory.ExactNameStandardLocation)]
    ElectronUpdaterCache,

    /// <summary>F-029 FR-1a: an Electron program without an update file; the folder of %LocalAppData% is named exactly
    /// "&lt;full program name&gt;-updater" and nobody else claims it. Data: <see cref="EvidenceDataKeys.Name"/>,
    /// <see cref="EvidenceDataKeys.Root"/>.</summary>
    [EvidenceCategory(EvidenceCategory.ExactNameStandardLocation)]
    ElectronUpdaterByName,

    /// <summary>F-029 FR-1b: a folder of %UserProfile%\.config named as the program (or "<name>-desktop"). User data: never above
    /// Low, so never ticked. Data: <see cref="EvidenceDataKeys.Name"/>.</summary>
    [EvidenceCategory(EvidenceCategory.WeakMatch)]
    UserConfigFolder,

    /// <summary>F-029 FR-1d (P-96): the folder of %LocalAppData% / %AppData% named exactly as the AppUserModelID of a shortcut (read before
    /// the uninstall) to an exe inside the program's fully trusted root. Data: <see cref="EvidenceDataKeys.Name"/>,
    /// <see cref="EvidenceDataKeys.ShortcutTarget"/>.</summary>
    [EvidenceCategory(EvidenceCategory.ExactNameStandardLocation)]
    AppUserModelIdFolder,
}

/// <summary>Category and confidence cap of evidence codes (S-01). Built once by reflection.</summary>
public static class EvidenceKinds
{
    // Index = (int)kind; null = undefined value or a member without the attribute.
    private static readonly EvidenceCategory?[] Categories = BuildCategories();

    /// <exception cref="ArgumentOutOfRangeException">An undefined value or a member without [EvidenceCategory].</exception>
    public static EvidenceCategory CategoryOf(EvidenceKind kind)
    {
        var index = (int)kind;
        return index >= 0 && index < Categories.Length && Categories[index] is { } category
            ? category
            : throw new ArgumentOutOfRangeException(nameof(kind), kind, "Undefined evidence kind or no [EvidenceCategory].");
    }

    /// <summary>High / Medium / Low by category.</summary>
    public static Confidence MaxConfidence(EvidenceKind kind) => CategoryOf(kind) switch
    {
        EvidenceCategory.ProgramAnchor => Confidence.High,
        EvidenceCategory.ExactNameStandardLocation => Confidence.Medium,
        _ => Confidence.Low,
    };

    private static EvidenceCategory?[] BuildCategories()
    {
        var fields = typeof(EvidenceKind).GetFields(BindingFlags.Public | BindingFlags.Static);
        var max = fields.Length == 0 ? 0 : fields.Max(f => (int)f.GetValue(null)!);
        var categories = new EvidenceCategory?[Math.Max(max, 0) + 1];
        foreach (var field in fields)
        {
            var index = (int)field.GetValue(null)!;
            if (index >= 0 && field.GetCustomAttribute<EvidenceCategoryAttribute>() is { } attribute
                && Enum.IsDefined(attribute.Category))
            {
                categories[index] = attribute.Category;
            }
        }

        return categories;
    }
}
