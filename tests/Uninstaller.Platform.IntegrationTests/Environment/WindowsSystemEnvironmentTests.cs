using System.Diagnostics;
using System.Security.Principal;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.Environment;

/// <summary>F-003 FR-10, FR-26: environment answers checked against the real OS (read-only, except AC-30 in the Sandbox category).</summary>
public sealed class WindowsSystemEnvironmentTests : SandboxTestBase
{
    /// <summary>AC-16: every known folder is absolute, exists, has no unexpanded variables and no trailing '\' (except SystemDrive).</summary>
    [Fact]
    public void KnownFolders_AbsoluteExistingNoPercent()
    {
        foreach (var folder in Enum.GetValues<KnownFolder>().Where(f => f < FirstOptionalFolder))
        {
            var path = Sandbox.Environment.GetKnownFolder(folder);

            Assert.False(path is null, $"{folder} is null.");
            Assert.True(Path.IsPathFullyQualified(path), $"{folder}: '{path}' is not absolute.");
            Assert.DoesNotContain('%', path);
            Assert.False(path.StartsWith(@"\\?\", StringComparison.Ordinal), $"{folder}: '{path}' has a prefix.");
            Assert.True(Directory.Exists(path), $"{folder}: '{path}' does not exist.");
            if (folder == KnownFolder.SystemDrive)
            {
                Assert.Equal(Path.GetPathRoot(System.Environment.SystemDirectory), path, ignoreCase: true);
            }
            else
            {
                Assert.False(path.EndsWith('\\'), $"{folder}: '{path}' ends with '\\'.");
            }
        }
    }

    /// <summary>First member added by P-03 (design §5.3): these may be null (e.g. OneDrive not configured) or not exist yet.</summary>
    private const KnownFolder FirstOptionalFolder = KnownFolder.Startup;

    /// <summary>P-03 §5.3: the new known folders are null or an absolute path without '%' and without a trailing '\'.</summary>
    [Fact]
    public void OptionalKnownFolders_NullOrAbsoluteWithoutPercent()
    {
        foreach (var folder in Enum.GetValues<KnownFolder>().Where(f => f >= FirstOptionalFolder))
        {
            var path = Sandbox.Environment.GetKnownFolder(folder);
            if (path is null)
            {
                continue;
            }

            Assert.True(Path.IsPathFullyQualified(path), $"{folder}: '{path}' is not absolute.");
            Assert.DoesNotContain('%', path);
            Assert.False(path.StartsWith(@"\\?\", StringComparison.Ordinal), $"{folder}: '{path}' has a prefix.");
            Assert.False(path.EndsWith('\\'), $"{folder}: '{path}' ends with '\\'.");
        }
    }

    [Fact]
    public void Volumes_SystemVolumeIsFixedAndMarked()
    {
        var systemRoot = Path.GetPathRoot(System.Environment.SystemDirectory)!;

        var volumes = Sandbox.Environment.GetVolumes();

        var system = Assert.Single(volumes, v => v.IsSystem);
        Assert.Equal(systemRoot, system.RootPath, ignoreCase: true);
        Assert.Equal(VolumeKind.Fixed, system.Kind);
        Assert.False(string.IsNullOrEmpty(system.FileSystem));
        Assert.All(volumes, v => Assert.EndsWith(@"\", v.RootPath, StringComparison.Ordinal));
        Assert.Equal(system, Sandbox.Environment.GetVolumeForPath(System.Environment.SystemDirectory));
    }

    [Fact]
    public void CurrentUserSid_IsProcessUser()
    {
        using var identity = WindowsIdentity.GetCurrent();

        Assert.Equal(identity.User!.Value, Sandbox.Environment.CurrentUserSid);
    }

    /// <summary>
    /// AC-30: a path under a folder mount point belongs to the mounted volume, not to the volume of the folder. Needs a VHDX
    /// attached by diskpart (elevation, a disposable machine) — Category=Sandbox only.
    /// </summary>
    [SandboxFact]
    public void GetVolumeForPath_UnderFolderMountPoint_IsMountedVolume()
    {
        SandboxEnvironment.RequireElevation();
        var vhdx = Path.Combine(Sandbox.Directory, "volume.vhdx");
        var mount = Path.Combine(Sandbox.Directory, @"Mnt\Vol");
        Directory.CreateDirectory(mount);
        Sandbox.RegisterCleanup(() => RunDiskpart($"select vdisk file=\"{vhdx}\"", "detach vdisk"));
        RunDiskpart(
            $"create vdisk file=\"{vhdx}\" maximum=64 type=expandable",
            $"select vdisk file=\"{vhdx}\"",
            "attach vdisk",
            "create partition primary",
            "format fs=ntfs quick",
            $"assign mount=\"{mount}\"");

        var volume = Sandbox.Environment.GetVolumeForPath(Path.Combine(mount, @"sub\file.txt"));

        Assert.NotNull(volume);
        Assert.Equal(mount + "\\", volume.RootPath, ignoreCase: true);
        Assert.Equal(VolumeKind.Fixed, volume.Kind);
        Assert.Equal("NTFS", volume.FileSystem);
        Assert.False(volume.IsSystem);
        Assert.NotEqual(volume, Sandbox.Environment.GetVolumeForPath(Path.Combine(Sandbox.Directory, "Mnt")));
    }

    private void RunDiskpart(params string[] commands)
    {
        var script = Path.Combine(Sandbox.Directory, Guid.NewGuid().ToString("N") + ".diskpart.txt");
        File.WriteAllLines(script, commands);
        try
        {
            using var process = Process.Start(new ProcessStartInfo("diskpart.exe", $"/s \"{script}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            })!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"diskpart failed ({process.ExitCode}): {output}");
            }
        }
        finally
        {
            File.Delete(script);
        }
    }
}
