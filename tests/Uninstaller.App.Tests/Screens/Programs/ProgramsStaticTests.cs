using System.IO;
using System.Text.RegularExpressions;
using Uninstaller.Testing;

namespace Uninstaller.App.Tests.Screens.Programs;

/// <summary>F-022 AC-20 (XAML) and ADR-012: an icon can never change a program.</summary>
public sealed class ProgramsStaticTests
{
    [Fact]
    public void ListStyle_UsesRecyclingVirtualization_AndNoGrouping_AC20()
    {
        var style = File.ReadAllText(RepositoryLayout.Combine("src/Uninstaller.App/Themes/Controls/ListRow.xaml"));
        var view = File.ReadAllText(RepositoryLayout.Combine("src/Uninstaller.App/Screens/Programs/ProgramsView.xaml"));

        Assert.Matches(@"VirtualizationMode""\s+Value=""Recycling""", style);
        Assert.Matches(@"CanContentScroll""\s+Value=""True""", style);
        Assert.Contains("ListBox.Rows", view, StringComparison.Ordinal);
        Assert.DoesNotContain("IsVirtualizing=\"False\"", view, StringComparison.Ordinal);
        Assert.DoesNotContain("Grouping", view, StringComparison.Ordinal);
        Assert.DoesNotContain("GroupStyle", view, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("src/Uninstaller.Core/Programs/Icons")]
    [InlineData("src/Uninstaller.App/Screens/Programs")]
    [InlineData("src/Uninstaller.App/Services/ProgramIconLoader.cs")]
    public void IconsAndTheList_DoNotTouchPatchesOrEnrichers(string path)
    {
        var full = RepositoryLayout.Combine(path);
        var files = File.Exists(full) ? [full] : Directory.EnumerateFiles(full, "*.cs", SearchOption.AllDirectories).ToArray();

        Assert.NotEmpty(files);
        Assert.All(files, f => Assert.DoesNotMatch(new Regex(@"\b(ProgramPatch|IPatchSink|IProgramEnricher)\b"), File.ReadAllText(f)));
    }
}
