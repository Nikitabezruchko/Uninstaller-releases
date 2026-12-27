using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

public sealed class RemovalContentTests
{
    private readonly RemovalFixture _f = new();

    [Fact]
    public async Task Whole_RechecksDeepMarkerAndSharedDll_WithoutFallback()
    {
        const string dll = App + @"\dir\x.dll";
        _f.Fs.AddFile(dll).AddFile(App + @"\a");
        var folder = await _f.Scan(_f.File(App, true));
        Assert.Equal(ContentMode.Whole, folder.Contents!.Mode);
        _f.Registry.AddValue(RegistryHive.LocalMachine, View, @"Software\Microsoft\Windows\CurrentVersion\SharedDLLs", dll, RegistryValue.DWord(2));
        Assert.Equal("S-09", Assert.Single((await _f.Execute(folder)).Items).ReasonCode);
        _f.Fs.AddFile(App + @"\dir\.uninstaller-quarantine");
        Assert.Equal("S-03", Assert.Single((await _f.Execute(folder)).Items).ReasonCode);
        Assert.True(_f.World.Mutations.IsEmpty);
    }

    [Fact]
    public async Task ElementWise_OnlyScannedChildren_NoNewNamesOrDoubleCount()
    {
        const string dll = App + @"\shared.dll";
        const string child = App + @"\dir\old";
        _f.Fs.AddFile(dll).AddFile(child, "abc");
        _f.Registry.AddValue(RegistryHive.LocalMachine, View, @"Software\Microsoft\Windows\CurrentVersion\SharedDLLs", dll, RegistryValue.DWord(2));
        var folder = await _f.Scan(_f.File(App, true));
        Assert.Equal(ContentMode.ElementWise, folder.Contents!.Mode);
        _f.Fs.AddFile(App + @"\dir\new");
        var result = await _f.Execute(folder, _f.File(child));
        Assert.Equal(3, result.Total.MovedBytes);
        Assert.Equal(RemovalStatus.AlreadyAbsent, result.Items[1].Status);
        Assert.True(_f.Fs.Exists(dll));
        Assert.True(_f.Fs.Exists(App + @"\dir\new"));
        Assert.False(_f.Fs.Exists(child));
    }

    [Fact]
    public async Task IfEmpty_NoRecursiveMoveOrExport_WithoutPlanNeverAssumeWhole()
    {
        var empty = ContentPlan.Create(ContentMode.IfEmpty, [], [], false);
        _f.Fs.AddFile(App + @"\a");
        _f.Registry.AddValue(Cu, View, Key, "keep", RegistryValue.DWord(1));
        var result = await _f.Execute(_f.File(App, true).WithContents(empty), _f.Reg().WithContents(empty));
        Assert.All(result.Items, i => Assert.Equal("NotEmpty", i.ReasonCode));
        Assert.True(_f.World.Mutations.IsEmpty);
        Assert.Equal("S-10", Assert.Single((await _f.Execute(_f.File(App, true))).Items).ReasonCode);
        var after = await _f.Execute(_f.File(App + @"\a"), _f.File(App, true).WithContents(empty));
        Assert.Equal(2, after.Total.Counts[RemovalStatus.Quarantined]);
    }

    [Fact]
    public async Task IfEmpty_NewFileBeforeRenameStays()
    {
        _f.Fs.AddDirectory(App);
        _f.Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.Move && path == App)
            {
                _f.Fs.AddFile(App + @"\new");
            }
        };
        var folder = _f.File(App, true).WithContents(ContentPlan.Create(ContentMode.IfEmpty, [], [], false));
        var result = await _f.Execute(folder);
        Assert.Equal("ObjectChanged", Assert.Single(result.Items).ReasonCode);
        Assert.True(_f.Fs.Exists(App + @"\new"));
    }

    [Fact]
    public async Task BusyRoot_NewChildAfterFallback_ReportsPartialAndKeepsNewFile()
    {
        _f.Fs.AddFile(App + @"\old", "abc");
        _f.Fs.InjectFault(FakeFileSystemOperation.Move, App, IoErrorKind.Busy);
        _f.Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.Move && path == App + @"\old")
            {
                _f.Fs.AddFile(App + @"\new");
            }
        };
        var item = Assert.Single((await _f.Execute(Whole(_f.File(App, true)))).Items);
        Assert.Equal(RemovalStatus.Failed, item.Status);
        Assert.Equal("Partial", item.ReasonCode);
        Assert.Equal((1, 1, 3L), (item.Moved, item.Remaining, item.MovedBytes));
        Assert.True(_f.Fs.Exists(App + @"\new"));
        Assert.False(_f.Fs.Exists(App + @"\old"));
        Assert.Contains(_f.World.Journal.Entries, e => e.Kind == Core.Journal.JournalActionKind.RemovalItemResult
            && e.Data["reason"] == "Partial");
    }

    [Fact]
    public async Task BusyDescendant_LeavesOneAndMovesNine()
    {
        for (var i = 0; i < 10; i++)
        {
            _f.Fs.AddFile(App + @"\" + i, "data");
        }

        _f.Fs.MarkBusy(App + @"\3");
        var item = Assert.Single((await _f.Execute(Whole(_f.File(App, true)))).Items);
        Assert.Equal(RemovalStatus.Failed, item.Status);
        Assert.Equal("Partial", item.ReasonCode);
        Assert.Equal((9, 1, 36L), (item.Moved, item.Remaining, item.MovedBytes));
        Assert.Single(_f.Fs.EnumerateDirectory(App));
    }

    [Theory]
    [InlineData(RegistryView.Registry32)]
    [InlineData(RegistryView.Registry64)]
    public async Task Run_ExportsOnlyOneValue(RegistryView view)
    {
        foreach (var name in new[] { "App", "Other", "Keep" })
        {
            _f.Registry.AddValue(Cu, view, Run, name, RegistryValue.String(name == "App" ? Exe : name));
        }

        var result = await _f.Execute(_f.Reg(Run, "App", view));
        Assert.Equal(RemovalStatus.Quarantined, Assert.Single(result.Items).Status);
        Assert.Equal(["Keep", "Other"], _f.Registry.GetValueNames(Cu, view, Run).Order());
        var write = Assert.Single(_f.World.Mutations.All, m => m.Kind == MutationKind.WriteFileAtomic && m.Target.EndsWith(".reg", StringComparison.Ordinal));
        var copy = RegFileReader.TryRead(_f.Fs.ReadAllBytes(write.Target), out _)!;
        Assert.Equal("App", Assert.Single(Assert.Single(copy.Keys).Values).Name);
        Assert.True(write.Sequence < Assert.Single(_f.World.Mutations.Removals).Sequence);
    }

    [Fact]
    public async Task RegistryBackupFailure_NoDeletion()
    {
        _f.Registry.AddKey(Cu, View, Key);
        _f.Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.AtomicWriteTemp && path.EndsWith(".reg", StringComparison.Ordinal))
            {
                _f.Fs.InjectFault(op, path, IoErrorKind.DiskFull);
            }
        };
        var item = Assert.Single((await _f.Execute(_f.Reg())).Items);
        Assert.Equal("BackupFailed", item.ReasonCode);
        Assert.True(_f.Registry.KeyExists(Cu, View, Key));
        Assert.Empty(_f.World.Mutations.Removals);
    }
}
