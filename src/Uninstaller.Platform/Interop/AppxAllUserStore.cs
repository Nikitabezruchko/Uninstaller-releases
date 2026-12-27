using System.Runtime.InteropServices;

namespace Uninstaller.Platform.Interop;

/// <summary>appxalluserstore imports, read-only (F-046 FR-2; WinRT has no public equivalent). The blocklist covers the
/// non-removable packages that are NOT system-signed; only together with the System signature check in Core does it give
/// <c>Get-AppxPackage</c>'s NonRemovable — neither check replaces the other. The width of the native flag is undocumented: it may write one byte only, so the
/// caller passes a zeroed int by reference (an <c>out</c> local is not zeroed here and would read as garbage).</summary>
internal static partial class AppxAllUserStore
{
    [LibraryImport("appxalluserstore.dll", EntryPoint = "IsPackageFamilyInUninstallBlocklist", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int IsPackageFamilyInUninstallBlocklist(string packageFamilyName, ref int isPresent);
}
