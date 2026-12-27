namespace Uninstaller.Core.Abstractions;

/// <summary>Win32 REG_* codes. Unknown codes are carried as (RegistryValueType)code inside <see cref="RegistryRawValue"/>.</summary>
public enum RegistryValueType : uint
{
    None = 0,
    String = 1,
    ExpandString = 2,
    Binary = 3,
    DWord = 4,
    MultiString = 7,
    QWord = 11,
}
