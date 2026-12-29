using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>P-93 item 5, the cause: a value and a subkey of the program's own key named by a word of another program stay, and the
/// plan names them — that is what the final screen lists. Fakes only (S-17).</summary>
public sealed class NeighbourWordInOwnKeyTests
{
    [Fact]
    public async Task ValueAndSubkey_NamedByAWordOfANeighbour_AreExcludedAndNamed()
    {
        using var w = new ScanWorld();
        const string Key = @"Software\Leppsoft\Soundpad";
        w.Anchors.System.Registry
            .AddValue(RegistryHive.CurrentUser, RegistryView.Registry64, Key + @"\MainFrame", "zoom", RegistryValue.DWord(1))
            .AddValue(RegistryHive.CurrentUser, RegistryView.Registry64, Key + @"\MainFrame\session", "control", RegistryValue.DWord(1));
        w.Anchors.Add("s", "Soundpad", @"D:\Games\Soundpad", publisher: "Leppsoft");
        w.Anchors.Add("z", "Zoom Workplace", publisher: "Zoom Communications, Inc.");
        w.Anchors.Add("n", "NVIDIA Session Container", publisher: "NVIDIA Corporation");

        var result = await w.LeftoversAsync(await w.CaptureAsync("s"));

        var holder = ScanWorld.At(result, @"HKCU\" + Key);
        Assert.NotNull(holder);
        var kept = holder.Contents!.Excluded.Where(e => e.Reason == ExclusionReason.PossiblyOwnedByOtherProgram)
            .Select(e => (ScanWorld.Text(e.Target), string.Join(",", e.Programs.Select(p => p.Value)))).Order().ToList();
        Assert.Equal([($@"HKCU\{Key}\MainFrame\session", "n"), ($@"HKCU\{Key}\MainFrame\zoom", "z")], kept);
    }
}
