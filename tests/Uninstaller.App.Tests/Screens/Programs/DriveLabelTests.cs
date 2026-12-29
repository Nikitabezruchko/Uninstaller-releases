using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Batch;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Tests.Localization;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Programs;

/// <summary>P-102: the disk pill next to the size.</summary>
[Collection(CultureCollection.Name)]
public sealed class DriveLabelTests : IDisposable
{
    private readonly CultureScope _culture = new();
    private readonly LocalizationService _ru = Localizer(AppLanguage.Ru);

    public void Dispose() => _culture.Dispose();

    private static InstalledProgram At(string id, string? folder)
    {
        var program = P(id, id);
        return program with { Data = program.Data with { InstallLocation = folder is null ? null : new RegText(folder, false) } };
    }

    private static ProgramQuery Query(string text = "") => new(text, SortSpec.Default);

    private static string?[] Labels(ProgramListModel model) => [.. model.Rows.OrderBy(r => r.Id.Value, StringComparer.Ordinal).Select(r => r.DriveLabel)];

    [Theory]
    [InlineData(@"C:\Games\X", "C")]
    [InlineData("\"d:\\Games\\X\"", "D")]
    [InlineData("E:/Games", "E")]
    [InlineData(@"\\server\share\X", null)]
    [InlineData(@"%ProgramFiles%\X", null)]
    [InlineData("C:", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Label_IsTakenFromTheDriveLetterOnly(string? folder, string? expected) => Assert.Equal(expected, DriveLabels.Of(At("a", folder).Data));

    [Fact]
    public void OneDiskInTheCatalog_NoMarks()
    {
        var model = new ProgramListModel(_ru);

        model.Apply(Snapshot(1, At("a", @"C:\A"), At("b", @"c:\B"), At("c", null), At("d", @"\\nas\D")), Query());

        Assert.All(Labels(model), Assert.Null);
    }

    [Fact]
    public void SecondDisk_MarksEveryKnownFolder_AndMarksGoWithIt()
    {
        var model = new ProgramListModel(_ru);
        var a = At("a", @"C:\A");
        model.Apply(Snapshot(1, a), Query());
        var changed = new List<string?>();
        model.Rows[0].PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        model.Apply(Snapshot(2, a, At("b", @"D:\B"), At("c", null)), Query());

        Assert.Equal(["C", "D", null], Labels(model));
        Assert.Equal("Диск C:", model.Rows.Single(r => r.Id.Value == "a").DriveTip);
        Assert.Null(model.Rows.Single(r => r.Id.Value == "c").DriveTip);
        Assert.Contains(nameof(ProgramRowViewModel.DriveLabel), changed);

        // A search that leaves one disk on screen keeps the mark: the catalog still has two.
        model.Requery(Query("a"));
        Assert.Equal(["C"], Labels(model));

        model.Apply(Snapshot(3, a, At("c", null)), Query());
        Assert.Equal([null, null], Labels(model));
    }

    [Fact]
    public void BatchItem_ShowsTheMarkOnlyWhenAsked()
    {
        Assert.Equal("D", new BatchConfirmItem(1, At("a", @"D:\A"), _ru, showDrive: true).Row.DriveLabel);
        Assert.Null(new BatchConfirmItem(1, At("a", @"D:\A"), _ru).Row.DriveLabel);
    }
}
