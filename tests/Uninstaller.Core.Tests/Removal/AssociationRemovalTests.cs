using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>F-036 FR-2…FR-6 on the real executors with fakes (S-17): reset before the tree, re-checks, the original value comes back.</summary>
public sealed class AssociationRemovalTests
{
    private const string Classes = @"Software\Classes";
    private const string ProgIdName = "Discord.Document";
    private static readonly string Command = $"\"{Exe}\" \"%1\"";

    private readonly RemovalFixture _f = new();

    private void Arrange(string command = "")
    {
        _f.Registry.AddValue(Cu, View, $@"{Classes}\{ProgIdName}\shell\open\command", string.Empty, RegistryValue.String(command.Length == 0 ? Command : command))
            .AddValue(Cu, View, $@"{Classes}\{ProgIdName}", string.Empty, RegistryValue.String("Discord document"))
            .AddValue(Cu, View, $@"{Classes}\.foo", string.Empty, RegistryValue.String(ProgIdName))
            .AddValue(Cu, View, $@"{Classes}\.foo", "Content Type", RegistryValue.String("text/foo"));
    }

    private Evidence Proof(string? progId = null) => new(EvidenceKind.AssociationHandler, Confidence.High, _f.Targets.Primary.Program, "proof",
        [new(EvidenceDataKeys.Exe, Exe), new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand), .. progId is null ? [] : new KeyValuePair<string, string>[] { new(EvidenceDataKeys.ProgId, progId) }],
        coversContents: progId is null);

    private Finding Make(FindingTarget target, Evidence evidence) =>
        Finding.Create(new Candidate(target, FindingGroup.Associations, [evidence]), _f.Targets.Primary, _f.Targets);

    private Finding Tree(string progId = ProgIdName) =>
        Whole(Make(new RegistryKeyTarget(_f.World.Key($@"HKCU\{Classes}\{progId}")), Proof()));

    private Finding Reset(string ext = ".foo", string progId = ProgIdName, string container = Classes) =>
        Make(new AssociationResetTarget(_f.World.Key($@"HKCU\{container}\{ext}"), progId), Proof(progId));

    private Finding CommandValue(string key) =>
        Make(new RegistryValueTarget(_f.World.Key($@"HKCU\{key}"), string.Empty), Proof());

    private ForeignInstallIndex Index()
    {
        var root = new AnchorRoot(_f.Normalizer.Normalize(App, PathInputKind.Literal).Value!, AnchorRootSource.InstallLocation);
        return new(_f.Targets, 1, [], PathTrie.Build([]), new() { [_f.Targets.Primary] = [(root, RootTrust.Full)] });
    }

    private Task<RemovalSummary> Run(params Finding[] items) =>
        _f.Executor().ExecuteAsync(new(_f.Targets, [.. items]), Index(), cancellationToken: Ct);

    private bool Has(string key, string name = "") => _f.Registry.GetValueBytes(Cu, View, key, name) is not null;

    private static (RemovalStatus, string?) At(RemovalSummary summary, int i) => (summary.Items[i].Status, summary.Items[i].ReasonCode);

    [Fact]
    public async Task AC04_ResetFirstThenTheTree_ValueOnlyLeavesTheExtensionKeyAndItsNeighbours()
    {
        Arrange();

        var summary = await Run(Tree(), Reset()); // the tree is listed first, the executor still resets first

        Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.Quarantined, i.Status));
        Assert.False(Has($@"{Classes}\.foo"));
        Assert.True(Has($@"{Classes}\.foo", "Content Type"));
        Assert.False(_f.Registry.KeyExists(Cu, View, $@"{Classes}\{ProgIdName}"));
    }

    [Fact]
    public async Task AC04_ResetNotSelected_TheProgIdAndItsContentStay()
    {
        Arrange();
        var before = _f.World.Mutations.All.Count;

        var summary = await Run(Tree());

        Assert.Equal((RemovalStatus.Skipped, "BindingRemains"), At(summary, 0));
        Assert.True(Has($@"{Classes}\{ProgIdName}\shell\open\command"));
        Assert.Equal(before, _f.World.Mutations.All.Count);
    }

    [Fact]
    public async Task AC04_ResetSkipped_TheProgIdStays_AndAnOpenWithReferenceAloneAlsoKeepsIt()
    {
        Arrange();
        _f.Registry.SetValue(Cu, View, $@"{Classes}\.foo", string.Empty, RegistryValue.String("Other.Document"));
        _f.Registry.AddValue(Cu, View, $@"{Classes}\.bar\OpenWithProgids", ProgIdName, RegistryValue.String(string.Empty));

        var summary = await Run(Reset(), Tree());

        Assert.Equal((RemovalStatus.Skipped, "ObjectChanged"), At(summary, 0));
        Assert.Equal((RemovalStatus.Skipped, "BindingRemains"), At(summary, 1));
        Assert.True(Has($@"{Classes}\.foo"));
        Assert.True(Has($@"{Classes}\{ProgIdName}\shell\open\command"));
    }

    [Theory]
    [InlineData("progid")]
    [InlineData("command")]
    [InlineData("link")]
    [InlineData("denied")]
    public async Task AC04_ChangedAfterTheSearch_NothingIsChanged(string change)
    {
        Arrange();
        switch (change)
        {
            case "progid":
                _f.Registry.SetValue(Cu, View, $@"{Classes}\.foo", string.Empty, RegistryValue.String("discord.document2"));
                break;
            case "command":
                _f.Registry.SetValue(Cu, View, $@"{Classes}\{ProgIdName}\shell\open\command", string.Empty, RegistryValue.String("\"C:\\Other\\o.exe\" \"%1\""));
                break;
            case "link":
                _f.Registry.DeleteKeyTree(Cu, View, $@"{Classes}\.foo");
                _f.Registry.AddLink(Cu, View, $@"{Classes}\.foo", @"\REGISTRY\USER\Elsewhere");
                break;
            default:
                _f.Registry.DenyAccess(Cu, View, $@"{Classes}\.foo");
                break;
        }

        var before = _f.World.Mutations.All.Count;
        var summary = await Run(Reset(), Tree());

        Assert.NotEqual(RemovalStatus.Quarantined, summary.Items[0].Status); // the reset is never done
        if (change == "progid")
        {
            // another handler now: no extension is bound to the own ProgID any more, so only its tree may go — and the extension stays
            Assert.Equal(RemovalStatus.Quarantined, summary.Items[1].Status);
            Assert.True(Has($@"{Classes}\.foo"));
            return;
        }

        Assert.NotEqual(RemovalStatus.Quarantined, summary.Items[1].Status);
        Assert.Equal(before, _f.World.Mutations.All.Count);
        Assert.True(_f.Registry.KeyExists(Cu, View, $@"{Classes}\{ProgIdName}\shell\open\command"));
    }

    [Fact]
    public async Task AC04_CancelledBeforeTheChange_NotExecuted()
    {
        Arrange();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var summary = await _f.Executor().ExecuteAsync(new(_f.Targets, [Reset()]), Index(), cancellationToken: cts.Token);

        Assert.Equal(RemovalStatus.NotExecuted, summary.Items[0].Status);
        Assert.True(Has($@"{Classes}\.foo"));
    }

    [Fact]
    public async Task AC03_FileExtsChoiceIsProtected_OpenWithAndAnUnexpectedKeyAreRefused()
    {
        Arrange();
        const string fileExts = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.foo";
        _f.Registry.AddValue(Cu, View, fileExts + @"\UserChoice", "ProgId", RegistryValue.String(ProgIdName));
        _f.Registry.AddValue(Cu, View, @"Software\Microsoft\Windows\CurrentVersion\OpenWith\FileExts\.foo", string.Empty, RegistryValue.String(ProgIdName));
        var before = _f.World.Mutations.All.Count;

        var summary = await Run(
            Make(new AssociationResetTarget(_f.World.Key(@"HKCU\" + fileExts), ProgIdName), Proof(ProgIdName)),
            Make(new AssociationResetTarget(_f.World.Key(@"HKCU\Software\Microsoft\Windows\CurrentVersion\OpenWith\FileExts\.foo"), ProgIdName), Proof(ProgIdName)),
            Make(new AssociationResetTarget(_f.World.Key($@"HKCU\{Classes}\SystemFileAssociations\.foo"), ProgIdName), Proof(ProgIdName)));

        Assert.Equal((RemovalStatus.Skipped, "ProtectedChoice"), At(summary, 0));
        Assert.All(summary.Items.Skip(1), i => Assert.Equal(RemovalStatus.Skipped, i.Status));
        Assert.Equal(before, _f.World.Mutations.All.Count);
    }

    [Fact]
    public async Task AC02_VerbsHandlersAndTheirParentsAreRefused_OnlyTheOwnCommandValueGoes()
    {
        _f.Registry.AddValue(Cu, View, $@"{Classes}\SystemFileAssociations\image\shell\edit\command", string.Empty, RegistryValue.String(Command))
            .AddValue(Cu, View, $@"{Classes}\txtfile\shell\open\command", string.Empty, RegistryValue.String(Command))
            .AddValue(Cu, View, $@"{Classes}\txtfile\shell\open", "Icon", RegistryValue.String("x"))
            .AddValue(Cu, View, $@"{Classes}\txtfile", string.Empty, RegistryValue.String("Text Document"));

        var summary = await Run(
            Whole(Make(new RegistryKeyTarget(_f.World.Key($@"HKCU\{Classes}\SystemFileAssociations\image\shell\edit")), Proof())),
            Whole(Make(new RegistryKeyTarget(_f.World.Key($@"HKCU\{Classes}\txtfile\shell\open")), Proof())),
            Make(new RegistryValueTarget(_f.World.Key($@"HKCU\{Classes}\txtfile"), string.Empty), Proof()),
            Make(new RegistryValueTarget(_f.World.Key($@"HKCU\{Classes}\txtfile\shell\open"), "Icon"), Proof()),
            CommandValue($@"{Classes}\txtfile\shell\open\command"));

        Assert.All(summary.Items.Take(4), i => Assert.Equal(RemovalStatus.Skipped, i.Status));
        Assert.Equal((RemovalStatus.Quarantined, (string?)null), At(summary, 4));
        Assert.False(Has($@"{Classes}\txtfile\shell\open\command"));
        Assert.True(_f.Registry.KeyExists(Cu, View, $@"{Classes}\txtfile\shell\open\command"));
        Assert.True(Has($@"{Classes}\txtfile\shell\open", "Icon"));
        Assert.True(Has($@"{Classes}\txtfile"));
        Assert.True(_f.Registry.KeyExists(Cu, View, $@"{Classes}\SystemFileAssociations\image\shell\edit\command"));
    }

    [Fact]
    public async Task AC02_CommandChangedToAForeignProgram_IsNotRemoved()
    {
        _f.Registry.AddValue(Cu, View, $@"{Classes}\txtfile\shell\open\command", string.Empty, RegistryValue.String("\"C:\\Other\\o.exe\" \"%1\""));

        var summary = await Run(CommandValue($@"{Classes}\txtfile\shell\open\command"));

        Assert.Equal((RemovalStatus.Skipped, "ObjectChanged"), At(summary, 0));
        Assert.True(Has($@"{Classes}\txtfile\shell\open\command"));
    }

    [Fact]
    public async Task UnquotedCommand_TheRecheckAndTheRestoreReadItToo()
    {
        Arrange(Exe + " \"%1\"");

        var removed = await Run(Reset());
        Assert.Equal(RemovalStatus.Quarantined, removed.Items[0].Status);

        var store = _f.World.CreateStore();
        var operation = (await store.EnumerateAsync(Ct)).Single().OperationId;
        using var restore = new RestoreExecutor(store, [new FileRemovalHandler(), new RegistryRemovalHandler()], _f.World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(new(targets, 1, [], PathTrie.Build([]), [])));
        var restored = await restore.RestoreAsync(new(operation), cancellationToken: Ct);

        Assert.Equal(RestoreStatus.Restored, Assert.Single(restored.Items).Outcome.Status);
    }

    [Fact]
    public async Task AC05_TwoRegistrations_OnlyOneIsResetAndRestored_BothOperationsAreJournaled_NeighboursKept()
    {
        Arrange();
        _f.Registry.AddValue(Cu, View, $@"{Classes}\WOW6432Node\.foo", string.Empty, RegistryValue.String(ProgIdName))
            .AddValue(Cu, View, $@"{Classes}\WOW6432Node\{ProgIdName}\shell\open\command", string.Empty, RegistryValue.String(Command));

        var removed = await Run(Reset());

        Assert.Equal(RemovalStatus.Quarantined, removed.Items[0].Status);
        Assert.False(Has($@"{Classes}\.foo"));
        Assert.True(Has($@"{Classes}\.foo", "Content Type"));
        Assert.True(Has($@"{Classes}\WOW6432Node\.foo"));
        // The export precedes the only deletion, which is that one value (never the key).
        var mutations = _f.World.Mutations.All;
        var deletion = Assert.Single(mutations, m => m.Kind == MutationKind.DeleteRegistryValue);
        Assert.Contains(mutations.TakeWhile(m => m != deletion), m => m.Kind == MutationKind.WriteFileAtomic && m.Target.EndsWith(".reg", StringComparison.Ordinal));
        Assert.DoesNotContain(mutations, m => m.Kind == MutationKind.DeleteRegistryKeyTree);
        var planned = _f.World.Journal.Entries.Where(e => e.Target?.Type == JournalTargetType.AssociationReset).Select(e => e.Kind).ToList();
        Assert.Equal([JournalActionKind.RemovalPlanned, JournalActionKind.RemovalActionResult, JournalActionKind.RemovalItemResult], planned);
        var store = _f.World.CreateStore();
        var operation = (await store.EnumerateAsync(Ct)).Single().OperationId;

        using var restore = new RestoreExecutor(store, [new FileRemovalHandler(), new RegistryRemovalHandler()], _f.World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(new(targets, 1, [], PathTrie.Build([]), [])));
        var restored = await restore.RestoreAsync(new(operation), cancellationToken: Ct);

        Assert.Equal(RestoreStatus.Restored, Assert.Single(restored.Items).Outcome.Status);
        Assert.Equal(RegistryValue.String(ProgIdName), _f.Registry.GetValue(Cu, View, $@"{Classes}\.foo", string.Empty));
        Assert.True(Has($@"{Classes}\.foo", "Content Type"));
        Assert.Contains(_f.World.Journal.Entries, e => e.Kind == JournalActionKind.Restored);
    }

    [Theory]
    [InlineData("DelegateExecute")]
    [InlineData("shellex")]
    public async Task S1_1_ForgedTreeOverForeignContent_IsNotMoved(string content)
    {
        Arrange();
        if (content == "shellex")
        {
            _f.Registry.AddKey(Cu, View, $@"{Classes}\{ProgIdName}\shellex\ContextMenuHandlers\{{ABCD}}");
        }
        else
        {
            _f.Registry.AddValue(Cu, View, $@"{Classes}\{ProgIdName}\shell\open\command", "DelegateExecute", RegistryValue.String("{1}"));
        }

        var summary = await Run(Reset(), Tree());

        Assert.Equal((RemovalStatus.Skipped, "ObjectChanged"), At(summary, 1));
        Assert.True(_f.Registry.KeyExists(Cu, View, $@"{Classes}\{ProgIdName}\shell\open\command"));
    }

    [Fact]
    public async Task S2_1_ForgedTreeOfAProgIdNamedLikeAnotherInstalledProgram_IsNotMoved()
    {
        Arrange();
        var other = new IndexedProgram(new("o"), "Discord Rival", null, [_f.Normalizer.Normalize(@"C:\Rival", PathInputKind.Literal).Value!],
            [], [], [], NameProfile.Create("Discord Rival", null, []));
        var root = new AnchorRoot(_f.Normalizer.Normalize(App, PathInputKind.Literal).Value!, AnchorRootSource.InstallLocation);
        var index = new ForeignInstallIndex(_f.Targets, 1, [other], PathTrie.Build([other]), new() { [_f.Targets.Primary] = [(root, RootTrust.Full)] });

        var summary = await _f.Executor().ExecuteAsync(new(_f.Targets, [Reset(), Tree()]), index, cancellationToken: Ct);

        Assert.Equal((RemovalStatus.Skipped, "ObjectChanged"), At(summary, 1));
        Assert.True(_f.Registry.KeyExists(Cu, View, $@"{Classes}\{ProgIdName}\shell\open\command"));
    }

    [Fact]
    public async Task AC04_ExportFailed_TheResetFails_TheValueStaysAndSoDoesTheProgId()
    {
        Arrange();
        _f.Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.AtomicWriteTemp && path.EndsWith(".reg", StringComparison.Ordinal))
            {
                _f.Fs.InjectFault(op, path, IoErrorKind.DiskFull);
            }
        };

        var summary = await Run(Reset(), Tree());

        Assert.Equal((RemovalStatus.Failed, "BackupFailed"), At(summary, 0));
        Assert.Equal((RemovalStatus.Skipped, "BindingRemains"), At(summary, 1));
        Assert.Equal(RegistryValue.String(ProgIdName), _f.Registry.GetValue(Cu, View, $@"{Classes}\.foo", string.Empty));
        Assert.True(Has($@"{Classes}\{ProgIdName}\shell\open\command"));
        Assert.Empty(_f.World.Mutations.Removals);
    }

    [Fact]
    public async Task FR2_AVerbOfAnotherHandlerAppearsAfterTheSearch_TheTreeIsNotMoved_TheResetStillIs()
    {
        Arrange();
        _f.Registry.AddValue(Cu, View, $@"{Classes}\{ProgIdName}\shell\print\command", string.Empty, RegistryValue.String("\"C:\\Other\\o.exe\" \"%1\""));

        var summary = await Run(Reset(), Tree());

        Assert.Equal(RemovalStatus.Quarantined, summary.Items[0].Status);
        Assert.Equal((RemovalStatus.Skipped, "ObjectChanged"), At(summary, 1));
        Assert.True(Has($@"{Classes}\{ProgIdName}\shell\print\command"));
    }

    [Fact]
    public async Task AC05_TreeAndResetRemovedTogether_RestoredTogether_TheKeyBeforeTheValue()
    {
        Arrange();
        Assert.All((await Run(Tree(), Reset())).Items, i => Assert.Equal(RemovalStatus.Quarantined, i.Status));
        var store = _f.World.CreateStore();
        var operation = (await store.EnumerateAsync(Ct)).Single().OperationId;

        using var restore = new RestoreExecutor(store, [new FileRemovalHandler(), new RegistryRemovalHandler()], _f.World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(new(targets, 1, [], PathTrie.Build([]), [])));
        var restored = await restore.RestoreAsync(new(operation), cancellationToken: Ct);

        Assert.All(restored.Items, i => Assert.Equal(RestoreStatus.Restored, i.Outcome.Status));
        Assert.EndsWith(ProgIdName, restored.Items[0].Outcome.ActualPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".foo", restored.Items[1].Outcome.ActualPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(RegistryValue.String(ProgIdName), _f.Registry.GetValue(Cu, View, $@"{Classes}\.foo", string.Empty));
        Assert.True(Has($@"{Classes}\{ProgIdName}\shell\open\command"));
    }

    [Fact]
    public async Task AC06_TheRecordsOwnProgramReinstalled_OwnsTheExe_StillRestored()
    {
        Arrange();
        Assert.Equal(RemovalStatus.Quarantined, (await Run(Reset())).Items[0].Status);
        var store = _f.World.CreateStore();
        var operation = (await store.EnumerateAsync(Ct)).Single().OperationId;

        using var restore = new RestoreExecutor(store, [new FileRemovalHandler(), new RegistryRemovalHandler()], _f.World.Journal, (targets, _) =>
        {
            var own = new IndexedProgram(targets.Primary.Program, "Discord", targets.Primary, [_f.Normalizer.Normalize(App, PathInputKind.Literal).Value!],
                [], [], [], NameProfile.Create("Discord", null, []));
            return Task.FromResult<ForeignInstallIndex?>(new(targets, 1, [own], PathTrie.Build([own]), []));
        });
        var restored = await restore.RestoreAsync(new(operation), cancellationToken: Ct);

        Assert.Equal(RestoreStatus.Restored, Assert.Single(restored.Items).Outcome.Status);
    }

    [Theory]
    [InlineData("newHandler", "ValueExists")]
    [InlineData("progIdGone", "ProgIdMissing")]
    [InlineData("otherPortable", "ProgIdChanged")]
    [InlineData("progIdForeign", "ProgIdChanged")]
    [InlineData("noIndex", "ProgramListUnavailable")]
    public async Task AC06_NotRestoredWhenTheSituationChanged_TheCopyIsKept(string change, string reason)
    {
        Arrange();
        var removed = await Run(Reset());
        Assert.Equal(RemovalStatus.Quarantined, removed.Items[0].Status);
        switch (change)
        {
            case "newHandler":
                _f.Registry.SetValue(Cu, View, $@"{Classes}\.foo", string.Empty, RegistryValue.String("Other.Document"));
                break;
            case "progIdGone":
                _f.Registry.DeleteKeyTree(Cu, View, $@"{Classes}\{ProgIdName}");
                break;
            case "otherPortable": // a command to an exe nobody owns, but not the original owner's
                _f.Registry.SetValue(Cu, View, $@"{Classes}\{ProgIdName}\shell\open\command", string.Empty, RegistryValue.String("\"C:\\Portable\\p.exe\" \"%1\""));
                break;
            case "progIdForeign":
                _f.Registry.SetValue(Cu, View, $@"{Classes}\{ProgIdName}\shell\open\command", string.Empty, RegistryValue.String("\"C:\\Other\\o.exe\" \"%1\""));
                break;
        }

        var store = _f.World.CreateStore();
        var operation = (await store.EnumerateAsync(Ct)).Single().OperationId;
        var foreign = new IndexedProgram(new("other"), "Other", null, [_f.Normalizer.Normalize(@"C:\Other", PathInputKind.Literal).Value!],
            [], [], [], NameProfile.Create("Other", null, []));
        using var restore = new RestoreExecutor(store, [new FileRemovalHandler(), new RegistryRemovalHandler()], _f.World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(change == "noIndex" ? null : new(targets, 1, [foreign], PathTrie.Build([foreign]), [])));

        var restored = await restore.RestoreAsync(new(operation), cancellationToken: Ct);

        var item = Assert.Single(restored.Items).Outcome;
        Assert.NotEqual(RestoreStatus.Restored, item.Status);
        Assert.Contains(reason, item.Reason ?? string.Empty);
        Assert.Equal(change == "newHandler" ? RegistryValue.String("Other.Document") : null, _f.Registry.GetValue(Cu, View, $@"{Classes}\.foo", string.Empty));
        Assert.Equal(QuarantineItemState.InQuarantine, (await store.EnumerateAsync(Ct)).Single().Parts.Single().Items.Single().State);
    }

    private const string FileExts = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts";

    private Finding Listed(string key, string progId = ProgIdName) =>
        Make(new RegistryValueTarget(_f.World.Key($@"HKCU\{key}"), progId), Proof(progId));

    private void ArrangeLists()
    {
        Arrange();
        _f.Registry.AddValue(Cu, View, $@"{Classes}\.foo\OpenWithProgids", ProgIdName, RegistryValue.String(string.Empty))
            .AddValue(Cu, View, $@"{Classes}\.foo\OpenWithProgids", "Other.Document", RegistryValue.String(string.Empty))
            .AddValue(Cu, View, $@"{FileExts}\.foo\OpenWithProgids", ProgIdName, RegistryValue.None());
    }

    // P-93 item 3: the program's own entries of the "open with" lists go first, then the ProgID has no binding left.
    [Fact]
    public async Task OpenWithEntries_AreRemovedBeforeTheTree_NeighboursStay_AndComeBack()
    {
        ArrangeLists();

        var summary = await Run(Tree(), Reset(), Listed($@"{Classes}\.foo\OpenWithProgids"), Listed($@"{FileExts}\.foo\OpenWithProgids"));

        Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.Quarantined, i.Status));
        Assert.False(_f.Registry.KeyExists(Cu, View, $@"{Classes}\{ProgIdName}"));
        Assert.False(Has($@"{Classes}\.foo\OpenWithProgids", ProgIdName));
        Assert.False(Has($@"{FileExts}\.foo\OpenWithProgids", ProgIdName));
        Assert.True(Has($@"{Classes}\.foo\OpenWithProgids", "Other.Document"));

        var store = _f.World.CreateStore();
        var operation = (await store.EnumerateAsync(Ct)).Single().OperationId;
        using var restore = new RestoreExecutor(store, [new FileRemovalHandler(), new RegistryRemovalHandler()], _f.World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(new(targets, 1, [], PathTrie.Build([]), [])));
        var restored = await restore.RestoreAsync(new(operation), cancellationToken: Ct);

        Assert.All(restored.Items, i => Assert.Equal(RestoreStatus.Restored, i.Outcome.Status));
        Assert.True(Has($@"{Classes}\.foo\OpenWithProgids", ProgIdName));
        Assert.True(Has($@"{FileExts}\.foo\OpenWithProgids", ProgIdName));
    }

    [Fact]
    public async Task OpenWithEntryNotSelected_TheProgIdStays()
    {
        ArrangeLists();

        var summary = await Run(Tree(), Reset(), Listed($@"{Classes}\.foo\OpenWithProgids"));

        Assert.Equal((RemovalStatus.Skipped, "BindingRemains"), At(summary, 0));
        Assert.True(Has($@"{Classes}\{ProgIdName}\shell\open\command"));
    }

    [Theory]
    [InlineData("command")]
    [InlineData("foreignName")]
    public async Task OpenWithEntry_ThatIsNotProvenOwnNow_Stays(string change)
    {
        ArrangeLists();
        var list = $@"{Classes}\.foo\OpenWithProgids";
        var finding = Listed(list);
        if (change == "command")
        {
            _f.Registry.SetValue(Cu, View, $@"{Classes}\{ProgIdName}\shell\open\command", string.Empty, RegistryValue.String("\"C:\\Other\\o.exe\" \"%1\""));
        }
        else
        {
            finding = Make(new RegistryValueTarget(_f.World.Key($@"HKCU\{list}"), "Other.Document"), Proof(ProgIdName));
        }

        var before = _f.World.Mutations.All.Count;
        var summary = await Run(finding);

        Assert.Equal(RemovalStatus.Skipped, summary.Items[0].Status);
        Assert.Equal(before, _f.World.Mutations.All.Count);
    }
}
