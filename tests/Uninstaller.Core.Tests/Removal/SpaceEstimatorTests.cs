using System.Collections.Immutable;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Removal;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>F-060 FR-1/FR-2: the estimates are pure arithmetic over the known selection. Fakes only (S-17).</summary>
public sealed class SpaceEstimatorTests
{
    private const long Gb = 1L << 30;
    private const long Mb = 1L << 20;
    private const string Data = App + @"\Data";
    private readonly RemovalFixture _f = new();

    private Finding Sized(string path, long? size, bool folder = false) => _f.File(path, folder).WithSize(size);

    private static ImmutableArray<Finding> Sel(params Finding[] items) => [.. items];

    [Fact]
    public void AC1_Quarantine_FreesNothingNow_AllAfterPurge_PermanentFreesFilesNow_RegistryIsNoBytes()
    {
        var selected = Sel(Sized(App + @"\big.bin", 2 * Gb), _f.Reg(@"Software\X"));

        var quarantine = SpaceEstimator.ForQuarantine(selected);
        var permanent = SpaceEstimator.ForPermanent(selected);

        Assert.Equal(new SpaceEstimates(SpaceFigure.Zero, new(2 * Gb, SpaceCompleteness.Exact)), quarantine);
        Assert.Equal(new SpaceEstimates(new(2 * Gb, SpaceCompleteness.Exact), SpaceFigure.Zero), permanent);
    }

    [Fact]
    public void AC1_Permanent_FolderAlwaysGoesToQuarantine_SoItIsNotFreedNow()
    {
        var folder = Sized(Data, 2 * Gb, folder: true);
        var inside = Sized(Data + @"\a.bin", Gb);
        var single = Sized(App + @"\single.bin", Mb);

        var permanent = SpaceEstimator.ForPermanent(Sel(folder, inside, single));

        Assert.Equal(new SpaceEstimates(new(Mb, SpaceCompleteness.Exact), new(2 * Gb, SpaceCompleteness.Exact)), permanent);
    }

    [Theory]
    [InlineData(8 * Mb, 3 * Mb, 8 * Mb, SpaceCompleteness.Exact)]
    [InlineData(null, 3 * Mb, 3 * Mb, SpaceCompleteness.KnownPart)]
    public void AC2_FolderSizeKnownOrNot_NestedIsNotAddedTwice(long? folderSize, long inner, long expected, SpaceCompleteness completeness)
    {
        var estimate = SpaceEstimator.ForQuarantine(Sel(Sized(Data, folderSize, folder: true), Sized(Data + @"\x.bin", inner))).AfterPurge;

        Assert.Equal(new SpaceFigure(expected, completeness), estimate);
    }

    [Fact]
    public void AC2_NothingKnown_IsUnknown_RegistryOnly_IsZeroBoth()
    {
        Assert.Equal(SpaceCompleteness.Unknown,
            SpaceEstimator.ForQuarantine(Sel(Sized(Data, null, folder: true), Sized(Data + @"\x.bin", null))).AfterPurge.Completeness);

        var registry = Sel(_f.Reg(@"Software\X"));
        Assert.Equal(SpaceEstimates.Empty, SpaceEstimator.ForQuarantine(registry));
        Assert.Equal(SpaceEstimates.Empty, SpaceEstimator.ForPermanent(registry));
    }
}
