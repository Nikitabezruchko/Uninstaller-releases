using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

public sealed class RegistryProgramSourceTests
{
    private readonly FakeRegistry _registry = new();

    private Task<SourceReadResult> ReadAsync() =>
        new RegistryProgramSource(new RegistryUninstallReader(_registry, TestClock.Create(), new ListLogger<RegistryUninstallReader>())).ReadAsync(CancellationToken.None);

    [Fact]
    public async Task Records_HaveCanonicalIdsPrioritiesAndKeyPaths()
    {
        UninstallKeyBuilder.Machine32(_registry, "Foo").Program("Foo");
        UninstallKeyBuilder.User(_registry, "Bar").Program("Bar");

        var result = await ReadAsync();

        Assert.Equal(SourceState.Loaded, result.Status.State);
        var foo = result.Records.Single(r => r.Id.Value == "reg:HKLM:32:Foo");
        var bar = result.Records.Single(r => r.Id.Value == "reg:HKCU:64:Bar");
        Assert.Equal((1, 2), (foo.Priority, bar.Priority));
        Assert.Null(foo.MergeKey);
        Assert.Equal([@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Foo"], foo.KeyPaths);
    }

    [Fact]
    public async Task IncompleteView_GivesPartialStatus_AndMsiKeyIsUppercased()
    {
        UninstallKeyBuilder.Machine64(_registry, "{abcdef01-2222-3333-4444-555555555555}").Program("Msi").Number("WindowsInstaller", 1);
        UninstallKeyBuilder.Machine32(_registry, "X").Program("X");
        _registry.DenyAccess(RegistryHive.LocalMachine, RegistryView.Registry32, UninstallKeyBuilder.MachineRoot);

        var result = await ReadAsync();

        Assert.Equal(SourceState.Partial, result.Status.State);
        Assert.Equal("msi:{ABCDEF01-2222-3333-4444-555555555555}", Assert.Single(result.Records).MergeKey);
    }
}
