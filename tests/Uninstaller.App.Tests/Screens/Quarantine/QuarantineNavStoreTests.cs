using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Screens.Categories;
using Uninstaller.App.Screens.Quarantine;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Localization;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Screens.Quarantine;

/// <summary>P-92 review R1-1, R1-2: the menu item over the real store and a fake file system — the store logs read errors and does
/// not throw.</summary>
public sealed class QuarantineNavStoreTests
{
    private const string Root = @"C:\$UninstallerQuarantine";
    private static readonly Guid Operation = Guid.Parse("018f0000-0000-7000-8000-000000000001");
    private static readonly string RecordFolder = $@"{Root}\{Operation:D}";
    private static readonly string Manifest = RecordFolder + @"\manifest.jsonl";

    private readonly FakeSystem _system = FakeSystem.CreateDefault("u", TestClock.Create());
    private readonly QuarantineRig _rig = new();
    private readonly ISettingsStore _settings = Substitute.For<ISettingsStore>();

    public QuarantineNavStoreTests() =>
        _settings.Current.Returns(new AppSettings { QuarantineFolder = Root, UseFileQuarantine = false });

    [Theory]
    [InlineData(FakeFileSystemOperation.ReadAllBytes)]
    [InlineData(FakeFileSystemOperation.EnumerateDirectory)]
    [InlineData(FakeFileSystemOperation.GetEntry)]
    public async Task P92_R1_1_SwitchedOff_AnUnreadablePart_KeepsTheItem(FakeFileSystemOperation failing)
    {
        AddRecord(QuarantineOutcome.Moved);
        _system.FileSystem.InjectFault(failing, failing == FakeFileSystemOperation.ReadAllBytes ? Manifest : Root, IoErrorKind.AccessDenied, times: 100);

        using var item = Build();
        await item.Screen.LoadAsync();

        Assert.Empty(item.Screen.Rows); // the store skipped it without an exception
        Assert.False(item.Screen.HasError);
        Assert.True(item.Nav.IsAvailable);
    }

    [Fact]
    public async Task P92_SwitchedOff_NoQuarantineFolder_IsNotAnError_NoItem()
    {
        using var item = Build();
        await item.Screen.LoadAsync();

        Assert.False(item.Nav.IsAvailable);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task P92_R1_2_AFailedItem_HoldsTheItemOnlyWithAFileInItsSlot(bool fileInSlot, bool available)
    {
        AddRecord(QuarantineOutcome.Failed);
        if (fileInSlot)
        {
            _system.FileSystem.AddFile(RecordFolder + @"\files\1\a.txt", "x");
        }

        using var item = Build();
        await item.Screen.LoadAsync();

        Assert.Equal(fileInSlot ? 1 : 0, item.Screen.Rows.Count); // P-94: a record with nothing left is not listed
        Assert.Equal(available, item.Nav.IsAvailable);
    }

    private void AddRecord(QuarantineOutcome outcome)
    {
        var at = DateTimeOffset.UnixEpoch;
        var info = new QuarantineSessionInfo(new QuarantineProgram("Tool", "1.0", "Vendor", "reg:tool"), false, QuarantineMode.Quarantine);
        string[] lines =
        [
            ManifestCodec.EncodeHeader(new QuarantineHeader(Operation, info, at, ManifestCodec.SchemaVersion)),
            ManifestCodec.EncodePlanned(at, 1, new QuarantinePlanRequest(QuarantineItemKind.File, @"C:\a.txt", null, 1), "0000000000000001", @"files\1"),
            ManifestCodec.EncodeOutcome(at, 1, outcome, null),
        ];
        _system.FileSystem.AddFile(Manifest, string.Concat(lines.Select(l => l + "\n")));
    }

    private Item Build()
    {
        var guard = new SafetyGuard(
            new PathNormalizer(_system.Environment, _system.FileSystem), _system.Environment, _system.FileSystem, _system.Registry, _settings, [],
            NullLogger<SafetyGuard>.Instance);
        var store = new QuarantineStore(_system.FileSystem, _system.Registry, _system.Environment, _settings, guard, Substitute.For<IJournal>(),
            TestClock.Create(), [], NullLogger<QuarantineStore>.Instance);
        return new Item(store, _rig, _settings);
    }

    private sealed class Item : IDisposable
    {
        private readonly ProgramCategoriesViewModel _categories;

        public Item(IQuarantineStore store, QuarantineRig rig, ISettingsStore settings)
        {
            var navigation = new NavigationService();
            var ui = new ImmediateDispatcher();
            _categories = new ProgramCategoriesViewModel(settings, rig.L, ui, new ListLogger<ProgramCategoriesViewModel>());
            Screen = new QuarantineScreenViewModel(store, rig.Restore, rig.Requarantine, rig.Catalog, rig.Dialogs, rig.L, NullLogger<QuarantineScreenViewModel>.Instance);
            Nav = new QuarantineNavViewModel(navigation, new ShellViewModel(navigation, ui, new DialogHostViewModel()), Screen,
                new QuarantineInspectorViewModel(Screen), _categories, rig.L, settings: settings);
        }

        public QuarantineScreenViewModel Screen { get; }

        public QuarantineNavViewModel Nav { get; }

        public void Dispose()
        {
            Nav.Dispose();
            _categories.Dispose();
        }
    }
}
