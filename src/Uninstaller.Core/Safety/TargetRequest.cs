using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Safety;

/// <summary>
/// Raw target proposed from system data, before normalization. <see cref="SafetyGuard.Evaluate(TargetRequest, SafetyContext)"/>
/// normalizes it (an S-19 refusal is a verdict, not an exception) and evaluates the resulting target exactly like a
/// <see cref="Findings.FindingTarget"/>.
/// </summary>
public abstract record TargetRequest
{
    private TargetRequest()
    {
    }

    public sealed record File(string Path, PathInputKind InputKind, bool IsDirectory) : TargetRequest;

    public sealed record RegistryKey(string KeyPath, RegistryView View, PathInputKind InputKind) : TargetRequest;

    /// <summary>ValueName "" = the default value.</summary>
    public sealed record RegistryValue(string KeyPath, RegistryView View, string ValueName, PathInputKind InputKind) : TargetRequest;

    public sealed record AssociationReset(string ExtensionKeyPath, RegistryView View, string ProgId, PathInputKind InputKind) : TargetRequest;

    public sealed record Service(string ServiceName) : TargetRequest;

    public sealed record ScheduledTask(string TaskPath) : TargetRequest;

    public sealed record FirewallRule(string RuleId) : TargetRequest;
}
