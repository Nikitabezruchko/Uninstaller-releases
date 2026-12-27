namespace Uninstaller.Core.Abstractions;

/// <summary>Security of one file-system entry itself (never of a link target).</summary>
/// <param name="OwnerSid">Owner, "S-1-5-32-544" etc.</param>
/// <param name="HardLinkCount">Number of names of the object (1 for a directory or an ordinary file).</param>
/// <param name="OnlyAdministratorsCanWrite">True if the DACL exists and every allow entry with any right to change the object
/// (write/append data, write attributes/EA, delete, delete child, WRITE_DAC, WRITE_OWNER, GENERIC_WRITE, GENERIC_ALL) is granted
/// to SYSTEM or Administrators only.</param>
/// <param name="OnlyTrustedCanChange">F-053 only (ADR-014, S-13/S-14): like <paramref name="OnlyAdministratorsCanWrite"/>, but TrustedInstaller counts as trusted and inherit-only entries are not counted (they do not apply to the entry itself; its children carry them as explicit entries and are checked in turn). A NULL DACL, an unknown entry kind or any other effective write entry (Users, Everyone, CREATOR OWNER without inherit-only...) is false. Quarantine and data folders keep using the stricter flag.</param>
/// <param name="DaclProtected">True if the DACL is protected (SE_DACL_PROTECTED): inheritance from the parent is off.</param>
public sealed record EntrySecurity(string OwnerSid, int HardLinkCount, bool OnlyAdministratorsCanWrite, bool DaclProtected, bool OnlyTrustedCanChange = false);
