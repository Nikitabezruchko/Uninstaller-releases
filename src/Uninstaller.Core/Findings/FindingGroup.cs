namespace Uninstaller.Core.Findings;

/// <summary>Remnant type (F-009 FR-10). Set by the provider; <see cref="Skipped"/> only by the pipeline (Finding with a SkipReason).</summary>
public enum FindingGroup
{
    Files = 1,
    Registry,
    Services,
    Tasks,
    Startup,
    Shortcuts,
    Associations,
    Firewall,
    AntiCheatDrivers,
    Saves,
    Skipped,
}
