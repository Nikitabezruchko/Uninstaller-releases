namespace Uninstaller.Core.Abstractions;

/// <summary>
/// Only real hives. HKCR (merged view), HKU, HKCC are deliberately absent (FR-1, ADR-003 p.8).
/// Undefined values are rejected (ArgumentOutOfRangeException) by every implementation; map with an explicit switch, never by cast.
/// </summary>
public enum RegistryHive
{
    LocalMachine = 1,
    CurrentUser = 2,
}
