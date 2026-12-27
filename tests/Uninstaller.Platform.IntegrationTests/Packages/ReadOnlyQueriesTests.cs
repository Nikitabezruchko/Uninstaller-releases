using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs.Store;
using Uninstaller.Platform.Msi;
using Uninstaller.Platform.Packages;

namespace Uninstaller.Platform.IntegrationTests.Packages;

/// <summary>P-08 manual contract checks of the real read-only queries (F-018 AC-13 prerequisites, F-019 AC-14). Nothing is changed (S-17).</summary>
public sealed class ReadOnlyQueriesTests
{
    [Fact]
    [Trait("Category", "Manual")]
    public void MsiQuery_ForAnUnknownProduct_ReturnsNull_ForBothContexts()
    {
        var msi = new WindowsMsiInstaller(new Uninstaller.Platform.Environment.WindowsSystemEnvironment());
        try
        {
            Assert.False(msi.GetIsKnownToAnyUser(Guid.NewGuid().ToString("B").ToUpperInvariant())); // the products of every user
        }
        catch (SystemIoException) when (!System.Environment.IsPrivilegedProcess)
        {
            // Windows answers about other users to an administrator only; the caller treats this as "cannot tell".
        }

        const string unknown = "{00000000-1111-2222-3333-444444444444}";

        Assert.Null(msi.GetProductInfo(unknown, MsiContext.Machine));
        Assert.Null(msi.GetProductInfo(unknown, MsiContext.CurrentUser));
    }

    /// <summary>P-27, read-only and not Manual: guards the zeroed flag of the undocumented query.</summary>
    [Fact]
    public async Task RemovalPolicyQuery_ForAnUnknownFamily_AnswersNotBlocked()
    {
        var dll = Path.Combine(System.Environment.SystemDirectory, "appxalluserstore.dll");
        Assert.SkipUnless(
            NativeLibrary.TryLoad(dll, out var library) && NativeLibrary.TryGetExport(library, "IsPackageFamilyInUninstallBlocklist", out _),
            "This Windows build has no IsPackageFamilyInUninstallBlocklist: every Store removal is refused here.");

        var blocked = await new WindowsPackageManager()
            .GetIsRemovalBlockedAsync("Uninstaller.Tests.Missing_8wekyb3d8bbwe", TestContext.Current.CancellationToken);

        Assert.False(blocked);
    }

    [Fact]
    [Trait("Category", "Manual")]
    public async Task RemovalPolicyQuery_ReportsAnInboxAppAsBlocked()
    {
        var packages = new WindowsPackageManager();

        Assert.True(await packages.GetIsRemovalBlockedAsync("Microsoft.SecHealthUI_8wekyb3d8bbwe", TestContext.Current.CancellationToken));
    }

    [Fact]
    [Trait("Category", "Manual")]
    public async Task PackageEnumeration_DoesNotThrow_AndTheCoreFilterKeepsMainPackages()
    {
        var entries = await new WindowsPackageManager().GetInstalledPackagesAsync(TestContext.Current.CancellationToken);

        var records = StorePackageSelector.Select(entries, TimeZoneInfo.Local, NullLogger.Instance);

        Assert.All(records, r => Assert.StartsWith("pfn:", r.Id.Value, StringComparison.Ordinal));
        Assert.DoesNotContain(records, r => r.Data.PackageFamilyName!.StartsWith("Microsoft.VCLibs", StringComparison.OrdinalIgnoreCase));
    }
}
