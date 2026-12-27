using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Store;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-019 AC-1…AC-6, AC-10, AC-13 on plain package data (S-17).</summary>
public sealed class StorePackageSelectorTests
{
    private readonly ListLogger<StoreProgramSource> _log = new();

    internal static PackageInfo Pkg(
        string name, string version = "1.0.0.0", PackageArchitecture arch = PackageArchitecture.X64, PackageKind kind = PackageKind.Main,
        PackageSignature signature = PackageSignature.Store, string? display = "x", string? publisherDisplay = "Pub", string publisherId = "CN=Pub",
        PackageHealth health = PackageHealth.Ok, string family = "") =>
        new(
            $"{name}_{version}_{arch}__abc", name, family.Length > 0 ? family : name + "_abc", publisherId, Version.Parse(version), arch, kind, signature, health,
            display, publisherDisplay, $@"C:\Program Files\WindowsApps\{name}_{version}", $@"C:\Program Files\WindowsApps\{name}\logo.png",
            new DateTimeOffset(2026, 3, 4, 23, 30, 0, TimeSpan.Zero));

    internal static PackageEntry Entry(PackageInfo p) => new(p, p.FullName, null);

    private IReadOnlyList<ProgramRecord> Select(params PackageInfo[] packages) =>
        StorePackageSelector.Select([.. packages.Select(Entry)], TimeZoneInfo.Utc, _log);

    [Fact]
    public void OnlyMainNonSystemPackagesAreKept() // AC-1
    {
        var records = Select(
            Pkg("Microsoft.WindowsCalculator", display: "Calculator"),
            Pkg("Microsoft.VCLibs.140.00", kind: PackageKind.Framework),
            Pkg("Microsoft.Lang.ru", kind: PackageKind.Resource),
            Pkg("Contoso.Dlc", kind: PackageKind.Optional),
            Pkg("Microsoft.Windows.ShellExperienceHost", signature: PackageSignature.System),
            Pkg("Dev.App", signature: PackageSignature.Developer));

        Assert.Equal(["Dev.App", "Microsoft.WindowsCalculator"], records.Select(r => r.Data.PackageFamilyName![..^4]).Order());
    }

    [Fact]
    public void SameFamily_HighestVersionWins_ThenX64OverX86() // AC-2, AC-3
    {
        var byVersion = Select(Pkg("Foo", "1.2.0.0", PackageArchitecture.X86, family: "Foo_f"), Pkg("Foo", "1.3.0.0", PackageArchitecture.X64, family: "Foo_f"));
        var byArch = Select(Pkg("Bar", "2.0.0.0", PackageArchitecture.X86, family: "Bar_f"), Pkg("Bar", "2.0.0.0", PackageArchitecture.X64, family: "Bar_f"));

        var foo = Assert.Single(byVersion).Data;
        Assert.Equal(("1.3.0.0", ProgramArchitecture.X64), (foo.Version, foo.Architecture));
        Assert.Equal(ProgramArchitecture.X64, Assert.Single(byArch).Data.Architecture);
    }

    [Fact]
    public void Architectures_AreMapped_OnlyX86Is32Bit() // AC-4
    {
        var records = Select(Pkg("A", arch: PackageArchitecture.X86), Pkg("B", arch: PackageArchitecture.Neutral), Pkg("C", arch: PackageArchitecture.Arm64));

        var map = records.ToDictionary(r => r.Data.PackageFamilyName![..1], r => r.Data.Architecture);
        Assert.Equal((ProgramArchitecture.X86, ProgramArchitecture.Neutral, ProgramArchitecture.Arm64), (map["A"], map["B"], map["C"]));
    }

    [Fact]
    public void UnresolvedResourceName_FallsBackToPackageName() // AC-5
    {
        var data = Assert.Single(Select(Pkg("Contoso.App", display: "ms-resource:AppName"))).Data;

        Assert.Equal("Contoso.App", data.DisplayName);
    }

    [Fact]
    public void EmptyPublisherDisplay_UsesCommonNameOfSubject() // AC-6
    {
        Assert.Equal("Contoso", Assert.Single(Select(Pkg("A", publisherDisplay: null, publisherId: "CN=Contoso, O=Contoso, C=US"))).Data.Publisher);
    }

    [Theory]
    [InlineData("CN=Contoso, O=X", "Contoso")]
    [InlineData("O=X, CN=Contoso Ltd, C=US", "Contoso Ltd")]
    [InlineData(@"CN=""Contoso, Inc."", O=X", "Contoso, Inc.")]
    [InlineData(@"CN=""Say """"ite"""" now"", O=X", @"Say ""ite"" now")]
    [InlineData("O=X, C=US", null)]
    [InlineData("CN=", null)]
    public void CommonName(string subject, string? expected) => Assert.Equal(expected, CertificateSubject.CommonName(subject));

    [Fact]
    public void FieldsAreMapped_ForTheStoreProgram() // F-019 FR-4, AC-8
    {
        var record = Assert.Single(Select(Pkg("Contoso.App", "3.4.5.6", health: PackageHealth.Corrupted)));

        Assert.Equal(("pfn:Contoso.App_abc", "pfn:contoso.app_abc", "store"), (record.Id.Value, record.MergeKey, record.SourceId));
        var d = record.Data;
        Assert.Equal((InstallerType.Store, InstallScope.CurrentUser, PackageHealth.Corrupted), (d.InstallerType, d.Scope, d.PackageState));
        Assert.Equal(new DateOnly(2026, 3, 4), d.InstallDate);
        Assert.Equal(@"C:\Program Files\WindowsApps\Contoso.App_3.4.5.6", d.InstallLocation?.Value);
        Assert.False(d.SystemComponent);
        Assert.Null(d.ReleaseType);
        Assert.Null(d.ParentKeyName);
        Assert.Empty(record.KeyPaths);
    }

    [Fact]
    public void PackageWithUnreadableProperties_IsSkippedWithWarning() // AC-10
    {
        var entries = new List<PackageEntry>(Enumerable.Range(0, 4).Select(i => Entry(Pkg("App" + i))))
        {
            new(null, "Broken_1.0.0.0_x64__abc", "boom"),
        };

        var records = StorePackageSelector.Select(entries, TimeZoneInfo.Utc, _log);

        Assert.Equal(4, records.Count);
        Assert.Single(_log.Warnings);
    }
}
