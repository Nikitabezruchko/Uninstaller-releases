using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Safety;
using Uninstaller.Core.Tests.Uninstall;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using Uninstaller.Testing.Paths;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-090 FR-9 (AC-7), SAFETY S-04: the own registration of the application, on fakes (S-17).</summary>
public sealed class InstallerIdentityTests
{
    private const string Root = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";
    private const string OwnKey = Root + InstallerIdentity.UninstallKeyName;

    [Fact]
    public async Task AC7_Catalog_HidesOnlyTheExactOwnEntry()
    {
        var registry = new FakeRegistry();
        UninstallKeyBuilder.Machine64(registry, InstallerIdentity.UninstallKeyName.ToLowerInvariant()).Program("Uninstaller");
        UninstallKeyBuilder.Machine64(registry, "Other").Program("Uninstaller");
        UninstallKeyBuilder.Machine32(registry, InstallerIdentity.UninstallKeyName).Program("Uninstaller");
        UninstallKeyBuilder.User(registry, InstallerIdentity.UninstallKeyName).Program("Uninstaller");
        var source = new RegistryProgramSource(new RegistryUninstallReader(registry, TestClock.Create(), new ListLogger<RegistryUninstallReader>()));

        var result = await source.ReadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [$"reg:HKCU:64:{InstallerIdentity.UninstallKeyName}", $"reg:HKLM:32:{InstallerIdentity.UninstallKeyName}", "reg:HKLM:64:Other"],
            result.Records.Select(r => r.Id.Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void S04_OwnKeyAndItsContent_AreRejected_TheNeighbourIsNot()
    {
        using var world = new AnchorWorld();
        var own = TestPaths.Key(OwnKey);

        foreach (FindingTarget target in new FindingTarget[]
        {
            new RegistryKeyTarget(own), new RegistryKeyTarget(TestPaths.Key(OwnKey + @"\Sub")),
            new RegistryValueTarget(own, "DisplayName"), new RegistryValueTarget(own, ""),
        })
        {
            VerdictAssert.Rejected(world.Guard.Evaluate(target, new SafetyContext()), SafetyRuleId.S04, SafetyReason.ProtectedKey);
            VerdictAssert.Rejected(world.Guard.Recheck(target, new SafetyContext()), SafetyRuleId.S04, SafetyReason.ProtectedKey);
        }

        VerdictAssert.Allowed(world.Guard.Evaluate(new RegistryKeyTarget(TestPaths.Key(Root + "Other")), new SafetyContext()));
    }

    // The program is put into the snapshot by hand, past the source: the scenarios refuse it on their own.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FR9_UninstallAndForcedRemoval_RefuseTheOwnProgram_NothingRuns(bool forced)
    {
        var fixture = new WorkflowFixture();
        fixture.Link(OwnKey);

        var (_, result) = await fixture.RunAsync(forced);

        Assert.Null(result.Scan);
        Assert.Equal(WorkflowEnd.Failed, result.Finished!.End);
        Assert.Equal("SelfProtected", result.Finished.Code);
        await fixture.Method.DidNotReceive().RunAsync(Arg.Any<InstalledProgram>(), Arg.Any<IProgress<UninstallerProgress>?>(), Arg.Any<CancellationToken>());
        await fixture.Scanner.DidNotReceive().ScanAsync(Arg.Any<ScanRequest>(), Arg.Any<IProgress<ScanProgress>?>(), Arg.Any<CancellationToken>());
        await fixture.Executor.DidNotReceive().ExecuteAsync(Arg.Any<RemovalPlan>(), Arg.Any<ForeignInstallIndex?>(),
            Arg.Any<IProgress<RemovalProgress>?>(), Arg.Any<CancellationToken>());
    }
}
