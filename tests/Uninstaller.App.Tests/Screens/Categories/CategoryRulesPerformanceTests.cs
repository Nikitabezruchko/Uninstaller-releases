using System.Collections.Immutable;
using Uninstaller.App.Screens.Categories;
using Uninstaller.Core.Programs;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Categories;

/// <summary>F-023 AC-16 timing (BUG-M2-02): runs alone.</summary>
[Collection(PerformanceCollection.Name)]
[Trait("Category", "Performance")]
public sealed class CategoryRulesPerformanceTests
{
    private static readonly CategoryContext Off = new(false, new DateOnly(2026, 11, 23));

    [Fact]
    public void Count_For2000Programs_IsFast_AC16()
    {
        var programs = ImmutableArray.CreateRange(Enumerable.Range(0, 2000).Select(i =>
            P("p" + i, "P" + i, size: i * 1_000_000L, date: new DateOnly(2026, 11, 1).AddDays(i % 60), traits: i % 7 == 0 ? ProgramTraits.System : ProgramTraits.None)));

        var best = Best(5, () => CategoryRules.Count(programs, Off));

        Assert.True(best < TimeSpan.FromMilliseconds(60), $"20 ms budget with ×3 margin, took {best.TotalMilliseconds:0.0} ms");
    }
}
