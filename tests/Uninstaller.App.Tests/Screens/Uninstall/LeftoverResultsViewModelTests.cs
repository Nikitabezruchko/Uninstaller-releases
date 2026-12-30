using System.Diagnostics;
using System.Runtime.InteropServices;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Screens.Uninstall;

/// <summary>F-059. The main rule: what is sent for removal is exactly what is shown as checked.</summary>
public sealed class LeftoverResultsViewModelTests
{
    private readonly Findings _f = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PathActions_AreTypedAndLeaveTheSelectionIntact(bool batch)
    {
        const string file = @"C:\a b\file,one.exe";
        const string folder = @"C:\folder";
        var shell = new FakeShellLauncher();
        var notices = new UiNotices();
        var localizer = ProgramTestData.Localizer(AppLanguage.Ru);
        var copied = new List<string>();
        var actions = new ResultPathActions(shell, notices, localizer, copied.Add);
        var scan = Findings.Scan([_f.File(file), _f.Folder(folder), _f.Key(@"Software\Foo")]);
        var vm = new LeftoverResultsViewModel(scan, "Discord", id => id.Value, true, localizer,
            batch: batch ? [_f.Main.Program] : null, pathActions: actions);
        var before = vm.Rows.Select(row => row.IsChecked).ToArray();

        foreach (var row in vm.Rows.Where(row => row.IsFile))
        {
            Assert.Same(actions, row.PathActions);
            await actions.OpenLocationCommand.ExecuteAsync(row.PathTarget);
        }

        var fileRow = Row(vm, "file,one.exe");
        Assert.Null(Row(vm, "Foo").PathActions);
        Assert.Contains((file, false), shell.OpenedLocations);
        Assert.Contains((folder, true), shell.OpenedLocations);
        shell.Failure = new SystemIoException(IoErrorKind.NotFound, file);
        await actions.OpenLocationCommand.ExecuteAsync(fileRow.PathTarget);
        Assert.Equal(localizer["Results.LocationMissing"], notices.Toast);
        actions.CopyPathCommand.Execute(fileRow.PathTarget);
        Assert.Equal([file], copied);
        Assert.Equal(before, vm.Rows.Select(row => row.IsChecked));
    }

    [Fact]
    public void PathActions_ReportsAClipboardError()
    {
        var notices = new UiNotices();
        var localizer = ProgramTestData.Localizer(AppLanguage.Ru);
        var actions = new ResultPathActions(new FakeShellLauncher(), notices, localizer, _ => throw new ExternalException());

        actions.CopyPathCommand.Execute(_f.File(@"C:\a\file.exe").Target);

        Assert.Equal(localizer["Results.CopyPathFailed"], notices.Toast);
    }

    private static ResultRow Row(LeftoverResultsViewModel vm, string end) =>
        vm.Rows.Single(r => r.Name.EndsWith(end, StringComparison.OrdinalIgnoreCase));

    private static ResultGroupItem Group(LeftoverResultsViewModel vm, FindingGroup group) => vm.Groups.Single(g => g.Group == group);

    private static string[] Sent(LeftoverResultsViewModel vm)
    {
        IReadOnlySet<FindingId>? sent = null;
        var calls = 0;
        vm.RemoveRequested += s =>
        {
            sent = s;
            calls++;
        };
        vm.RemoveCommand.Execute(null);
        vm.RemoveCommand.Execute(null);
        Assert.Equal(1, calls); // AC-9: once
        return [.. vm.Rows.Where(r => sent!.Contains(r.Id)).Select(r => r.Name.Split('\\')[^1]).Order(StringComparer.Ordinal)];
    }

    private LeftoverResultsViewModel Basic(bool showLow = true) => Findings.Screen(
        [
            _f.File(@"C:\x\high.dat", size: 1_536_000),
            _f.File(@"C:\x\medium.dat", Confidence.Medium),
            _f.File(@"C:\x\low.dat", Confidence.Low),
            _f.Key(@"Software\A"),
            _f.Key(@"Software\B"),
            _f.File(@"D:\SteamLibrary\discord-rpc.dll", skip: Findings.Driver()),
        ],
        showLow);

    // P-12 R19-1 (S-06, S-11): shown on request inside a folder that can be marked - marking the folder never marks what is another program's
    [Fact]
    public void OfOtherPrograms_InsideAMarkedFolder_IsNeverSent()
    {
        var others = _f.File(@"C:\x\App\shared.dll", skip: _f.OwnedBy("Other"));
        var scan = Findings.Scan([_f.Folder(@"C:\x\App", mode: ContentMode.ElementWise), others]);
        var vm = new LeftoverResultsViewModel(scan, "Discord", id => id.Value, true, ProgramTestData.Localizer(AppLanguage.Ru), showOtherPrograms: true);

        var folder = Row(vm, "App");
        Assert.True(folder.IsChecked);
        vm.ToggleCommand.Execute(folder);
        vm.ToggleCommand.Execute(folder);
        vm.ToggleCommand.Execute(Row(vm, "shared.dll"));

        Assert.False(Row(vm, "shared.dll").IsChecked);
        Assert.Equal(["App"], Sent(vm));
    }

    // BUG-049-03, R6-2: the screen says that such a folder goes with everything in it.
    [Fact]
    public void FolderWhichGoesWithEverythingInIt_SaysSo()
    {
        var folder = _f.Folder(@"C:\x\cache", Confidence.Low);
        var scan = Findings.Scan([folder.WithContents(folder.Contents!.AsTakingEverything()), _f.Folder(@"C:\x\App")]);
        var localizer = ProgramTestData.Localizer(AppLanguage.Ru);
        var vm = new LeftoverResultsViewModel(scan, "Discord", id => id.Value, true, localizer);

        Assert.Equal("Папка будет убрана целиком, со всем содержимым", Row(vm, "cache").Note);
        Assert.Null(Row(vm, "App").Note);
    }

    [Fact]
    public void AC01_02_09_GroupsDefaultsAndConflict()
    {
        var vm = Basic();

        Assert.Equal([FindingGroup.Files, FindingGroup.Registry, FindingGroup.Skipped], vm.Groups.Select(g => g.Group));
        Assert.Equal([3, 2, 1], vm.Groups.Select(g => g.Rows.Count));
        Assert.False(Row(vm, "low.dat").IsChecked);
        Assert.Equal("Найдено остатков: 5", vm.Title);
        Assert.StartsWith("Выбрано: 4", vm.SelectionText, StringComparison.Ordinal);

        var conflict = Row(vm, "discord-rpc.dll");
        Assert.StartsWith("Драйвер:", conflict.Reason, StringComparison.Ordinal);
        Assert.False(conflict.CanToggle);
        vm.ToggleCommand.Execute(conflict); // Space
        vm.ToggleCommand.Execute(Group(vm, FindingGroup.Skipped));
        Assert.False(conflict.IsChecked);

        Assert.Equal(["A", "B", "high.dat", "medium.dat"], Sent(vm));
    }

    /// <summary>S-06: what belongs to others is neither shown nor counted nor sent; the ids of the rest stay those of the scan.</summary>
    [Fact]
    public void OfOtherPrograms_NotShown()
    {
        var shared = _f.Folder(@"C:\ProgramData\Logi", Confidence.Medium, ContentMode.IfEmpty, _f.File(@"C:\ProgramData\Logi\own.dat"));
        var scan = Findings.Scan(
        [
            _f.File(@"C:\x\foreign.dll", skip: _f.OwnedBy("Steam")),
            shared.WithContents(shared.Contents!.WithOthers()),
            _f.Folder(@"C:\ProgramData\Acme", Confidence.Medium, ContentMode.IfEmpty),
        ]);
        var vm = new LeftoverResultsViewModel(scan, "Discord", id => id.Value, true, ProgramTestData.Localizer(AppLanguage.Ru));

        Assert.Equal(["own.dat", "Acme"], vm.Rows.Select(r => r.Name.Split('\\')[^1]));
        Assert.All(vm.Rows, r => Assert.Same(scan.All[r.Id.Value], r.Finding));
        Assert.DoesNotContain(vm.Groups, g => g.Group == FindingGroup.Skipped);
        Assert.Equal("Найдено остатков: 2", vm.Title);
        Assert.Equal(["Acme", "own.dat"], Sent(vm));
        Assert.Equal(4, scan.All.Count); // the re-check before the removal still knows them
    }

    // The setting only lists them: nothing of theirs can be marked, and what is sent stays the same.
    [Fact]
    public void OfOtherPrograms_ShownOnRequest_ButNeverMarked()
    {
        var shared = _f.Folder(@"C:\ProgramData\Logi", Confidence.Medium, ContentMode.IfEmpty);
        var scan = Findings.Scan(
        [
            _f.File(@"C:\x\foreign.dll", skip: _f.OwnedBy("Steam")),
            shared.WithContents(shared.Contents!.WithOthers()),
            _f.File(@"C:\x\own.dat"),
        ]);
        var vm = new LeftoverResultsViewModel(scan, "Discord", id => id.Value, true, ProgramTestData.Localizer(AppLanguage.Ru), showOtherPrograms: true);

        Assert.Equal(["foreign.dll", "own.dat"], vm.Rows.Select(r => r.Name.Split('\\')[^1]));
        var foreign = vm.Rows[0];
        Assert.False(foreign.IsSelectable);
        vm.ToggleCommand.Execute(foreign);
        Assert.False(foreign.IsChecked);
        Assert.Contains(vm.Groups, g => g.Group == FindingGroup.Skipped);
        Assert.Equal(["own.dat"], Sent(vm));
    }

    [Fact]
    public void AC03_GroupBoxHasThreeStates()
    {
        var vm = Basic();
        var files = Group(vm, FindingGroup.Files);
        Assert.Null(files.IsChecked);

        vm.ToggleCommand.Execute(files);
        Assert.True(files.IsChecked);
        Assert.All(files.Rows, r => Assert.True(r.IsChecked));

        vm.ToggleCommand.Execute(files);
        Assert.False(files.IsChecked);
        Assert.All(files.Rows, r => Assert.False(r.IsChecked));
    }

    [Fact]
    public void AC04_05_AdditionalTargetsNotCheckedByDefault_SavesChecked()
    {
        var vm = Findings.Screen(
        [
            _f.File(@"C:\x\a.dat"),
            _f.File(@"C:\x\game.cfg", owner: _f.Extra),
            _f.File(@"C:\x\slot.sav", group: FindingGroup.Saves),
        ]);

        var section = Assert.IsType<ResultSectionItem>(vm.Items.Single(i => i is ResultSectionItem));
        Assert.Equal(("Game A", "по умолчанию не отмечено"), (section.Title, section.Note));
        Assert.True(vm.Items.IndexOf(section) > vm.Items.IndexOf(Row(vm, "a.dat")));
        Assert.False(Row(vm, "game.cfg").IsChecked);
        Assert.True(Row(vm, "slot.sav").IsChecked); // P-100
    }

    [Fact]
    public void AC10_F069_SectionHeaderOfAGameIsNotShownAboveTheSharedSkippedGroup()
    {
        var vm = Findings.Screen(
            [
                _f.File(@"C:\x\a.dat"),
                _f.File(@"C:\x\low.cfg", Confidence.Low, owner: _f.Extra),
                _f.File(@"D:\SteamLibrary\discord-rpc.dll", skip: Findings.Driver()),
            ],
            showLow: false);

        Assert.DoesNotContain(vm.Items, i => i is ResultSectionItem);
        Assert.Contains(vm.Items, i => i is ResultGroupItem { Group: FindingGroup.Skipped });

        vm.ShowLowConfidence = true; // the game's own group is visible again: the header returns above it, not above "Skipped"
        var section = Assert.IsType<ResultSectionItem>(Assert.Single(vm.Items, i => i is ResultSectionItem));
        var next = Assert.IsType<ResultGroupItem>(vm.Items[vm.Items.IndexOf(section) + 1]);
        Assert.Same(_f.Extra, next.Owner);
    }

    [Fact]
    public void AC06_07_08_HiddenLowIsNeverSelected()
    {
        var hidden = Findings.Screen([_f.File(@"C:\x\l1", Confidence.Low), _f.File(@"C:\x\l2", Confidence.Low)], showLow: false);
        Assert.Equal("Скрыто находок низкой уверенности: 2", hidden.HiddenText);
        Assert.Empty(hidden.Items);

        var vm = Basic();
        vm.ToggleCommand.Execute(Row(vm, "low.dat"));
        Assert.True(Row(vm, "low.dat").IsChecked);

        vm.ShowLowConfidence = false;
        Assert.DoesNotContain(vm.Items, i => ReferenceEquals(i, Row(vm, "low.dat")));
        vm.ShowLowConfidence = true;
        Assert.False(Row(vm, "low.dat").IsChecked);
        vm.ShowLowConfidence = false;

        Assert.Equal(["A", "B", "high.dat", "medium.dat"], Sent(vm));
    }

    // BUG-059-01: everything is hidden - the screen says so instead of looking stuck.
    [Fact]
    public void AllHidden_ShowsTheCard_AndShowingThemMarksNothing()
    {
        var vm = Findings.Screen([_f.File(@"C:\x\l1", Confidence.Low), _f.File(@"C:\x\l2", Confidence.Low)], showLow: false);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.True(vm.IsAllHidden);
        Assert.Equal(
            "Есть ещё 2 находки низкой уверенности: похоже на эту программу, но не точно. Они скрыты настройкой.",
            vm.AllHiddenText);

        vm.ShowHiddenCommand.Execute(null);

        Assert.True(vm.ShowLowConfidence);
        Assert.False(vm.IsAllHidden);
        Assert.Contains(nameof(vm.IsAllHidden), changed);
        Assert.All(vm.Rows, r => Assert.Contains(r, vm.Items));
        Assert.All(vm.Rows, r => Assert.False(r.IsChecked));
        Assert.False(vm.RemoveCommand.CanExecute(null));

        vm.ShowLowConfidence = false;
        Assert.True(vm.IsAllHidden);
    }

    [Theory]
    [InlineData(1, "Есть ещё 1 находка низкой уверенности: похоже на эту программу, но не точно. Она скрыта настройкой.")]
    [InlineData(5, "Есть ещё 5 находок низкой уверенности: похоже на эту программу, но не точно. Они скрыты настройкой.")]
    [InlineData(21, "Есть ещё 21 находка низкой уверенности: похоже на эту программу, но не точно. Она скрыта настройкой.")]
    public void AllHidden_PluralForms(int count, string expected) => Assert.Equal(
        expected,
        Findings.Screen([.. Enumerable.Range(0, count).Select(i => _f.File($@"C:\x\l{i}", Confidence.Low))], showLow: false).AllHiddenText);

    [Fact]
    public void AllHidden_OnlyWhenNothingIsOnScreen()
    {
        var withHigh = Findings.Screen([_f.File(@"C:\x\a"), _f.File(@"C:\x\l", Confidence.Low)], showLow: false);
        var withSkipped = Findings.Screen(
            [_f.File(@"C:\x\dll", skip: Findings.Driver()), _f.File(@"C:\x\l", Confidence.Low)], showLow: false);
        var nothingFound = Findings.Screen([], notChecked: FindingGroup.Registry);
        var shown = Findings.Screen([_f.File(@"C:\x\l", Confidence.Low)]);

        Assert.All([withHigh, withSkipped, nothingFound, shown], vm => Assert.False(vm.IsAllHidden));
        Assert.True(nothingFound.IsEmpty);
        Assert.NotNull(nothingFound.IncompleteText);
        Assert.False(nothingFound.ShowEmptyMessage);
        Assert.True(Findings.Screen([]).ShowEmptyMessage);

        var incomplete = Findings.Screen([_f.File(@"C:\x\l", Confidence.Low)], showLow: false, notChecked: FindingGroup.Registry);
        Assert.True(incomplete.IsAllHidden);
        Assert.NotNull(incomplete.IncompleteText);
    }

    [Fact]
    public void AllHidden_Batch_NoHeadersLeft_AndKeepingDeclinesOnce()
    {
        var scan = Findings.Scan(
            [_f.File(@"C:\x\a", Confidence.Low), _f.File(@"C:\x\b", Confidence.Low, owner: _f.Extra)]);
        var vm = new LeftoverResultsViewModel(scan, "2", id => id.Value, false, ProgramTestData.Localizer(AppLanguage.Ru),
            batch: [_f.Main.Program, _f.Extra.Program]);
        var declined = 0;
        vm.DeclineRequested += () => declined++;

        Assert.True(vm.IsAllHidden);
        Assert.Empty(vm.Items);
        Assert.Contains("на удалённые программы", vm.AllHiddenText, StringComparison.Ordinal);

        vm.DeclineCommand.Execute(null);
        vm.DeclineCommand.Execute(null);

        Assert.Equal(1, declined);
        Assert.False(vm.ShowHiddenCommand.CanExecute(null));
    }

    [Fact]
    public void AC10_11_12_13_NothingSelectedOrNothingSelectable()
    {
        var vm = Findings.Screen([_f.File(@"C:\x\a")]);
        var declined = 0;
        vm.DeclineRequested += () => declined++;
        vm.ToggleCommand.Execute(Row(vm, "a"));
        Assert.False(vm.RemoveCommand.CanExecute(null));
        vm.DeclineCommand.Execute(null);
        vm.DeclineCommand.Execute(null);
        Assert.Equal(1, declined);

        var empty = Findings.Screen([]);
        Assert.True(empty.IsEmpty);
        Assert.False(empty.RemoveCommand.CanExecute(null));
        Assert.True(empty.DeclineCommand.CanExecute(null));

        var skipped = Findings.Screen([_f.File(@"C:\x\dll", skip: Findings.Driver())]);
        Assert.Equal(FindingGroup.Skipped, Assert.Single(skipped.Groups).Group);
        Assert.False(skipped.RemoveCommand.CanExecute(null));
        Assert.True(skipped.DeclineCommand.CanExecute(null));
    }

    [Fact]
    public void AC14_15_17_Texts()
    {
        var vm = Findings.Screen(
            [_f.File(@"C:\x\a", size: 1_536_000), _f.Key(@"Software\A")], notChecked: FindingGroup.Registry);

        Assert.Equal("Поиск неполный: не проверено — Реестр", vm.IncompleteText);
        Assert.Equal("Выбрано: 2 · 1,5 МБ", vm.SelectionText);
        Assert.Equal("—", Row(vm, @"Software\A").SizeText);
        Assert.Equal("Связано с программой", FindingText.Evidence((EvidenceKind)999, ProgramTestData.Localizer(AppLanguage.Ru)));
    }

    [Fact]
    public void Nested_UncheckingInsideAFolder_UnchecksTheFolder()
    {
        var vm = Findings.Screen(
            [_f.Folder(@"C:\x\app", children: [_f.File(@"C:\x\app\keep.dat", size: 10), _f.File(@"C:\x\app\other.dat", size: 5)])]);
        Assert.True(Row(vm, "app").IsChecked);

        vm.ToggleCommand.Execute(Row(vm, "keep.dat"));
        Assert.False(Row(vm, "app").IsChecked);
        Assert.Equal(["other.dat"], Sent(vm));
    }

    [Fact]
    public void Nested_CheckingAndUncheckingAFolder_TakesItsContents()
    {
        var vm = Findings.Screen([_f.Folder(@"C:\x\app", children: [_f.File(@"C:\x\app\a.dat")])]);

        vm.ToggleCommand.Execute(Row(vm, "app"));
        Assert.False(Row(vm, "a.dat").IsChecked);
        Assert.False(vm.RemoveCommand.CanExecute(null));

        vm.ToggleCommand.Execute(Row(vm, "app"));
        Assert.True(Row(vm, "a.dat").IsChecked);
    }

    /// <summary>P-58 safety S1-1 (S-11): a covering folder with an unticked saves row inside is never sent; clicking the folder ticks the rest only.</summary>
    [Fact]
    public void Nested_ClickOnFolder_WithUntickedSavesInside_FolderIsNotSent()
    {
        var vm = Findings.Screen(
            [_f.Folder(@"C:\x\app", children: [_f.File(@"C:\x\app\a.dat"), _f.File(@"C:\x\app\slot.sav", group: FindingGroup.Saves)])]);

        vm.ToggleCommand.Execute(Row(vm, "slot.sav")); // unticked by the user; "app" loses its tick with it
        Assert.False(Row(vm, "app").IsChecked);
        vm.ToggleCommand.Execute(Row(vm, "app"));

        Assert.False(Row(vm, "app").IsChecked);
        Assert.False(Row(vm, "slot.sav").IsChecked);
        Assert.True(Row(vm, "a.dat").IsChecked);

        vm.ToggleCommand.Execute(Row(vm, "slot.sav")); // the saves are ticked by their own box
        vm.ToggleCommand.Execute(Row(vm, "app"));
        Assert.Equal(["a.dat", "app", "slot.sav"], Sent(vm).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Nested_ClickOnGroupHeader_WithUntickedSavesInside_FolderIsNotSent()
    {
        var vm = Findings.Screen(
            [_f.Folder(@"C:\x\app", children: [_f.File(@"C:\x\app\a.dat"), _f.File(@"C:\x\app\slot.sav", group: FindingGroup.Saves)])]);

        vm.ToggleCommand.Execute(Row(vm, "slot.sav")); // unticked by the user
        vm.ToggleCommand.Execute(Group(vm, FindingGroup.Files));

        Assert.False(Row(vm, "app").IsChecked);
        Assert.False(Row(vm, "slot.sav").IsChecked);
        Assert.Equal(["a.dat"], Sent(vm));
    }

    [Fact]
    public void Nested_UncheckedByDefaultOrHiddenInside_FolderIsNotCheckable()
    {
        var saves = Findings.Screen(
            [_f.Folder(@"C:\x\app", children: [_f.File(@"C:\x\app\slot.sav", Confidence.Low, group: FindingGroup.Saves)])]);
        Assert.False(Row(saves, "app").IsChecked); // the default is only narrowed
        Assert.False(saves.RemoveCommand.CanExecute(null));

        var vm = Findings.Screen(
            [_f.Folder(@"C:\x\app", children: [_f.Folder(@"C:\x\app\sub", children: [_f.File(@"C:\x\app\sub\low", Confidence.Low)])])],
            showLow: false);
        var app = Row(vm, "app");
        Assert.False(app.IsChecked);
        Assert.False(app.CanToggle);
        vm.ToggleCommand.Execute(app);
        vm.ToggleCommand.Execute(Group(vm, FindingGroup.Files));
        Assert.False(app.IsChecked);
        Assert.False(vm.RemoveCommand.CanExecute(null));
    }

    [Fact]
    public void ExclusionOfTheHolderItself_IsNotShownAsAnExcludedFolder()
    {
        var folder = _f.Folder(@"C:\x\app");
        folder = folder.WithContents(ContentPlan.Create(
            ContentMode.ElementWise, [new ExcludedElement(folder.Target, ExclusionReason.Inaccessible, null, [])], [], false));

        var row = Assert.Single(Findings.Screen([folder]).Rows);

        Assert.Equal("Часть содержимого будет сохранена", row.Note);
        Assert.Equal(@"Внутри C:\x\app есть элементы, которые будут сохранены", row.NoteTip);
    }

    [Fact]
    public void AC19_EveryGroupBox_NeverSelectsSkippedOrHidden()
    {
        var vm = Basic(showLow: false);
        foreach (var group in vm.Groups)
        {
            vm.ToggleCommand.Execute(group);
            if (group.IsChecked != true)
            {
                vm.ToggleCommand.Execute(group);
            }
        }

        Assert.Equal(["A", "B", "high.dat", "medium.dat"], Sent(vm));
    }

    [Fact]
    public void F060_AC1_AC2_BothEstimatesFollowTheSelection_RegistryAddsNoBytes()
    {
        const long Gb = 1L << 30;
        var vm = Findings.Screen([_f.File(@"C:\x\big.bin", size: 2 * Gb), _f.Key(@"Software\A")]);

        Assert.Equal("Освободится сейчас: 0 Б", vm.FreedNowText);
        Assert.Equal("После очистки карантина: " + ProgramTestData.Localizer(AppLanguage.Ru).FormatSize(2 * Gb), vm.FreedLaterText);

        vm.ToggleCommand.Execute(Row(vm, "big.bin")); // uncheck the file: the key alone has no bytes
        Assert.Equal("После очистки карантина: 0 Б", vm.FreedLaterText);
        Assert.Equal(["A"], Sent(vm));
    }

    [Fact]
    public void F060_AC2_FolderWithUnknownSize_ShowsKnownPartMark()
    {
        var vm = Findings.Screen([_f.Folder(@"C:\x\dir", children: _f.File(@"C:\x\dir\in.bin", size: 3L << 20))]);

        Assert.Equal("После очистки карантина: 3,0 МБ (известная часть)", vm.FreedLaterText);
    }

    [Fact]
    public void F060_AC3_GroupBoxCountsOnlyAvailableVisibleRows_LowHidden_EstimatesZeroed()
    {
        var low = _f.File(@"C:\x\dir\low.bin", Confidence.Low, size: 5);
        var folder = _f.Folder(@"C:\x\dir", children: low);
        var vm = Findings.Screen([folder, _f.File(@"C:\x\a.bin", size: 7), _f.File(@"C:\x\b.bin", size: 9)]);
        var files = Group(vm, FindingGroup.Files);

        vm.ToggleCommand.Execute(Row(vm, "low.bin")); // the user checks Low
        vm.ShowLowConfidence = false; // and hides it: it is dropped, the folder that would take it along becomes unavailable
        Assert.False(Row(vm, "low.bin").IsChecked);
        Assert.False(Row(vm, @"x\dir").CanToggle);

        Assert.True(files.IsChecked); // the defaults: every available row, the unavailable folder does not make it "partial"
        vm.ToggleCommand.Execute(files); // none
        Assert.False(files.IsChecked);
        vm.ToggleCommand.Execute(files); // all available
        Assert.True(files.IsChecked);
        Assert.False(Row(vm, @"x\dir").IsChecked);
        Assert.Equal("После очистки карантина: 16 Б", vm.FreedLaterText);

        vm.ToggleCommand.Execute(files); // none
        Assert.False(files.IsChecked);
        Assert.Equal("После очистки карантина: 0 Б", vm.FreedLaterText);
        Assert.False(vm.RemoveCommand.CanExecute(null));
    }

    [Collection(PerformanceCollection.Name)]
    public sealed class Speed
    {
        [Fact]
        public void AC18_FiveThousandFindings()
        {
            var f = new Findings();
            var findings = Enumerable.Range(0, 5000).Select(i => f.File($@"C:\x\file{i}.dat", size: 1)).ToList();
            var scan = Findings.Scan(findings);

            var watch = Stopwatch.StartNew();
            var vm = new LeftoverResultsViewModel(scan, "p", id => id.Value, true, ProgramTestData.Localizer(AppLanguage.Ru));
            var built = watch.Elapsed;
            watch.Restart();
            vm.ToggleCommand.Execute(vm.Groups[0]);
            var toggled = watch.Elapsed;

            Assert.True(built < TimeSpan.FromSeconds(1), built.ToString());
            Assert.True(toggled < TimeSpan.FromMilliseconds(200), toggled.ToString());
        }

        [Fact]
        public void F060_AC3_FiveThousandRows_LowHidden_UnavailableFolder_RecalculationUnder200Ms()
        {
            var f = new Findings();
            var low = f.File(@"C:\x\dir\low.bin", Confidence.Low, size: 1);
            var findings = new List<Finding> { f.Folder(@"C:\x\dir", children: low) };
            findings.AddRange(Enumerable.Range(0, 4998).Select(i => f.File($@"C:\x\file{i}.dat", size: 1)));
            var vm = Findings.Screen(findings);
            var group = vm.Groups.Single(g => g.Group == FindingGroup.Files);
            vm.ToggleCommand.Execute(vm.Rows.Single(r => r.Name.EndsWith("low.bin", StringComparison.Ordinal)));

            var watch = Stopwatch.StartNew();
            vm.ShowLowConfidence = false;
            var hide = watch.Elapsed;
            watch.Restart();
            vm.ToggleCommand.Execute(group); // all -> none (defaults were all checked)
            vm.ToggleCommand.Execute(group); // none -> all available
            var toggled = watch.Elapsed / 2;

            Assert.True(group.IsChecked);
            Assert.False(vm.Rows.Single(r => r.Name.EndsWith(@"x\dir", StringComparison.Ordinal)).IsChecked);
            Assert.Equal("После очистки карантина: 4,9 КБ", vm.FreedLaterText);
            Assert.True(hide < TimeSpan.FromMilliseconds(200), hide.ToString());
            Assert.True(toggled < TimeSpan.FromMilliseconds(200), toggled.ToString());
        }
    }
}
