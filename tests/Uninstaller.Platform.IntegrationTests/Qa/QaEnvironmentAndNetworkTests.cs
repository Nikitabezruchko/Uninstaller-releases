using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.Qa;

/// <summary>
/// P-01 QA (F-003 edge cases): an unavailable network path (local loopback, a share that does not exist — read-only queries,
/// nothing is written), a dangling junction, volume of a sandbox path.
/// </summary>
public sealed class QaEnvironmentAndNetworkTests : SandboxTestBase
{
    private const string MissingShare = @"\\127.0.0.1\UninstallerQaNoSuchShare$\dir\file.txt";

    /// <summary>Spec edge case: unavailable network path → volume kind Network; queries → false / NotFound / Other, no hang.</summary>
    [Fact]
    public void UnavailableNetworkPath_NetworkVolume_QueriesFailFast()
    {
        var watch = Stopwatch.StartNew();

        var volume = Sandbox.Environment.GetVolumeForPath(MissingShare);
        var exists = Record.Exception(() => Assert.False(Sandbox.FileSystem.Exists(MissingShare)));
        var entry = Record.Exception(() => Sandbox.FileSystem.GetEntry(MissingShare));
        var list = Record.Exception(() => Sandbox.FileSystem.EnumerateDirectory(@"\\127.0.0.1\UninstallerQaNoSuchShare$"));

        watch.Stop();
        Assert.True(volume is null || volume.Kind == VolumeKind.Network, $"Volume: {volume}");
        Assert.True(exists is null or SystemIoException { Kind: IoErrorKind.NotFound or IoErrorKind.Other }, $"Exists: {exists}");
        Assert.True(entry is null or SystemIoException { Kind: IoErrorKind.NotFound or IoErrorKind.Other }, $"GetEntry: {entry}");
        Assert.True(list is SystemIoException { Kind: IoErrorKind.NotFound or IoErrorKind.Other }, $"EnumerateDirectory: {list}");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"Took {watch.Elapsed}.");
    }

    /// <summary>The sandbox lies on a local fixed volume whose root is a prefix of the path.</summary>
    [Fact]
    public void SandboxPath_Volume_IsFixedNtfsLocal()
    {
        var volume = Sandbox.Environment.GetVolumeForPath(Sandbox.Directory);

        Assert.NotNull(volume);
        Assert.Equal(VolumeKind.Fixed, volume.Kind);
        Assert.StartsWith(volume.RootPath, Sandbox.Directory, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Spec edge case: a link whose target does not exist is deleted as a link without an error (junction variant).</summary>
    [Fact]
    public void DanglingJunction_DeletedAsLink()
    {
        var link = Path.Combine(Sandbox.Directory, "dangling");
        RawSetup.CreateJunction(link, Path.Combine(Sandbox.Directory, "missing-target"));

        Assert.True(Sandbox.FileSystem.Exists(link));
        Assert.Equal(ReparsePointKind.Junction, Sandbox.FileSystem.GetEntry(link)!.ReparsePoint!.Kind);
        Sandbox.FileSystem.DeleteReparsePoint(link);

        Assert.False(Sandbox.FileSystem.Exists(link));
    }
}
