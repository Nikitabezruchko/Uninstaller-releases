using System.Globalization;
using Uninstaller.Core.Paths;
using Uninstaller.Testing.Paths;

namespace Uninstaller.Core.Tests.Paths;

/// <summary>F-007 FR-13, FR-14: operations on normalized paths.</summary>
public sealed class NormalizedPathTests
{
    /// <summary>AC-19.</summary>
    [Fact]
    public void Roots_AreCanonical_AndHaveNoParent()
    {
        var drive = TestPaths.File(@"C:\");
        var unc = TestPaths.File(@"\\srv\share\");

        Assert.Equal(drive, TestPaths.File(@"C:\\"));
        Assert.Equal(@"C:\", drive.Value);
        Assert.Equal(@"\\srv\share", unc.Value);
        Assert.True(drive.IsVolumeRoot);
        Assert.True(unc.IsVolumeRoot);
        Assert.Null(drive.Parent);
        Assert.Null(unc.Parent);
        Assert.True(drive.IsAncestorOf(TestPaths.File(@"C:\x")));
    }

    /// <summary>AC-20: ancestry on a segment boundary; equality is not ancestry.</summary>
    [Theory]
    [InlineData(@"C:\Program Files", @"C:\Program Files (x86)\X", false)]
    [InlineData(@"C:\Steam", @"C:\SteamLibrary\x", false)]
    [InlineData(@"C:\Steam", @"C:\Steam\x", true)]
    [InlineData(@"C:\Steam", @"C:\Steam", false)]
    [InlineData(@"C:\STEAM", @"c:\steam\x\y", true)]
    [InlineData(@"\\srv\share", @"\\srv\share\x", true)]
    [InlineData(@"\\srv\share", @"\\srv\share2\x", false)]
    public void IsAncestorOf_SegmentBoundary(string ancestor, string descendant, bool expected)
    {
        var a = TestPaths.File(ancestor);
        var d = TestPaths.File(descendant);

        Assert.Equal(expected, a.IsAncestorOf(d));
        Assert.Equal(expected, d.IsDescendantOf(a));
    }

    [Fact]
    public void ParentRootAndName()
    {
        var path = TestPaths.File(@"C:\Program Files\Vendor\App");

        Assert.Equal(TestPaths.File(@"C:\Program Files\Vendor"), path.Parent);
        Assert.Equal(TestPaths.File(@"C:\"), path.Root);
        Assert.Equal("App", path.Name);
        Assert.Equal(["Program Files", "Vendor", "App"], path.Segments);
        Assert.True(path.IsSameOrDescendantOf(path));
    }

    /// <summary>AC-21: comparison does not depend on the current culture and does no Unicode normalization.</summary>
    [Fact]
    public void Equality_IsOrdinalIgnoreCase_CultureIndependent()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            var upper = TestPaths.File(@"C:\WINDOWS\SYSTEM32\DRIVERS");
            var lower = TestPaths.File(@"c:\windows\system32\drivers");

            Assert.Equal(upper, lower);
            Assert.Equal(upper.GetHashCode(), lower.GetHashCode());
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }

        Assert.NotEqual(TestPaths.File("C:\\Caf\u00E9"), TestPaths.File("C:\\Cafe\u0301"));
    }

    /// <summary>default(NormalizationResult) is a failure with a reason, never "None" (review-1 R1-5).</summary>
    [Fact]
    public void DefaultResult_IsFailureWithReason()
    {
        var result = default(NormalizationResult<NormalizedPath>);

        Assert.False(result.IsSuccess);
        Assert.Equal(PathRejectReason.Empty, result.Reason);
    }
}
