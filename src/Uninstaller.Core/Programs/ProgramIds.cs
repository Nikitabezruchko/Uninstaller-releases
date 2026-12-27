using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs.Registry;

namespace Uninstaller.Core.Programs;

/// <summary>Canonical <see cref="ProgramId"/> values (F-017 FR-2). Key names are kept exactly as stored (ordinal).</summary>
public static class ProgramIds
{
    /// <summary>"reg:HKLM:64:&lt;KeyName&gt;" / "reg:HKLM:32:…" / "reg:HKCU:64:…" (HKCU is always the 64-bit view).</summary>
    public static ProgramId Registry(UninstallKeyOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        var hive = origin.Hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
        var view = origin.Hive == RegistryHive.CurrentUser || origin.View == RegistryView.Registry64 ? "64" : "32";
        return new ProgramId($"reg:{hive}:{view}:{origin.KeyName}");
    }

    /// <summary>"pfn:&lt;PackageFamilyName&gt;" (F-019).</summary>
    public static ProgramId Store(string packageFamilyName) => new($"pfn:{packageFamilyName}");

    /// <summary>"scoop:&lt;app&gt;" / "chocolatey:&lt;id&gt;" (F-091).</summary>
    public static ProgramId Package(string tool, string packageId) => new($"{tool}:{packageId}");

    /// <summary>"game:&lt;launcher&gt;:&lt;id&gt;" (E-09).</summary>
    public static ProgramId Game(string launcher, string gameId) => new($"game:{launcher}:{gameId}");

    /// <summary>"launcher:&lt;id&gt;" — the launcher as a record of its provider (F-068 FR-4).</summary>
    public static ProgramId Launcher(string launcher) => new($"launcher:{launcher}");

    /// <summary>"launcher-roots:&lt;id&gt;" — hidden holder of the protected folders of a launcher (F-068 FR-5).</summary>
    public static ProgramId LauncherRoots(string launcher) => new($"launcher-roots:{launcher}");
}
