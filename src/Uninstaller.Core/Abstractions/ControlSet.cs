namespace Uninstaller.Core.Abstractions;

/// <summary>
/// "SYSTEM\CurrentControlSet" is a registry link to one of the numbered sets, and links are never followed (ADR-009): a path through it
/// is refused on every real Windows. The real key comes from SYSTEM\Select, the place where Windows itself keeps the number, and the link
/// must name the same set. For READING only.
/// </summary>
public static class ControlSet
{
    /// <param name="subKey">The path below CurrentControlSet.</param>
    /// <exception cref="SystemIoException">Which set is in use cannot be told: the number is missing or odd, or the link names another set.</exception>
    public static string Path(IRegistry registry, string subKey)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(subKey);
        var set = registry.GetValue(RegistryHive.LocalMachine, RegistryView.Registry64, @"SYSTEM\Select", "Current") is RegistryDWordValue { Value: > 0 and < 1000 } current
            ? $@"SYSTEM\ControlSet{current.Value:D3}" : null;
        var link = registry.GetKeyInfo(RegistryHive.LocalMachine, RegistryView.Registry64, @"SYSTEM\CurrentControlSet")?.LinkTarget;
        return set is not null && $@"\REGISTRY\MACHINE\{set}".Equals(link, StringComparison.OrdinalIgnoreCase)
            ? $@"{set}\{subKey}"
            : throw new SystemIoException(IoErrorKind.Other, @"SYSTEM\Select", "The control set in use cannot be told.");
    }
}
