namespace Uninstaller.Core.Programs;

/// <summary>
/// ADR-011 p.4: a patch cannot weaken safety inputs. After every patch the catalog restores: SystemComponent = before OR after;
/// ReleaseType, ParentKeyName, ProductCode, PackageFamilyName, KeyName = the value before, otherwise the one after
/// (a patch may fill an empty field, never erase or replace it).
/// </summary>
internal static class PatchConstraints
{
    public static ProgramData Enforce(ProgramData before, ProgramData after) => after with
    {
        SystemComponent = before.SystemComponent || after.SystemComponent,
        ReleaseType = before.ReleaseType ?? after.ReleaseType,
        ParentKeyName = before.ParentKeyName ?? after.ParentKeyName,
        ProductCode = before.ProductCode ?? after.ProductCode,
        PackageFamilyName = before.PackageFamilyName ?? after.PackageFamilyName,
        KeyName = before.KeyName ?? after.KeyName,
    };
}
