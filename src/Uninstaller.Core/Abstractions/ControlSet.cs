namespace Uninstaller.Core.Abstractions;

/// <summary>
/// "SYSTEM\CurrentControlSet" is a registry link to one of the numbered sets, and links are never followed (ADR-009). The real key
/// comes from SYSTEM\Select, the place where Windows itself keeps the number. For READING only.
/// </summary>
internal static class ControlSet
{
    /// <param name="subKey">The path below CurrentControlSet.</param>
    /// <exception cref="SystemIoException">The number is missing or odd: which set is in use cannot be told.</exception>
    public static string Path(IRegistry registry, string subKey) =>
        registry.GetValue(RegistryHive.LocalMachine, RegistryView.Registry64, @"SYSTEM\Select", "Current") is RegistryDWordValue { Value: > 0 and < 1000 } current
            ? $@"SYSTEM\ControlSet{current.Value:D3}\{subKey}"
            : throw new SystemIoException(IoErrorKind.Other, @"SYSTEM\Select", "The control set in use cannot be told.");
}
