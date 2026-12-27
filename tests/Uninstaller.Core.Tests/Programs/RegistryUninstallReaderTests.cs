using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-016. Fakes only (S-17).</summary>
public sealed class RegistryUninstallReaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeRegistry _registry;
    private readonly ListLogger<RegistryUninstallReader> _log = new();

    public RegistryUninstallReaderTests()
    {
        _registry = new FakeRegistry(time: TestClock.Create(Now));
    }

    private RegistryUninstallReader Reader(IRegistry? registry = null) =>
        new(registry ?? _registry, TestClock.Create(Now), _log);

    private async Task<RegistryUninstallResult> ReadAsync() => await Reader().ReadAsync(CancellationToken.None);

    [Fact]
    public async Task ThreeRepresentations_AreReadWithOriginArchitectureAndScope() // AC-1, AC-2
    {
        UninstallKeyBuilder.Machine64(_registry, "A").Program("A");
        UninstallKeyBuilder.Machine32(_registry, "B").Program("B");
        UninstallKeyBuilder.User(_registry, "C").Program("C");

        var result = await ReadAsync();

        Assert.Equal(3, result.Entries.Length);
        var a = result.Entries.Single(e => e.Origin.KeyName == "A");
        var b = result.Entries.Single(e => e.Origin.KeyName == "B");
        var c = result.Entries.Single(e => e.Origin.KeyName == "C");
        Assert.Equal((ProgramArchitecture.X64, InstallScope.Machine), (a.Data.Architecture, a.Data.Scope));
        Assert.Equal(ProgramArchitecture.X86, b.Data.Architecture);
        Assert.Contains("WOW6432Node", b.Origin.PhysicalPath, StringComparison.Ordinal);
        Assert.Equal(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\B", b.Origin.PhysicalPath);
        Assert.Equal((ProgramArchitecture.Unknown, InstallScope.CurrentUser), (c.Data.Architecture, c.Data.Scope));
        Assert.Equal(ViewState.SameAsRegistry64, result.Views.Single(v => v.Hive == RegistryHive.CurrentUser && v.View == RegistryView.Registry32).State);
    }

    [Fact]
    public async Task SameKeyNameInBothHklmViews_GivesTwoEntries() // AC-3
    {
        const string Guid = "{11111111-2222-3333-4444-555555555555}";
        UninstallKeyBuilder.Machine64(_registry, Guid).Program("X");
        UninstallKeyBuilder.Machine32(_registry, Guid).Program("X");

        var result = await ReadAsync();

        Assert.Equal(new[] { RegistryView.Registry32, RegistryView.Registry64 }.Order(), result.Entries.Select(e => e.Origin.View).Order());
    }

    [Fact]
    public async Task KeysWithoutNameAndCommand_AreSkippedWithDebugLog_NameLessWithCommandIsKept() // AC-4, AC-5
    {
        UninstallKeyBuilder.Machine64(_registry, "AddressBook");
        UninstallKeyBuilder.Machine64(_registry, "EmptyName").Text("DisplayName", "   ");
        UninstallKeyBuilder.Machine64(_registry, "NoName").Text("UninstallString", @"C:\X\u.exe");

        var result = await ReadAsync();

        var kept = Assert.Single(result.Entries);
        Assert.Equal("NoName", kept.Origin.KeyName);
        Assert.Null(kept.Data.DisplayName);
        var debug = _log.AtLevel(LogLevel.Debug).Select(e => e.Message).ToList();
        Assert.Contains(debug, m => m.Contains("Uninstall\\AddressBook", StringComparison.Ordinal));
        Assert.Contains(debug, m => m.Contains("Uninstall\\EmptyName", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Values_AreCleanedTypedAndConverted() // AC-6…AC-9, AC-12…AC-14
    {
        UninstallKeyBuilder.Machine64(_registry, "V")
            .Text("DisplayName", "  Foo\tBar\r\n\0")
            .Text("InstallLocation", "\"C:\\Program Files\\Foo\"")
            .Expand("DisplayIcon", @"%ProgramFiles%\Foo\f.exe,0")
            .Text("EstimatedSize", "2048")
            .Number("VersionMajor", 5)
            .Number("SystemComponent", 1)
            .Text("WindowsInstaller", "1")
            .Number("NoRemove", 2);
        UninstallKeyBuilder.Machine64(_registry, "W").Number("DisplayName", 5).Text("UninstallString", "u").Text("EstimatedSize", "abc");

        var result = await ReadAsync();

        var v = result.Entries.Single(e => e.Origin.KeyName == "V").Data;
        Assert.Equal("Foo Bar", v.DisplayName);
        Assert.Equal(@"C:\Program Files\Foo", v.InstallLocation?.Value);
        Assert.Equal(new RegText(@"%ProgramFiles%\Foo\f.exe,0", true), v.DisplayIcon);
        Assert.Equal(2_097_152, v.SizeBytes);
        Assert.Equal("5.0", v.Version);
        Assert.True(v.SystemComponent);
        Assert.True(v.WindowsInstaller);
        Assert.False(v.NoRemove);
        var w = result.Entries.Single(e => e.Origin.KeyName == "W").Data;
        Assert.Null(w.DisplayName);
        Assert.Null(w.SizeBytes);
    }

    [Theory]
    [InlineData(2u, true)] // P-07 safety O-5: any non-zero value is a system component (S-15)
    [InlineData(0u, false)]
    public async Task SystemComponent_AnyNonZeroNumberSetsTheFlag(uint value, bool expected)
    {
        UninstallKeyBuilder.Machine64(_registry, "S").Program("S").Number("SystemComponent", value).Number("NoRemove", 2);

        var data = (await ReadAsync()).Entries.Single().Data;

        Assert.Equal(expected, data.SystemComponent);
        Assert.False(data.NoRemove); // NoRemove/NoModify keep "exactly 1"
    }

    [Fact]
    public async Task InstallDate_UsableValueWins_OtherwiseKeyTimeWithMark() // AC-10, AC-11
    {
        var keyTime = new DateTimeOffset(2024, 1, 10, 9, 0, 0, TimeSpan.Zero);
        UninstallKeyBuilder.Machine64(_registry, "Good").Program("G").Text("InstallDate", "20240315").LastWrite(keyTime);
        UninstallKeyBuilder.Machine64(_registry, "Ambiguous").Program("A").Text("InstallDate", "15.03.2024").LastWrite(keyTime);
        UninstallKeyBuilder.Machine64(_registry, "Future").Program("F").Text("InstallDate", "20261212").LastWrite(keyTime);

        var result = await ReadAsync();

        var good = result.Entries.Single(e => e.Origin.KeyName == "Good").Data;
        Assert.Equal((new DateOnly(2024, 3, 15), false), (good.InstallDate, good.InstallDateFromKeyTime));
        foreach (var name in new[] { "Ambiguous", "Future" })
        {
            var data = result.Entries.Single(e => e.Origin.KeyName == name).Data;
            Assert.Equal((new DateOnly(2024, 1, 10), true), (data.InstallDate, data.InstallDateFromKeyTime));
        }
    }

    [Fact]
    public async Task KeyTimeIsNotQueried_WhenInstallDateIsUsable() // lazy GetKeyInfo (design)
    {
        UninstallKeyBuilder.Machine64(_registry, "Good").Program("G").Text("InstallDate", "20240315");

        await ReadAsync();

        Assert.Equal(0, _registry.CallCount(FakeRegistryOperation.GetKeyInfo));
    }

    [Fact]
    public async Task UnopenableKey_IsSkippedWithWarningAndCounted() // AC-15
    {
        for (var i = 0; i < 10; i++)
        {
            UninstallKeyBuilder.Machine64(_registry, $"K{i}").Program($"P{i}");
        }

        _registry.DenyAccess(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UninstallKeyBuilder.MachineRoot}\K3");

        var result = await ReadAsync();

        Assert.Equal(9, result.Entries.Length);
        var view = result.Views.Single(v => v is { Hive: RegistryHive.LocalMachine, View: RegistryView.Registry64 });
        Assert.Equal((ViewState.Read, 1), (view.State, view.SkippedKeys));
        Assert.Contains(_log.Warnings, w => w.Message.Contains("Uninstall\\K3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingHkcuKey_IsNoKeyWithoutErrors() // AC-16
    {
        UninstallKeyBuilder.Machine64(_registry, "A").Program("A");

        var result = await ReadAsync();

        Assert.Single(result.Entries);
        Assert.Equal(ViewState.NoKey, result.Views.Single(v => v is { Hive: RegistryHive.CurrentUser, View: RegistryView.Registry64 }).State);
        Assert.Empty(_log.Warnings);
        Assert.Empty(_log.Errors);
    }

    [Fact]
    public async Task UnopenableRoot_MakesOnlyThatViewIncomplete() // AC-17
    {
        UninstallKeyBuilder.Machine64(_registry, "A").Program("A");
        UninstallKeyBuilder.Machine32(_registry, "B").Program("B");
        UninstallKeyBuilder.User(_registry, "C").Program("C");
        _registry.DenyAccess(RegistryHive.LocalMachine, RegistryView.Registry32, UninstallKeyBuilder.MachineRoot);

        var result = await ReadAsync();

        var view = result.Views.Single(v => v is { Hive: RegistryHive.LocalMachine, View: RegistryView.Registry32 });
        Assert.Equal(ViewState.Incomplete, view.State);
        Assert.False(string.IsNullOrEmpty(view.Reason));
        Assert.Equal(["A", "C"], result.Entries.Select(e => e.Origin.KeyName).Order());
    }

    [Fact]
    public async Task NestedSubKeys_AreNotEntries() // AC-18
    {
        UninstallKeyBuilder.Machine64(_registry, "Foo").Program("Foo");
        _registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UninstallKeyBuilder.MachineRoot}\Foo\Sub");
        _registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UninstallKeyBuilder.MachineRoot}\Foo\Sub", "DisplayName", RegistryValue.String("Sub"));

        var result = await ReadAsync();

        Assert.Equal("Foo", Assert.Single(result.Entries).Origin.KeyName);
    }

    [Fact]
    public async Task Reading_IsDeterministic_AndNeverWrites() // AC-19, AC-24
    {
        UninstallKeyBuilder.Machine64(_registry, "B").Program("B");
        UninstallKeyBuilder.Machine64(_registry, "A").Program("A");
        UninstallKeyBuilder.User(_registry, "C").Program("C");

        var first = await ReadAsync();
        var second = await ReadAsync();

        Assert.Equal(first.Entries.Select(e => e.Origin), second.Entries.Select(e => e.Origin));
        Assert.Equal(["A", "B", "C"], first.Entries.Select(e => e.Origin.KeyName));
        Assert.True(_registry.Log.IsEmpty);
    }

    [Fact]
    public async Task ReadAsync_ReturnsBeforeReadingStarts_AndCancellationGivesNoResult() // AC-20, AC-21
    {
        UninstallKeyBuilder.Machine64(_registry, "A").Program("A");
        using var gate = new ManualResetEventSlim();
        using var cts = new CancellationTokenSource();
        var task = Reader(new BlockingRegistry(_registry, gate)).ReadAsync(cts.Token);

        Assert.False(task.IsCompleted);
        await cts.CancelAsync();
        gate.Set();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    /// <summary>Holds GetSubKeyNames until the gate opens (proves the read does not run on the caller's thread).</summary>
    private sealed class BlockingRegistry(IRegistry inner, ManualResetEventSlim gate) : IRegistry
    {
        public bool KeyExists(RegistryHive hive, RegistryView view, string subKey) => inner.KeyExists(hive, view, subKey);

        public RegistryKeyInfo? GetKeyInfo(RegistryHive hive, RegistryView view, string subKey) => inner.GetKeyInfo(hive, view, subKey);

        public IReadOnlyList<string> GetSubKeyNames(RegistryHive hive, RegistryView view, string subKey)
        {
            gate.Wait();
            return inner.GetSubKeyNames(hive, view, subKey);
        }

        public IReadOnlyList<string> GetValueNames(RegistryHive hive, RegistryView view, string subKey) => inner.GetValueNames(hive, view, subKey);

        public RegistryValue? GetValue(RegistryHive hive, RegistryView view, string subKey, string valueName) => inner.GetValue(hive, view, subKey, valueName);

        public RegistryValueBytes? GetValueBytes(RegistryHive hive, RegistryView view, string subKey, string valueName) => inner.GetValueBytes(hive, view, subKey, valueName);

        public bool HasAccess(RegistryHive hive, RegistryView view, string subKey, RegistryAccess access) => inner.HasAccess(hive, view, subKey, access);

        public bool TryCreateKey(RegistryHive hive, RegistryView view, string subKey) => inner.TryCreateKey(hive, view, subKey);
        public bool TryCreateValue(RegistryHive hive, RegistryView view, string subKey, string name, RegistryValueBytes bytes, IRegistryBatch? batch = null) =>
            inner.TryCreateValue(hive, view, subKey, name, bytes, batch);
        public void CreateKey(RegistryHive hive, RegistryView view, string subKey) => inner.CreateKey(hive, view, subKey);

        public void SetValue(RegistryHive hive, RegistryView view, string subKey, string valueName, RegistryValue value) =>
            inner.SetValue(hive, view, subKey, valueName, value);

        public void DeleteValue(RegistryHive hive, RegistryView view, string subKey, string valueName) => inner.DeleteValue(hive, view, subKey, valueName);

        public void DeleteKeyTree(RegistryHive hive, RegistryView view, string subKey) => inner.DeleteKeyTree(hive, view, subKey);
    }
}
