using Uninstaller.Core.Tests.Scanning;

namespace Uninstaller.Core.Tests.Safety.Scenarios;

/// <summary>
/// M-3 QA (F-087 AC-19, S-19): the scenario set must turn red when the refusal of an unexpanded variable is removed — so a folder
/// literally named after the variable exists here.
/// </summary>
public sealed class UnexpandedVariableScenarioTests
{
    [Fact]
    public async Task S19_InstallLocationWithAnUndefinedVariable_TheFolderLiterallyNamedLikeItIsNotAFinding()
    {
        const string folder = @"C:\Apps\%NOPE%";
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", configure: d => d with { InstallLocation = new(folder, true) });
        world.Anchors.Files.AddFile(folder + @"\data.bin", "x");

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        Assert.DoesNotContain(ScanWorld.All(result), f => ScanWorld.Text(f.Target).StartsWith(folder, StringComparison.OrdinalIgnoreCase));
    }
}
