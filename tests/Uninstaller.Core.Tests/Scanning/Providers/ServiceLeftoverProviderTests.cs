using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>F-032 through the scanner on fakes (S-17): own-process services bound to the program by their start command.</summary>
public sealed class ServiceLeftoverProviderTests
{
    private const string Root = @"C:\Program Files\Zorbix";
    private const string Exe = Root + @"\zorbix.exe";

    private static ScanWorld NewWorld(string id = "z", string name = "Zorbix", string root = Root, string exe = Exe)
    {
        var world = new ScanWorld();
        world.Anchors.Files.AddFile(exe);
        world.Anchors.Add(id, name, root, icon: exe);
        return world;
    }

    private static ServiceLeftoverProvider Provider(ScanWorld world, FakeServiceManager services) =>
        new(services, world.Anchors.System.FileSystem, world.Anchors.System.Environment, world.Anchors.Normalizer, new ListLogger<ServiceLeftoverProvider>());

    private static List<string> Names(ScanResult result, FindingGroup group = FindingGroup.Services) =>
        [.. ScanWorld.All(result).Where(f => f.Group == group).Select(f => ((ServiceTarget)f.Target).ServiceName).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task AC01_DisabledServiceWithQuotedExeAndArguments_OneFindingBySystemName_NotSelectable_SameDisplayNameForeignExeIgnored()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(@"C:\Other\other.exe");
        var services = new FakeServiceManager()
            .Add("ZorbixSvc", ServiceKind.OwnProcess, $"\"{Exe}\" --service --log \"C:\\Logs\\z.log\"")
            .Add("ZorbixSvc2", ServiceKind.OwnProcess, @"C:\Other\other.exe"); // the same display name in a real system, a foreign exe

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world, services));

        Assert.Equal(["ZorbixSvc"], Names(result));
        var finding = Assert.Single(ScanWorld.All(result));
        Assert.Equal(Confidence.High, finding.Confidence);
        Assert.True(finding.IsSelectable); // F-050: removal is connected (S-11)
        Assert.True(finding.IsSelectedByDefault);
        var proof = Assert.Single(finding.Evidence);
        Assert.Equal(EvidenceKind.ServiceExecutable, proof.Kind);
        Assert.Equal(Exe, proof.Data[EvidenceDataKeys.Exe]);
    }

    [Fact]
    public async Task AC02_DriverSharedHostForeignExeWithOwnPathInArgumentsAndAmbiguousPath_NoCandidates()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(@"C:\Other\other.exe");
        var services = new FakeServiceManager()
            .Add("zdrv", ServiceKind.Driver, $"\"{Exe}\"")
            .Add("zshared", ServiceKind.SharedProcess, $@"C:\Windows\System32\svchost.exe -k z -p {Exe}")
            .Add("zhost", ServiceKind.OwnProcess, $"\"C:\\Other\\other.exe\" \"{Exe}\"")
            .Add("zspaced", ServiceKind.OwnProcess, Exe) // unquoted with spaces: ambiguous
            .Add("zdll", ServiceKind.OwnProcess, @"""C:\Program Files\Zorbix\zorbix.dll""");

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world, services));

        Assert.Empty(ScanWorld.All(result));
    }

    [Fact]
    public async Task AC03_Viewer2UnknownVariableLinkWindowsRelative_NoFinding_AndInsideRootFoundByRoot()
    {
        using var world = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        world.Anchors.Files.AddFile(@"C:\Program Files\Viewer2\v2.exe").AddFile(@"C:\Windows\notepad.exe").AddFile(@"C:\Elsewhere\x.exe")
            .AddJunction(@"C:\Program Files\Viewer\lnk", @"C:\Elsewhere");
        var services = new FakeServiceManager()
            .Add("own", ServiceKind.OwnProcess, "\"C:\\Program Files\\Viewer\\bin\\v.exe\" /s")
            .Add("neighbour", ServiceKind.OwnProcess, "\"C:\\Program Files\\Viewer2\\v2.exe\"")
            .Add("unknown", ServiceKind.OwnProcess, "\"%UNKNOWN%\\v.exe\"")
            .Add("link", ServiceKind.OwnProcess, "\"C:\\Program Files\\Viewer\\lnk\\x.exe\"")
            .Add("windows", ServiceKind.OwnProcess, "\"C:\\Windows\\notepad.exe\"")
            .Add("relative", ServiceKind.OwnProcess, "\"bin\\v.exe\"");

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world, services));

        Assert.Equal(["own"], Names(result));
        Assert.Empty(Names(result, FindingGroup.Skipped));
        var finding = Assert.Single(ScanWorld.All(result));
        Assert.Equal(@"C:\Program Files\Viewer", finding.Evidence[0].Data[EvidenceDataKeys.Root], ignoreCase: true);
    }

    [Fact]
    public async Task AC03_NestedForeignInstallIsNotOffered_F082ConflictShownAsSkipped()
    {
        using var nested = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        nested.Anchors.Files.AddFile(@"C:\Program Files\Viewer\plugins\inner\inner.exe");
        nested.Anchors.Add("inner", "Inner Tool", @"C:\Program Files\Viewer\plugins\inner", icon: @"C:\Program Files\Viewer\plugins\inner\inner.exe");
        var inner = new FakeServiceManager().Add("innersvc", ServiceKind.OwnProcess, "\"C:\\Program Files\\Viewer\\plugins\\inner\\inner.exe\"");

        var innerResult = await nested.ScanAsync(await nested.CaptureAsync("v"), Provider(nested, inner));

        Assert.Empty(Names(innerResult));
        Assert.Empty(ScanWorld.All(innerResult)); // a nested foreign install is not even a candidate of the outer program

        using var shared = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        shared.Anchors.Add("bundle", "Bundle", @"C:\Program Files\Viewer", icon: @"C:\Program Files\Viewer\viewer.exe");
        var conflict = new FakeServiceManager().Add("viewersvc", ServiceKind.OwnProcess, "\"C:\\Program Files\\Viewer\\viewer.exe\"");

        var result = await shared.ScanAsync(await shared.CaptureAsync("v"), Provider(shared, conflict));

        Assert.Empty(Names(result));
        var skipped = Assert.Single(ScanWorld.All(result));
        Assert.Equal(FindingGroup.Skipped, skipped.Group);
        Assert.Equal("bundle", Assert.Single(skipped.SkipReason!.Programs).Id.Value);
        Assert.False(skipped.IsSelectable);
    }

    [Fact]
    public async Task AC04_UnreadableServiceBeforeOwn_OwnFound_SecondSearchCancelledFastWithoutChanges()
    {
        using var world = NewWorld();
        var services = new FakeServiceManager().Add("a-locked", ServiceKind.OwnProcess, $"\"{Exe}\"").Add("zorbixsvc", ServiceKind.OwnProcess, $"\"{Exe}\"");
        services.Unreadable.Add("a-locked");
        var provider = Provider(world, services);
        var targets = await world.CaptureAsync("z");

        var result = await world.ScanAsync(targets, provider);

        Assert.Equal(["zorbixsvc"], Names(result));
        Assert.Empty(world.Anchors.System.Mutations.All);

        services.Hold();
        using var cts = new CancellationTokenSource();
        var context = new ScanContext(targets, targets.All, await world.Anchors.IndexAsync(targets), world.Anchors.Snapshot(), world.Anchors.Settings.Current);
        var task = provider.ScanAsync(context, cts.Token);
        var watch = Stopwatch.StartNew();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.True(watch.ElapsedMilliseconds <= 1000, $"{watch.ElapsedMilliseconds} ms");
        Assert.Empty(world.Anchors.System.Mutations.All);
    }

    [Fact]
    public async Task AC04_ListFailure_GoesToTheScannerAsSourceFailure()
    {
        using var world = NewWorld();
        var services = new FakeServiceManager { ListFailure = new SystemIoException(IoErrorKind.AccessDenied, "SCM") };
        var targets = await world.CaptureAsync("z");
        var context = new ScanContext(targets, targets.All, await world.Anchors.IndexAsync(targets), world.Anchors.Snapshot(), world.Anchors.Settings.Current);

        await Assert.ThrowsAsync<SystemIoException>(() => Provider(world, services).ScanAsync(context, CancellationToken.None));
    }

    [Fact]
    public async Task AC05_Reconfirm_RedirectedOtherTypeGoneOrClosedService_OwnershipNotConfirmed()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(@"C:\Other\other.exe");
        var services = new FakeServiceManager().Add("zorbixsvc", ServiceKind.OwnProcess, $"\"{Exe}\" --service");
        var targets = await world.CaptureAsync("z");
        var index = await world.Anchors.IndexAsync(targets);
        var finding = Assert.Single(ScanWorld.All(await world.ScanAsync(targets, Provider(world, services))));
        var log = new ListLogger<ServiceLeftoverProvider>();

        Task<bool> Check() => ServiceLocations.ReconfirmAsync(services, world.Anchors.System.FileSystem, world.Anchors.System.Environment, world.Anchors.Normalizer, index, finding, log, CancellationToken.None);

        Assert.True(await Check());
        services.Add("zorbixsvc", ServiceKind.OwnProcess, @"C:\Other\other.exe");
        Assert.False(await Check()); // redirected to another program
        services.Add("zorbixsvc", ServiceKind.OwnProcess, $"\"{Exe}\" --service --extra");
        Assert.False(await Check()); // the command changed
        services.Add("zorbixsvc", ServiceKind.SharedProcess, $"\"{Exe}\" --service");
        Assert.False(await Check()); // another type
        services.Add("zorbixsvc", ServiceKind.OwnProcess, $"\"{Exe}\" --service");
        services.Unreadable.Add("zorbixsvc");
        Assert.False(await Check()); // access closed
        services.Unreadable.Clear();
        Assert.True(await Check());
        services.Remove("zorbixsvc");
        Assert.False(await Check()); // gone
    }
}
