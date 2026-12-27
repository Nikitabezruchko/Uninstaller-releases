using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Msi;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-018 AC-6…AC-9, AC-11, AC-12 and the AC-3 "no query" rule. The Windows Installer is a fake (S-17).</summary>
public sealed class MsiEnricherTests
{
    private const string Code = "{A1B2C3D4-0000-1111-2222-333344445555}";

    private readonly FakeMsiInstaller _msi = new();
    private readonly FakeProgramSource _registry = new("registry");
    private readonly ListLogger<MsiEnricher> _log = new();

    private CatalogRig Rig() => new([_registry], [new MsiEnricher(_msi, _log)]);

    private static ProgramData MsiData(string name = "Foo", InstallScope scope = InstallScope.Machine) =>
        new() { DisplayName = name, ProductCode = Code, InstallerType = InstallerType.Msi, Scope = scope };

    private void Records(params ProgramRecord[] records) => _registry.Records = records;

    [Fact]
    public async Task EmptyFieldsAreFilled_DateFromKeyTimeIsReplaced() // AC-6
    {
        Records(CatalogRig.Rec("reg:A", MsiData() with { InstallDate = new DateOnly(2026, 12, 1), InstallDateFromKeyTime = true }));
        _msi.Add(Code, MsiContext.Machine, new MsiProductInfo(@"C:\Foo", new DateOnly(2024, 1, 1), "Pub", "1.2.3"));
        var rig = Rig();

        await rig.Catalog.LoadAsync(CancellationToken.None);

        var data = rig.Program("reg:A").Data;
        Assert.Equal(@"C:\Foo", data.InstallLocation?.Value);
        Assert.Equal((new DateOnly(2024, 1, 1), false), (data.InstallDate, data.InstallDateFromKeyTime));
        Assert.Equal(("Pub", "1.2.3", MsiRegistration.Registered), (data.Publisher, data.Version, data.MsiState));
    }

    [Fact]
    public async Task UninstallValuesWin() // AC-7
    {
        Records(CatalogRig.Rec("reg:A", MsiData() with
        {
            InstallLocation = new RegText(@"C:\A", false), Publisher = "Mine", Version = "9", InstallDate = new DateOnly(2020, 5, 5),
        }));
        _msi.Add(Code, MsiContext.Machine, new MsiProductInfo(@"C:\B", new DateOnly(2024, 1, 1), "Theirs", "1.0"));
        var rig = Rig();

        await rig.Catalog.LoadAsync(CancellationToken.None);

        var data = rig.Program("reg:A").Data;
        Assert.Equal((@"C:\A", "Mine", "9", new DateOnly(2020, 5, 5)), (data.InstallLocation?.Value, data.Publisher, data.Version, data.InstallDate));
    }

    [Fact]
    public async Task UnknownProduct_IsNotRegistered_AndNotBroken() // AC-8
    {
        Records(CatalogRig.Rec("reg:A", MsiData()));
        var rig = Rig();

        await rig.Catalog.LoadAsync(CancellationToken.None);

        var program = rig.Program("reg:A");
        Assert.Equal((MsiRegistration.NotRegistered, InstallerType.Msi), (program.Data.MsiState, program.Data.InstallerType));
        Assert.False(program.Traits.HasFlag(ProgramTraits.Broken));
    }

    [Fact]
    public async Task QueryFailure_KeepsListAndMsiType_AndIsLoggedOnce() // AC-9
    {
        Records(CatalogRig.Rec("reg:A", MsiData()), CatalogRig.Rec("reg:B", MsiData("Bar") with { ProductCode = "{B1B2C3D4-0000-1111-2222-333344445555}" }), CatalogRig.Rec("reg:C", new ProgramData { DisplayName = "Plain" }));
        _msi.Failure = new InvalidOperationException("msi service down");
        var rig = Rig();

        await rig.Catalog.LoadAsync(CancellationToken.None);

        Assert.Equal(3, rig.Catalog.Current.Programs.Length);
        Assert.All(["reg:A", "reg:B"], id =>
        {
            Assert.Equal((MsiRegistration.NotChecked, InstallerType.Msi), (rig.Program(id).Data.MsiState, rig.Program(id).Data.InstallerType));
        });
        Assert.Single(_log.Warnings);
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Debug);
    }

    [Fact]
    public async Task SystemIoFailure_IsNotChecked() =>
        await AssertNotChecked(new SystemIoException(IoErrorKind.Busy, Code));

    private async Task AssertNotChecked(Exception failure)
    {
        Records(CatalogRig.Rec("reg:A", MsiData()));
        _msi.Failure = failure;
        var rig = Rig();

        await rig.Catalog.LoadAsync(CancellationToken.None);

        Assert.Equal(MsiRegistration.NotChecked, rig.Program("reg:A").Data.MsiState);
    }

    [Fact]
    public async Task ListIsPublishedBeforeTheAnswer_ThenDiffShowsChangedPrograms() // AC-11
    {
        Records(CatalogRig.Rec("reg:A", MsiData()));
        _msi.Add(Code, MsiContext.Machine, new MsiProductInfo(@"C:\Foo", null, null, null));
        _msi.Hold();
        var rig = Rig();

        var load = rig.Catalog.LoadAsync(CancellationToken.None);
        await CatalogRig.WaitForAsync(() => _msi.Calls.Count > 0);

        Assert.Single(rig.Catalog.Current.Programs);
        Assert.Equal(MsiRegistration.NotChecked, rig.Program("reg:A").Data.MsiState);
        Assert.False(load.IsCompleted);
        rig.Events.Clear();
        _msi.Release();
        await load;

        Assert.Contains(rig.Events.SelectMany(e => e.Diff.Changed), id => id.Value == "reg:A");
        Assert.Equal(MsiRegistration.Registered, rig.Program("reg:A").Data.MsiState);
    }

    [Fact]
    public async Task OnlyReadsAreCalled_AndNothingForNonMsiPrograms() // AC-12, AC-3
    {
        Records(CatalogRig.Rec("reg:A", MsiData()), CatalogRig.Rec("reg:P", new ProgramData { DisplayName = "Plain" }));
        var rig = Rig();

        await rig.Catalog.LoadAsync(CancellationToken.None);

        Assert.Equal(["GetProductInfo"], _msi.Calls.Distinct());
        Assert.Single(_msi.Queries);
        Assert.All(typeof(IMsiInstaller).GetMethods(), m => Assert.StartsWith("Get", m.Name, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ContextFollowsScope_AndQueriesAreCachedPerCodeAndContext()
    {
        Records(CatalogRig.Rec("reg:A", MsiData()), CatalogRig.Rec("reg:B", MsiData("Bar", InstallScope.CurrentUser)), CatalogRig.Rec("reg:C", MsiData("Baz")));
        var rig = Rig();

        await rig.Catalog.LoadAsync(CancellationToken.None);

        Assert.Equal([MsiContext.Machine, MsiContext.CurrentUser], _msi.Queries.Select(q => q.Context).Order());
    }
}
