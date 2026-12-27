using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-018 AC-1, AC-2, AC-3, AC-10: recognition lives in the registry source; the merge key follows it.</summary>
public sealed class RegistryProgramSourceMsiTests
{
    private const string Code = "{A1B2C3D4-0000-1111-2222-333344445555}";
    private readonly FakeRegistry _registry = new();

    private async Task<IReadOnlyList<ProgramRecord>> ReadAsync() =>
        (await new RegistryProgramSource(new RegistryUninstallReader(_registry, TestClock.Create(), new ListLogger<RegistryUninstallReader>()))
            .ReadAsync(CancellationToken.None)).Records;

    [Fact]
    public async Task UninstallStringWithMsiExec_GivesMsiTypeCodeAndMergeKey() // AC-2
    {
        UninstallKeyBuilder.Machine64(_registry, "Foo").Program("Foo", "MsiExec.exe /X" + Code.ToLowerInvariant());

        var record = Assert.Single(await ReadAsync());

        Assert.Equal(InstallerType.Msi, record.Data.InstallerType);
        Assert.Equal(Code, record.Data.ProductCode);
        Assert.Equal("msi:" + Code, record.MergeKey);
    }

    [Fact]
    public async Task GuidKeyWithWindowsInstallerFlag_IsMsi() // AC-1
    {
        UninstallKeyBuilder.Machine64(_registry, Code).Program("Foo").Number("WindowsInstaller", 1);

        var record = Assert.Single(await ReadAsync());

        Assert.Equal((InstallerType.Msi, Code), (record.Data.InstallerType, record.Data.ProductCode));
    }

    [Fact]
    public async Task InnoSetupEntry_IsNotMsi() // AC-3
    {
        UninstallKeyBuilder.Machine64(_registry, "Foo_is1").Program("Foo", @"""C:\Program Files\Foo\unins000.exe""");

        var record = Assert.Single(await ReadAsync());

        Assert.Equal(InstallerType.Unknown, record.Data.InstallerType);
        Assert.Null(record.Data.ProductCode);
        Assert.Null(record.MergeKey);
    }

    [Fact]
    public async Task MachineAndUserEntriesWithOneCommandCode_AreOneProgram() // AC-10
    {
        UninstallKeyBuilder.Machine64(_registry, "Foo").Program("Foo", "MsiExec.exe /X" + Code);
        UninstallKeyBuilder.User(_registry, "Bar").Program("Bar", "MsiExec.exe /I" + Code);

        var programs = ProgramMerger.Merge(await ReadAsync());

        var program = Assert.Single(programs);
        Assert.Equal("reg:HKLM:64:Foo", program.Id.Value);
        Assert.Equal(2, program.LinkedKeys.Length);
    }
}
