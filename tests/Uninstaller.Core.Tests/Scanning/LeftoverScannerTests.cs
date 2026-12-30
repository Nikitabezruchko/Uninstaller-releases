using System.Diagnostics;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>F-028: the pipeline — S-15, parallel providers, guard on every candidate, failures, cancellation, progress.</summary>
public sealed class LeftoverScannerTests
{
    private const string Foo = @"C:\Program Files\Foo";

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task UnreadableLocations_AreReportedWithoutLosingFindings(bool filesDenied, bool registryDenied, bool readableMatch)
    {
        using var world = new ScanWorld();
        const string roaming = @"C:\Users\alice\AppData\Roaming";
        const string localMatch = @"C:\Users\alice\AppData\Local\Zorbix";
        const string key = @"Software\Zorbix";
        world.Anchors.Add("z", "Zorbix");
        var targets = await world.CaptureAsync("z");
        var request = await world.RequestAsync(targets);
        var expected = new List<FindingGroup>();
        if (readableMatch)
        {
            world.Anchors.Files.AddDirectory(localMatch);
        }

        if (filesDenied)
        {
            expected.Add(FindingGroup.Files);
            world.Anchors.Files.AddDirectory(roaming).DenyAccess(roaming);
        }

        if (registryDenied)
        {
            expected.Add(FindingGroup.Registry);
            world.Anchors.System.Registry.AddKey(RegistryHive.CurrentUser, RegistryView.Registry64, key)
                .DenyAccess(RegistryHive.CurrentUser, RegistryView.Registry64, key);
        }

        var roamingReads = 0;
        world.Anchors.Files.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.EnumerateDirectory && path.Equals(roaming, StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref roamingReads);
            }
        };

        var result = await world.Scanner(world.FileProvider, world.RegistryProvider).ScanAsync(request, null, CancellationToken.None);

        Assert.Equal(expected.Count == 0 ? ScanStatus.Completed : ScanStatus.Incomplete, result.Status);
        Assert.Equal(expected, result.UncheckedGroups);
        Assert.Empty(result.FailedProviders);
        Assert.Equal(readableMatch ? [localMatch] : [], result.Findings.Select(f => ScanWorld.Text(f.Target)));
        Assert.Equal(1, roamingReads);
        Assert.Equal(registryDenied ? 1 : 0, world.Anchors.System.Registry.QueryLog.Count(q =>
            q.Operation == FakeRegistryOperation.GetKeyInfo && q.SubKey.Equals(key, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(filesDenied, world.FileLog.Entries.Any(e => e.Message.Contains(roaming, StringComparison.Ordinal)
            && e.Exception is SystemIoException { Kind: IoErrorKind.AccessDenied }));
        Assert.Equal(registryDenied, world.RegistryLog.Entries.Any(e => e.Message.Contains(key, StringComparison.Ordinal)
            && e.Exception is SystemIoException { Kind: IoErrorKind.AccessDenied }));
    }

    [Fact]
    public async Task AC01_AC04_TwoTestProvidersThreeHighEach_SixSelectedFindingsCompleted()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo", Foo);
        var targets = await world.CaptureAsync("foo");
        var a = new TestProvider("a", [.. Enumerable.Range(0, 3).Select(i => world.File($@"{Foo}\a{i}.dll", "foo"))]);
        var b = new TestProvider("b", [.. Enumerable.Range(0, 3).Select(i => world.File($@"{Foo}\b{i}.dll", "foo"))]);

        var result = await world.ScanAsync(targets, a, b);

        Assert.Equal(ScanStatus.Completed, result.Status);
        Assert.Equal(6, result.Findings.Length);
        Assert.All(result.Findings, f => Assert.True(f.IsSelectedByDefault));
        Assert.Equal(new ScanSummary(6, 0, 0), result.Summary);
        Assert.False(result.IndexMissing);
    }

    [Theory]
    [InlineData(ProgramTraits.System | ProgramTraits.NoLeftoverSearch)]
    [InlineData(ProgramTraits.Hidden | ProgramTraits.NoLeftoverSearch)] // SystemComponent ≠ 0 (classifier: P-07 safety O-5)
    public async Task AC02_SystemPrimary_NoProviderCalledNotRun(ProgramTraits traits)
    {
        using var world = new ScanWorld();
        world.Anchors.Add("vc", "Microsoft Visual C++ 2015-2022 Redistributable (x64)", traits: traits);
        var provider = new TestProvider("a", world.File(@"C:\Program Files\VC\x.dll", "vc"));

        var result = await world.ScanAsync(await world.CaptureAsync("vc"), provider);

        Assert.Equal(ScanStatus.NotRunSystemComponent, result.Status);
        Assert.Equal(0, provider.Calls);
        Assert.Empty(result.Findings);
    }

    [Fact]
    public async Task AC03_SystemAdditional_ExcludedPrimaryFindingsKept()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo", Foo);
        world.Anchors.Add("rt", "Microsoft Edge WebView2 Runtime", @"C:\Program Files\Runtime", traits: ProgramTraits.System | ProgramTraits.NoLeftoverSearch);
        var targets = await world.CaptureAsync("foo", "rt");
        IReadOnlyList<RemovalTarget>? scanned = null;
        var provider = new TestProvider(
            "a",
            (context, _) =>
            {
                scanned = context.ScannedTargets;
                return Task.FromResult<IReadOnlyList<Candidate>>([world.File($@"{Foo}\a.dll", "foo"), world.File(@"C:\Program Files\Runtime\r.dll", "rt")]);
            });

        var result = await world.ScanAsync(targets, provider);

        Assert.Equal([targets.Additional[0]], result.ExcludedTargets);
        Assert.Equal([targets.Primary], scanned);
        Assert.Equal([@"C:\Program Files\Foo\a.dll"], result.Findings.Select(f => ((FileSystemTarget)f.Target).Path.Value));
    }

    [Fact]
    public async Task AC05_TwelveProvidersOnSixteenCpus_AtMostEightAtATime()
    {
        using var world = new ScanWorld { Options = new ScanOptions(16) };
        world.Anchors.Add("foo", "Foo");
        var current = 0;
        var max = 0;
        var providers = Enumerable.Range(0, 12).Select(i => new TestProvider($"p{i}", async (_, ct) =>
        {
            var now = Interlocked.Increment(ref current);
            InterlockedMax(ref max, now);
            await Task.Delay(60, ct);
            Interlocked.Decrement(ref current);
            return [];
        })).ToArray<IFindingProvider>();

        var result = await world.ScanAsync(await world.CaptureAsync("foo"), providers);

        Assert.Equal(ScanStatus.Completed, result.Status);
        Assert.InRange(max, 2, 8);
    }

    [Fact]
    public async Task AC06_WindowsFile_RejectedByS03AndLoggedWithProviderAndPath()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo");

        var result = await world.ScanAsync(await world.CaptureAsync("foo"), new TestProvider("files", world.File(@"C:\Windows\System32\foo.dll", "foo")));

        Assert.Empty(result.Findings);
        var entry = Assert.Single(world.Log.Entries, e => e.EventId == SafetyRejectionLog.EventId);
        Assert.Contains("S-03", entry.Message, StringComparison.Ordinal);
        Assert.Contains("provider=files", entry.Message, StringComparison.Ordinal);
        Assert.Contains(@"C:\Windows\System32\foo.dll", entry.Message, StringComparison.Ordinal);
    }

    /// <summary>S-09: a service, a task and a firewall rule stay with a file that another program needs.</summary>
    [Theory]
    [InlineData(Foo, 1, 3)]
    [InlineData(Foo, 2, 0)]
    [InlineData(@"E:\Apps\Foo", 1, 3)]
    [InlineData(@"E:\Apps\Foo", 2, 0)] // P-87: the file itself is refused by S-12 first
    public async Task S09_WhatUsesASharedFile_IsNotProposed(string root, int counter, int found)
    {
        using var world = new ScanWorld();
        world.Anchors.System.Environment.AddVolume(@"E:\", VolumeKind.Fixed, "exFAT");
        world.Anchors.Add("foo", "Foo", root);
        var exe = $@"{root}\svc.exe";
        world.Anchors.System.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs", exe, RegistryValue.DWord((uint)counter));
        var file = world.File(exe, "foo");
        Candidate Uses(FindingTarget target, FindingGroup group) => new(target, group, file.Evidence, [((FileSystemTarget)file.Target).Path]);

        var result = await world.ScanAsync(await world.CaptureAsync("foo"), new TestProvider("a", Uses(new ServiceTarget("FooSvc"), FindingGroup.Services),
            Uses(new ScheduledTaskTarget(@"\Foo"), FindingGroup.Tasks), Uses(new FirewallRuleTarget("Foo"), FindingGroup.Firewall)));

        Assert.Equal(found, result.Findings.Length);
    }

    [Fact]
    public async Task AC07_GuardThrowsOnOneCandidate_RejectedOthersKeptErrorLogged()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo", Foo);
        var bad = world.File($@"{Foo}\bad.dll", "foo");
        var good = world.File($@"{Foo}\good.dll", "foo");
        var guard = Substitute.For<ISafetyGuard>();
        guard.Evaluate(Arg.Any<FindingTarget>(), Arg.Any<SafetyContext>()).Returns(call => SafetyVerdict.Allow(call.Arg<FindingTarget>()));
        guard.Evaluate(bad.Target, Arg.Any<SafetyContext>()).Returns(_ => throw new InvalidOperationException("guard bug"));
        world.GuardOverride = guard;

        var result = await world.ScanAsync(await world.CaptureAsync("foo"), new TestProvider("a", bad, good));

        Assert.Equal(ScanStatus.Completed, result.Status);
        Assert.Equal([good.Target], result.Findings.Select(f => f.Target));
        Assert.Single(world.Log.Errors);
        Assert.Single(world.Log.Entries, e => e.EventId == SafetyRejectionLog.EventId);
    }

    [Fact]
    public async Task AC08_EvidenceOfAProgramOutsideTheTargets_RejectedAndLogged()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo", Foo);
        world.Anchors.Add("bar", "Bar");

        var result = await world.ScanAsync(await world.CaptureAsync("foo"), new TestProvider("a", world.File($@"{Foo}\x.dll", "bar")));

        Assert.Empty(result.Findings);
        Assert.Contains(world.Log.Warnings, e => e.Message.Contains("bar", StringComparison.Ordinal) && e.Message.Contains("FR-6", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC14_ProviderIgnoringCancellation_CancelledWithinOneSecondLateResultsDropped()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo", Foo);
        var late = new TaskCompletionSource<IReadOnlyList<Candidate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuck = new TestProvider("stuck", (_, _) => late.Task);
        var quick = new TestProvider("quick", world.File($@"{Foo}\a.dll", "foo"));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var scan = world.Scanner(stuck, quick).ScanAsync(await world.RequestAsync(await world.CaptureAsync("foo")), null, cts.Token);

        await Task.Delay(300, TestContext.Current.CancellationToken);
        var cancelledAt = Stopwatch.StartNew();
        await cts.CancelAsync();
        var result = await scan;
        cancelledAt.Stop();
        late.SetResult([world.File($@"{Foo}\late.dll", "foo")]);

        Assert.Equal(ScanStatus.Cancelled, result.Status);
        Assert.Empty(result.Findings);
        Assert.True(cancelledAt.ElapsedMilliseconds <= 1000, $"{cancelledAt.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task CancelledBeforeStart_NoProviderCalled()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo");
        var provider = new TestProvider("a");
        var request = await world.RequestAsync(await world.CaptureAsync("foo"));

        var result = await world.Scanner(provider).ScanAsync(request, null, new CancellationToken(canceled: true));

        Assert.Equal(ScanStatus.Cancelled, result.Status);
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task IndexOfAnotherTargetSet_ArgumentExceptionNoProviderCalled()
    {
        // Safety T-4 (S1-3): an index reused from another scan would make "own" mean the wrong programs in S-05.
        using var world = new ScanWorld();
        world.Anchors.Add("steam", "Steam", @"C:\Program Files (x86)\Steam");
        world.Anchors.Add("game", "Game", @"C:\Program Files (x86)\Steam\steamapps\common\Game");
        var provider = new TestProvider("a", world.File(@"C:\Program Files (x86)\Steam\steam.exe", "game"));
        var stale = await world.Anchors.IndexAsync(await world.CaptureAsync("steam"));
        var request = new ScanRequest(await world.CaptureAsync("game"), stale, world.Anchors.Snapshot());

        Assert.Throws<ArgumentException>(() => { _ = world.Scanner(provider).ScanAsync(request, null, TestContext.Current.CancellationToken); });
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public async Task SystemPrimaryAndCancelled_FinalCompletedReportSent()
    {
        // Review R1-3: every outcome ends with a final Completed report.
        using var world = new ScanWorld();
        world.Anchors.Add("vc", "VC Runtime", traits: ProgramTraits.System | ProgramTraits.NoLeftoverSearch);
        world.Anchors.Add("foo", "Foo", Foo);
        var system = new ProgressLog();
        var cancelled = new ProgressLog();
        var scanner = world.Scanner(new TestProvider("a"));

        await scanner.ScanAsync(await world.RequestAsync(await world.CaptureAsync("vc")), system, TestContext.Current.CancellationToken);
        await scanner.ScanAsync(await world.RequestAsync(await world.CaptureAsync("foo")), cancelled, new CancellationToken(canceled: true));

        Assert.Equal(new ScanProgress(1, 0, ScanStage.Completed, 0), system.Reports[^1].Report);
        Assert.Equal(new ScanProgress(1, 0, ScanStage.Completed, 0), cancelled.Reports[^1].Report);
    }

    [Fact]
    public async Task AC15_OneProviderThrowsAnotherReturnsNull_IncompleteWithTheirTypes()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo", Foo);
        var ok = new TestProvider("ok", world.File($@"{Foo}\a.dll", "foo"));
        var ok2 = new TestProvider("ok2", (_, _) => Task.FromResult<IReadOnlyList<Candidate>>([world.File($@"{Foo}\b.dll", "foo", group: FindingGroup.Shortcuts)]), FindingGroup.Shortcuts);
        var throws = new TestProvider("services", (_, _) => throw new InvalidOperationException("boom"), FindingGroup.Services);
        var nulls = new TestProvider("tasks", (_, _) => Task.FromResult<IReadOnlyList<Candidate>>(null!), FindingGroup.Tasks);

        var result = await world.ScanAsync(await world.CaptureAsync("foo"), ok, throws, ok2, nulls);

        Assert.Equal(ScanStatus.Incomplete, result.Status);
        Assert.Equal(2, result.Findings.Length);
        Assert.Equal([FindingGroup.Services, FindingGroup.Tasks], result.UncheckedGroups);
        Assert.Equal(["services", "tasks"], result.FailedProviders);
        Assert.Equal(2, world.Log.Errors.Count);
    }

    [Fact]
    public async Task AC16_TenProvidersWithDelays_ProgressFirstFastMonotonicThrottledFinalComplete()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo", Foo);
        var providers = Enumerable.Range(0, 10).Select(i => new TestProvider($"p{i}", async (_, ct) =>
        {
            await Task.Delay(i * 50, ct);
            return [world.File($@"{Foo}\f{i}.dll", "foo")];
        })).ToArray<IFindingProvider>();
        var progress = new ProgressLog();

        await world.Scanner(providers).ScanAsync(await world.RequestAsync(await world.CaptureAsync("foo")), progress, TestContext.Current.CancellationToken);

        var reports = progress.Reports;
        Assert.True(reports[0].At <= TimeSpan.FromMilliseconds(200), $"first report at {reports[0].At}");
        Assert.True(reports.Zip(reports.Skip(1)).All(p => p.First.Report.CompletedProviders <= p.Second.Report.CompletedProviders));
        Assert.All(reports, r => Assert.True(reports.Count(o => o.At >= r.At && o.At < r.At + TimeSpan.FromSeconds(1)) <= 20));
        Assert.Equal(new ScanProgress(10, 10, ScanStage.Completed, 10), reports[^1].Report);
    }

    [Fact]
    public async Task AC17_ScanAndCancelledScanWithReadingProviders_NoMutation()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo", Foo);
        world.Anchors.Files.AddFile($@"{Foo}\a.dll");
        var system = world.Anchors.System;
        var reader = new TestProvider("reader", async (context, ct) =>
        {
            var entry = system.FileSystem.GetEntry($@"{Foo}\a.dll");
            var value = system.Registry.GetValue(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Foo", "x");
            Assert.NotNull(entry);
            Assert.Null(value);
            await Task.Delay(100, ct);
            return [world.File($@"{Foo}\a.dll", "foo")];
        });
        var targets = await world.CaptureAsync("foo");

        var completed = await world.ScanAsync(targets, reader);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        var cancelled = await world.Scanner(reader).ScanAsync(await world.RequestAsync(targets), null, cts.Token);

        Assert.Single(completed.Findings);
        Assert.Equal(ScanStatus.Cancelled, cancelled.Status);
        Assert.True(system.Mutations.IsEmpty);
    }

    [Fact]
    public async Task AC18_ProviderBlockingTheThread_CallReturnsWithin50Ms()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo");
        var blocking = new TestProvider("blocking", (_, _) =>
        {
            Thread.Sleep(2000);
            return Task.FromResult<IReadOnlyList<Candidate>>([]);
        });
        var request = await world.RequestAsync(await world.CaptureAsync("foo"));
        var scanner = world.Scanner(blocking);

        var call = Stopwatch.StartNew();
        var scan = scanner.ScanAsync(request, null, TestContext.Current.CancellationToken);
        call.Stop();

        Assert.True(call.ElapsedMilliseconds <= 50, $"{call.ElapsedMilliseconds} ms");
        Assert.Equal(ScanStatus.Completed, (await scan).Status);
    }

    [Fact]
    public async Task AC21_NoProviders_CompletedEmptyFinalProgressZeroOfZero()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo");
        var progress = new ProgressLog();

        var result = await world.Scanner().ScanAsync(await world.RequestAsync(await world.CaptureAsync("foo")), progress, TestContext.Current.CancellationToken);

        Assert.Equal(ScanStatus.Completed, result.Status);
        Assert.Empty(result.Findings);
        Assert.Equal(new ScanProgress(0, 0, ScanStage.Completed, 0), progress.Reports[^1].Report);
    }

    [Fact]
    public async Task NoIndex_IncompleteIndexMissingAndEveryPathRejectedByS05()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo", Foo);
        var request = await world.RequestAsync(await world.CaptureAsync("foo"), withIndex: false);

        var result = await world.Scanner(new TestProvider("a", world.File($@"{Foo}\a.dll", "foo"))).ScanAsync(request, null, TestContext.Current.CancellationToken);

        Assert.Equal(ScanStatus.Incomplete, result.Status);
        Assert.True(result.IndexMissing);
        Assert.Empty(result.Findings);
        Assert.Contains(world.Log.Entries, e => e.EventId == SafetyRejectionLog.EventId && e.Message.Contains("S-05", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ForeignGameFile_RejectionEventNamesTheOwner()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("discord", "Discord", $@"{Anchors.AnchorWorld.Local}\Discord");
        world.Anchors.Add("gamex", "Game X", @"D:\SteamLibrary\steamapps\common\Game X");

        var result = await world.ScanAsync(
            await world.CaptureAsync("discord"),
            new TestProvider("files", world.File(@"D:\SteamLibrary\steamapps\common\Game X\discord-rpc.dll", "discord")));

        Assert.Empty(result.Findings);
        var entry = Assert.Single(world.Log.Entries, e => e.EventId == SafetyRejectionLog.EventId);
        Assert.Contains("S-05", entry.Message, StringComparison.Ordinal);
        Assert.Contains("owner=Game X", entry.Message, StringComparison.Ordinal);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        for (var current = Volatile.Read(ref target); value > current; current = Volatile.Read(ref target))
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
            {
                return;
            }
        }
    }

    [Fact]
    public async Task P11_O6_SteamGameUninstalledViaSteamExe_SteamFolderAndExeNeverSelectable()
    {
        const string steam = @"C:\Program Files (x86)\Steam";
        const string game = $@"{steam}\steamapps\common\Game X";
        using var world = new ScanWorld();
        world.Anchors.Add("steam", "Steam", steam, icon: $@"{steam}\steam.exe", publisher: "Valve");
        world.Anchors.Add("gx", "Game X", game, uninstall: $"\"{steam}\\steam.exe\" steam://uninstall/123");
        world.Anchors.Files.AddFile($@"{steam}\steam.exe").AddFile($@"{steam}\config\config.vdf").AddFile($@"{game}\x.exe");

        var result = await world.LeftoversAsync(await world.CaptureAsync("gx"));

        Assert.NotNull(ScanWorld.At(result, game));
        Assert.All(
            ScanWorld.All(result).Where(f => f.IsSelectable),
            f => Assert.StartsWith(game, ScanWorld.Text(f.Target), StringComparison.OrdinalIgnoreCase));
        Assert.Null(ScanWorld.At(result, $@"{steam}\steam.exe"));
    }

    [Fact]
    public async Task SteamEditionGame_KeepsItsOwnDataFolder_AndSteamThingsAreNotListed()
    {
        const string steam = @"C:\Program Files (x86)\Steam";
        const string game = @"D:\SteamLibrary\steamapps\common\Zorbix Steam Edition";
        using var world = new ScanWorld();
        world.Anchors.Add("steam", "Steam", steam, icon: $@"{steam}\steam.exe", publisher: "Valve");
        world.Anchors.Add("zx", "Zorbix Steam Edition", game, uninstall: $"\"{steam}\\steam.exe\" steam://uninstall/123");
        var roaming = world.Anchors.System.Environment.GetKnownFolder(KnownFolder.RoamingAppData);
        var own = $@"{roaming}\zorbix-steam-edition";
        var launcher = $@"{roaming}\Steam";
        world.Anchors.Files.AddFile($@"{steam}\steam.exe").AddFile($@"{game}\x.exe").AddFile($@"{own}\cache.bin").AddFile($@"{launcher}\a.dat");

        var result = await world.LeftoversAsync(await world.CaptureAsync("zx"));

        Assert.True(ScanWorld.At(result, own)!.IsSelectable);
        Assert.Null(ScanWorld.At(result, launcher));
        Assert.Null(ScanWorld.At(result, $@"{steam}\steam.exe"));
    }

    // F-076 FR-5: programs of a batch are equal targets, wherever they stand in the queue
    [Fact]
    public async Task Batch_EveryProgramIsAnOrdinaryTarget_NotOnlyTheFirst()
    {
        const string steam = @"C:\Program Files (x86)\Steam";
        const string game = @"D:\SteamLibrary\steamapps\common\Zorbix Steam Edition";
        using var world = new ScanWorld();
        world.Anchors.Add("steam", "Steam", steam, icon: $@"{steam}\steam.exe", publisher: "Valve");
        world.Anchors.Add("first", "Quillbert", @"C:\Program Files\Quillbert");
        world.Anchors.Add("zx", "Zorbix Steam Edition", game, uninstall: $"\"{steam}\\steam.exe\" steam://uninstall/123");
        var own = $@"{world.Anchors.System.Environment.GetKnownFolder(KnownFolder.RoamingAppData)}\zorbix-steam-edition";
        world.Anchors.Files.AddFile($@"{steam}\steam.exe").AddFile($@"{game}\x.exe").AddFile($@"{own}\cache.bin").AddFile(@"C:\Program Files\Quillbert\q.exe");
        var targets = RemovalTargets.ForBatch([await world.CaptureAsync("first"), await world.CaptureAsync("zx")]);

        var result = await world.LeftoversAsync(targets);

        Assert.Empty(targets.Additional);
        var data = ScanWorld.At(result, own)!;
        Assert.True(data.IsSelectable); // the launcher word of the second program counts too
        var alone = ScanWorld.At(await world.LeftoversAsync(await world.CaptureAsync("zx")), own)!;
        Assert.Equal((alone.Confidence, alone.IsSelectedByDefault), (data.Confidence, data.IsSelectedByDefault)); // exactly as when it is removed alone
        Assert.True(ScanWorld.At(result, game)!.IsSelectedByDefault);
        Assert.Equal("Zorbix Steam Edition", data.Owner.Anchors.DisplayName);
        Assert.Equal("Quillbert", ScanWorld.At(result, @"C:\Program Files\Quillbert")!.Owner.Anchors.DisplayName);
        Assert.Null(ScanWorld.At(result, $@"{steam}\steam.exe"));
    }

    [Theory]
    [InlineData("Nebula", "Nebula Launcher", "nebula")] // safety-1 S1-1 A: the only word of the game is the launcher's
    [InlineData("Ark Steam Edition", "Ark Steam Edition DLC", "steam")] // S1-1 B: no other word long enough
    public async Task LauncherWordOnlyName_FolderSharedWithAnotherProgram_NotSelectable(string name, string other, string exe)
    {
        const string game = @"D:\Lib\common\thegame";
        using var world = new ScanWorld();
        world.Anchors.Add("other", other, @"D:\Other");
        world.Anchors.Add("zx", name, game, uninstall: $@"""D:\NL\{exe}.exe"" {exe}://uninstall/123");
        var own = $@"{world.Anchors.System.Environment.GetKnownFolder(KnownFolder.RoamingAppData)}\{name}";
        world.Anchors.Files.AddFile($@"D:\NL\{exe}.exe").AddFile($@"{game}\x.exe").AddFile($@"{own}\cache.bin");

        var result = await world.LeftoversAsync(await world.CaptureAsync("zx"));

        Assert.False(ScanWorld.At(result, own)!.IsSelectable);
    }

    [Fact]
    public async Task SteamEditionGame_AnotherProgramWithTheSameGameWord_StillConflicts()
    {
        const string game = @"D:\Lib\common\Zorbix Steam Edition";
        using var world = new ScanWorld();
        world.Anchors.Add("other", "Zorbix", @"D:\Other");
        world.Anchors.Add("zx", "Zorbix Steam Edition", game, uninstall: @"""D:\NL\steam.exe"" steam://uninstall/123");
        var own = $@"{world.Anchors.System.Environment.GetKnownFolder(KnownFolder.RoamingAppData)}\zorbix-steam-edition";
        world.Anchors.Files.AddFile(@"D:\NL\steam.exe").AddFile($@"{game}\x.exe").AddFile($@"{own}\cache.bin");

        var result = await world.LeftoversAsync(await world.CaptureAsync("zx"));

        Assert.False(ScanWorld.At(result, own)!.IsSelectable);
    }

    [Theory] // safety-1 S1-2, safety-2 S2-1
    [InlineData("Steam")]
    [InlineData("Games (Steam)")]
    [InlineData("Steam+Epic")]
    public async Task SteamEditionGame_FolderWithItsExeUnderSteamSubfolder_IsStillRemovedOnlyWhenEmpty(string sub)
    {
        const string steam = @"C:\Program Files (x86)\Steam";
        const string folder = @"D:\Stuff\Qwerty";
        using var world = new ScanWorld();
        world.Anchors.Add("zx", "Zorbix Steam Edition", folder, icon: $@"{folder}\{sub}\zx.exe",
            uninstall: $"\"{steam}\\steam.exe\" steam://uninstall/123");
        world.Anchors.Files.AddFile($@"{steam}\steam.exe").AddFile($@"{folder}\{sub}\zx.exe").AddFile($@"{folder}\Other\a.dat");

        var result = await world.LeftoversAsync(await world.CaptureAsync("zx"));

        Assert.Equal(ContentMode.IfEmpty, ScanWorld.At(result, folder)!.Contents!.Mode);
    }
}
