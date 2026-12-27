using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Testing.Fakes.FakeTaskScheduler;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>F-033 through the scanner on fakes (S-17): tasks whose EVERY action starts the program's own file.</summary>
public sealed class TaskLeftoverProviderTests
{
    private const string Root = @"C:\Program Files\Zorbix";
    private const string Exe = Root + @"\zorbix.exe";
    private const string Updater = Root + @"\update.exe";

    private static ScanWorld NewWorld(string id = "z", string name = "Zorbix", string root = Root, string exe = Exe)
    {
        var world = new ScanWorld();
        world.Anchors.Files.AddFile(exe);
        world.Anchors.Add(id, name, root, icon: exe);
        return world;
    }

    private static TaskLeftoverProvider Provider(ScanWorld world, FakeTaskScheduler tasks) =>
        new(tasks, world.Anchors.System.FileSystem, world.Anchors.System.Environment, world.Anchors.Normalizer, new ListLogger<TaskLeftoverProvider>());

    private static List<string> Paths(ScanResult result, FindingGroup group = FindingGroup.Tasks) =>
        [.. ScanWorld.All(result).Where(f => f.Group == group).Select(f => ((ScheduledTaskTarget)f.Target).TaskPath).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task AC01_SameNameInTwoFolders_HiddenAndDisabled_TwoFindingsWithEvidenceOfEveryAction_Selectable()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(Updater);
        var tasks = new FakeTaskScheduler()
            .Add(new ScheduledTaskDefinition(@"\Zorbix\Update", true, true, [Exec($"\"{Exe}\"", "--check"), Exec(Updater)]))
            .Add(new ScheduledTaskDefinition(@"\Other\Update", false, false, [Exec(Exe), Exec($"\"{Updater}\"")])); // unquoted path with spaces is one path

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world, tasks));

        Assert.Equal([@"\Other\Update", @"\Zorbix\Update"], Paths(result));
        Assert.All(ScanWorld.All(result), finding =>
        {
            Assert.Equal(Confidence.High, finding.Confidence);
            Assert.True(finding.IsSelectable); // F-051 is connected: the general rules of S-11
            Assert.True(finding.IsSelectedByDefault);
            Assert.Equal(2, finding.Evidence.Count);
            Assert.All(finding.Evidence, e => Assert.Equal(EvidenceKind.TaskAction, e.Kind));
            Assert.Equal([Exe, Updater], finding.Evidence.OrderBy(e => e.Data[EvidenceDataKeys.TaskIndex], StringComparer.Ordinal).Select(e => e.Data.GetValueOrDefault(EvidenceDataKeys.Exe) ?? e.Data[EvidenceDataKeys.ReferencedPaths]), StringComparer.OrdinalIgnoreCase);
        });
        Assert.Empty(world.Anchors.System.Mutations.All);
    }

    [Fact]
    public async Task AC02_OneForeignComHandlerShellWithOwnPathInArgumentsNoActionsEmailRelativeOrUserVariable_NoTask()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(@"C:\Other\other.exe").AddFile(Updater);
        var tasks = new FakeTaskScheduler()
            .Add(@"\own-then-foreign", Exec(Exe), Exec(@"C:\Other\other.exe"))
            .Add(@"\foreign-then-own", Exec(@"C:\Other\other.exe"), Exec(Exe))
            .Add(@"\com", Exec(Exe), new ScheduledTaskAction(TaskActionKind.ComHandler))
            .Add(@"\email", Exec(Exe), new ScheduledTaskAction(TaskActionKind.Email))
            .Add(@"\unknown", new ScheduledTaskAction(TaskActionKind.Other))
            .Add(@"\shell", Exec(@"C:\Windows\System32\cmd.exe", $"/c \"{Exe}\"", Root))
            .Add(@"\empty")
            .Add(@"\Microsoft\Windows\Zorbix\Update", Exec(Exe)) // F-051: Windows tasks are never ours, the search agrees with the removal
            .Add(@"\relative", Exec(@"bin\zorbix.exe"))
            .Add(@"\appdata", Exec(@"%LOCALAPPDATA%\Zorbix\zorbix.exe"))
            .Add(@"\quoted-with-text", Exec($"\"{Exe}\" --flag"))
            .Add(@"\two-exes-unquoted", Exec(@"C:\Program Files\Other\other.exe C:\Program Files\Zorbix\zorbix.exe"))
            .Add(@"\locked", Exec(Exe));
        tasks.Unreadable.Add(@"\locked");

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world, tasks));

        Assert.Empty(ScanWorld.All(result));
    }

    [Fact]
    public async Task AC03_Viewer2UnknownVariableLinkWindowsAndRelative_NoTask_InsideRootFoundByRoot()
    {
        using var world = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        world.Anchors.Files.AddFile(@"C:\Program Files\Viewer2\v2.exe").AddFile(@"C:\Windows\notepad.exe").AddFile(@"C:\Elsewhere\x.exe")
            .AddJunction(@"C:\Program Files\Viewer\lnk", @"C:\Elsewhere");
        var tasks = new FakeTaskScheduler()
            .Add(@"\own", Exec(@"C:\Program Files\Viewer\bin\v.exe"))
            .Add(@"\neighbour", Exec(@"C:\Program Files\Viewer2\v2.exe"))
            .Add(@"\unknown", Exec(@"%UNKNOWN%\v.exe"))
            .Add(@"\link", Exec(@"C:\Program Files\Viewer\lnk\x.exe"))
            .Add(@"\windows", Exec(@"C:\Windows\notepad.exe"));

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world, tasks));

        Assert.Equal([@"\own"], Paths(result));
        Assert.Empty(Paths(result, FindingGroup.Skipped));
        Assert.Equal(@"C:\Program Files\Viewer", Assert.Single(ScanWorld.All(result)).Evidence[0].Data[EvidenceDataKeys.Root], ignoreCase: true);
    }

    [Fact]
    public async Task AC03_NestedForeignInstallIsNotOffered_F082ConflictAndForeignFileInArgumentsShownAsSkipped()
    {
        using var nested = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        nested.Anchors.Files.AddFile(@"C:\Program Files\Viewer\plugins\inner\inner.exe");
        nested.Anchors.Add("inner", "Inner Tool", @"C:\Program Files\Viewer\plugins\inner", icon: @"C:\Program Files\Viewer\plugins\inner\inner.exe");
        var inner = new FakeTaskScheduler().Add(@"\inner", Exec(@"C:\Program Files\Viewer\plugins\inner\inner.exe"));

        Assert.Empty(ScanWorld.All(await nested.ScanAsync(await nested.CaptureAsync("v"), Provider(nested, inner))));

        using var shared = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        shared.Anchors.Add("bundle", "Bundle", @"C:\Program Files\Viewer", icon: @"C:\Program Files\Viewer\viewer.exe");
        var conflict = new FakeTaskScheduler().Add(@"\viewer", Exec(@"C:\Program Files\Viewer\viewer.exe"));

        var result = await shared.ScanAsync(await shared.CaptureAsync("v"), Provider(shared, conflict));

        Assert.Empty(Paths(result));
        var skipped = Assert.Single(ScanWorld.All(result));
        Assert.Equal(FindingGroup.Skipped, skipped.Group);
        Assert.Equal("bundle", Assert.Single(skipped.SkipReason!.Programs).Id.Value);
        Assert.False(skipped.IsSelectable);

        using var args = NewWorld();
        args.Anchors.Files.AddFile(@"C:\Program Files\Other\other.exe");
        args.Anchors.Add("o", "Other", @"C:\Program Files\Other", icon: @"C:\Program Files\Other\other.exe");
        var withArgs = new FakeTaskScheduler().Add(@"\z", Exec(Exe, @"""C:\Program Files\Other\other.exe"""));

        var argResult = await args.ScanAsync(await args.CaptureAsync("z"), Provider(args, withArgs));

        Assert.Empty(ScanWorld.All(argResult)); // R1-2: a file of another program in the arguments — the exe only hosts foreign content
    }

    [Fact]
    public async Task AC04_UnreadableTaskBeforeOwn_OwnFound_SecondSearchCancelledFastWithoutChanges()
    {
        using var world = NewWorld();
        var tasks = new FakeTaskScheduler().Add(@"\a-locked", Exec(Exe)).Add(@"\zorbix", Exec(Exe));
        tasks.Unreadable.Add(@"\a-locked");
        var provider = Provider(world, tasks);
        var targets = await world.CaptureAsync("z");

        var result = await world.ScanAsync(targets, provider);

        Assert.Equal([@"\zorbix"], Paths(result));
        Assert.Empty(world.Anchors.System.Mutations.All);

        tasks.Hold();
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
        var tasks = new FakeTaskScheduler { ListFailure = new SystemIoException(IoErrorKind.AccessDenied, "tasks") };
        var targets = await world.CaptureAsync("z");
        var context = new ScanContext(targets, targets.All, await world.Anchors.IndexAsync(targets), world.Anchors.Snapshot(), world.Anchors.Settings.Current);

        await Assert.ThrowsAsync<SystemIoException>(() => Provider(world, tasks).ScanAsync(context, CancellationToken.None));
    }


    [Fact]
    public async Task R12_SharedHostAtAnyLocationOrScriptOutsideTheRoots_NoTask_OwnFileArgumentInsideRootStays()
    {
        const string Pwsh = Root + @"\pwsh.exe";
        using var world = NewWorld("z", "Zorbix", Root, Pwsh);
        world.Anchors.Files.AddFile(Exe).AddFile(Root + @"\python.exe").AddFile(Root + @"\scripts\task.ps1");
        var tasks = new FakeTaskScheduler()
            .Add(@"\host-script-elsewhere", Exec(Pwsh, @"-File D:\scripts\backup.ps1"))
            .Add(@"\host-by-name", Exec(Pwsh, @"-File """ + Root + @"\scripts\task.ps1"""))
            .Add(@"\python", Exec(Root + @"\python.exe"))
            .Add(@"\own-exe-foreign-document", Exec(Exe, @"""D:\docs\report.docx"""))
            .Add(@"\own-exe-own-config", Exec(Exe, @"--config """ + Root + @"\conf.ini"""));

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world, tasks));

        Assert.Equal([@"\own-exe-own-config"], Paths(result));
    }

    [Fact]
    public async Task R14_Check_NewNestedInstallJunctionOrUnknownWindows_OwnershipNotConfirmed()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(Root + @"\bin\a.exe").AddFile(@"C:\Elsewhere\a.exe");
        var tasks = new FakeTaskScheduler().Add(@"\zorbix", Exec(Root + @"\bin\a.exe"));
        var targets = await world.CaptureAsync("z");
        var finding = Assert.Single(ScanWorld.All(await world.ScanAsync(targets, Provider(world, tasks))));
        var log = new ListLogger<TaskLeftoverProvider>();

        Task<bool> Check(ForeignInstallIndex index) => TaskLocations.ReconfirmAsync(tasks, world.Anchors.System.FileSystem, world.Anchors.System.Environment, world.Anchors.Normalizer, index, finding, log, CancellationToken.None);

        Assert.True(await Check(await world.Anchors.IndexAsync(targets)));

        world.Anchors.System.Environment.SetKnownFolder(KnownFolder.Windows, null);
        Assert.False(await Check(await world.Anchors.IndexAsync(targets))); // S-03 cannot be judged
        Assert.Empty(ScanWorld.All(await world.ScanAsync(targets, Provider(world, tasks))));
        world.Anchors.System.Environment.SetKnownFolder(KnownFolder.Windows, @"C:\Windows");

        world.Anchors.Add("inner", "Inner Tool", Root + @"\bin", icon: Root + @"\bin\a.exe");
        Assert.False(await Check(await world.Anchors.IndexAsync(targets))); // another program claims the folder now (S-05/S-06)
    }

    [Fact]
    public async Task R14_Check_ExeFolderBecameJunction_OwnershipNotConfirmed()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(Root + @"\bin\a.exe").AddFile(@"C:\Elsewhere\a.exe");
        var tasks = new FakeTaskScheduler().Add(@"\zorbix", Exec(Root + @"\bin\a.exe"));
        var targets = await world.CaptureAsync("z");
        var index = await world.Anchors.IndexAsync(targets);
        var finding = Assert.Single(ScanWorld.All(await world.ScanAsync(targets, Provider(world, tasks))));

        world.Anchors.Files.ReplaceWithJunction(Root + @"\bin", @"C:\Elsewhere");

        Assert.False(await TaskLocations.ReconfirmAsync(tasks, world.Anchors.System.FileSystem, world.Anchors.System.Environment, world.Anchors.Normalizer, index, finding, new ListLogger<TaskLeftoverProvider>(), CancellationToken.None));
    }
    [Fact]
    public async Task AC05_Reconfirm_RedirectedOtherActionAddedGoneOrClosedTask_OwnershipNotConfirmed()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(@"C:\Other\other.exe").AddFile(Updater);
        var tasks = new FakeTaskScheduler().Add(@"\zorbix", Exec(Exe, "--a"), Exec(Updater));
        var targets = await world.CaptureAsync("z");
        var index = await world.Anchors.IndexAsync(targets);
        var finding = Assert.Single(ScanWorld.All(await world.ScanAsync(targets, Provider(world, tasks))));
        var log = new ListLogger<TaskLeftoverProvider>();

        Task<bool> Check() => TaskLocations.ReconfirmAsync(tasks, world.Anchors.System.FileSystem, world.Anchors.System.Environment, world.Anchors.Normalizer, index, finding, log, CancellationToken.None);

        Assert.True(await Check());
        tasks.Add(@"\zorbix", Exec(Exe, "--a"), Exec(@"C:\Other\other.exe"));
        Assert.False(await Check()); // an action redirected to another program
        tasks.Add(@"\zorbix", Exec(Exe, "--b"), Exec(Updater));
        Assert.False(await Check()); // arguments changed
        tasks.Add(@"\zorbix", Exec(Exe, "--a"), Exec(Updater), Exec(Exe));
        Assert.False(await Check()); // an action added
        tasks.Add(@"\zorbix", Exec(Exe, "--a"), new ScheduledTaskAction(TaskActionKind.ComHandler));
        Assert.False(await Check()); // another kind of action
        tasks.Add(@"\zorbix", Exec(Exe, "--a"), Exec(Updater));
        tasks.Unreadable.Add(@"\zorbix");
        Assert.False(await Check()); // access closed
        tasks.Unreadable.Clear();
        Assert.True(await Check());
        tasks.Remove(@"\zorbix");
        Assert.False(await Check()); // gone
    }
}
