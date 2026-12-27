namespace Uninstaller.Core.Tests.Anchors;

/// <summary>F-027 AC-25 (NFR-3): capture and index build only read.</summary>
public sealed class AnchorReadOnlyTests
{
    [Fact]
    public async Task AC25_FiftyPrograms_NoMutationOfRegistryOrFileSystem()
    {
        var world = new AnchorWorld();
        for (var i = 0; i < 50; i++)
        {
            world.Files.AddFile($@"C:\Program Files\App {i}\app.exe");
            world.Files.AddJunction($@"D:\Link {i}", $@"C:\Program Files\App {i}");
            world.Add($"app{i:00}", $"App {i}", i % 2 == 0 ? $@"C:\Program Files\App {i}\app.exe" : $@"D:\Link {i}", $"C:\\Program Files\\App {i}\\app.exe,0",
                $@"C:\Program Files\App {i}\app.exe /uninstall", configure: d => d with { ProductCode = $"{{00000000-0000-0000-0000-0000000000{i:00}}}" });
        }

        var targets = await world.CaptureAsync("app00", "app01", "app02");
        await world.IndexAsync(targets);

        Assert.True(world.System.Mutations.IsEmpty);
        Assert.Equal(0, world.System.Registry.CallCount(Testing.Fakes.FakeRegistryOperation.SetValue));
        world.Dispose();
    }
}
