using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Environment;
using Uninstaller.Platform.FileSystem;
using Uninstaller.Platform.IntegrationTests.Sandbox;
using Uninstaller.Platform.Registry;

namespace Uninstaller.Platform.IntegrationTests.Qa;

/// <summary>
/// P-01 QA, safety-1 T-4 / O-3 (S-17): the RAW fallback cleanup of the sandbox (used only when the Platform primitives fail)
/// must not pass through links either. Forced via <see cref="TestSandbox.ForceRawCleanup"/>; the links point into ANOTHER
/// sandbox, so even a wrong follow stays inside test areas.
/// </summary>
public sealed class QaSandboxFallbackCleanupTests
{
    [Fact]
    public void RawFallback_JunctionTargetInOtherSandbox_Untouched()
    {
        using var other = new TestSandbox();
        var victim = Path.Combine(other.Directory, "vdir");
        var keep = Path.Combine(victim, "keep.txt");
        var inner = Path.Combine(victim, @"sub\inner.txt");
        Directory.CreateDirectory(Path.Combine(victim, "sub"));
        File.WriteAllBytes(keep, [7]);
        File.WriteAllBytes(inner, [8]);
        RawSetup.SetAttributes(keep, FileAttributes.ReadOnly);

        var sandbox = new TestSandbox { ForceRawCleanup = true };
        var directory = sandbox.Directory;
        var registryRoot = sandbox.RegistryRoot;
        RawSetup.CreateJunction(Path.Combine(directory, "j"), victim);
        File.WriteAllBytes(Path.Combine(directory, "own.txt"), [1]);
        RawSetup.SetAttributes(Path.Combine(directory, "own.txt"), FileAttributes.ReadOnly);

        try
        {
            var e = Assert.Throws<InvalidOperationException>(sandbox.Dispose);

            Assert.Equal([7], File.ReadAllBytes(keep));
            Assert.Equal([8], File.ReadAllBytes(inner));
            Assert.True(RawSetup.GetAttributes(keep)!.Value.HasFlag(FileAttributes.ReadOnly), "The raw fallback cleared ReadOnly through the junction.");
            Assert.False(e.Message.Contains("raw directory removal:", StringComparison.Ordinal), e.Message);
            Assert.Null(RawSetup.GetAttributes(directory));
        }
        finally
        {
            RemoveLeftovers(directory, registryRoot);
        }
    }

    [Fact]
    public void RawFallback_DirectorySymlinkTargetInOtherSandbox_Untouched()
    {
        using var other = new TestSandbox();
        var victim = Path.Combine(other.Directory, "vdir");
        var keep = Path.Combine(victim, "keep.txt");
        Directory.CreateDirectory(victim);
        File.WriteAllBytes(keep, [7]);
        RawSetup.SetAttributes(keep, FileAttributes.ReadOnly);

        var sandbox = new TestSandbox { ForceRawCleanup = true };
        var directory = sandbox.Directory;
        var registryRoot = sandbox.RegistryRoot;
        try
        {
            Directory.CreateSymbolicLink(RawSetup.Extended(Path.Combine(directory, "s")), victim);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            sandbox.ForceRawCleanup = false;
            sandbox.Dispose();
            Assert.Skip($"Symbolic links cannot be created (privilege / developer mode): {x.Message}");
        }

        try
        {
            var e = Assert.Throws<InvalidOperationException>(sandbox.Dispose);

            Assert.Equal([7], File.ReadAllBytes(keep));
            Assert.True(RawSetup.GetAttributes(keep)!.Value.HasFlag(FileAttributes.ReadOnly), "The raw fallback cleared ReadOnly through the symlink.");
            Assert.False(e.Message.Contains("raw directory removal:", StringComparison.Ordinal), e.Message);
            Assert.Null(RawSetup.GetAttributes(directory));
        }
        finally
        {
            RemoveLeftovers(directory, registryRoot);
        }
    }

    /// <remarks>BUG-003-04: RegistryKey.DeleteSubKeyTree opens subkeys by name and follows REG_LINK.</remarks>
    [Fact]
    [Trait("Bug", "BUG-003-04")]
    public void RawFallback_RegistryLinkTargetInOtherSandbox_Untouched()
    {
        using var other = new TestSandbox();
        var target = other.RegistryRoot + @"\Target";
        using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(target + @"\Child"))
        {
            key.SetValue("inner", "yes");
        }

        using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(target, writable: true)!)
        {
            key.SetValue("keep", "yes");
        }

        var sandbox = new TestSandbox { ForceRawCleanup = true };
        var registryRoot = sandbox.RegistryRoot;
        Microsoft.Win32.Registry.CurrentUser.CreateSubKey(registryRoot + @"\Sub").Dispose();
        RawSetup.CreateRegistryLink(registryRoot + @"\Sub\Link", $@"\REGISTRY\USER\{sandbox.Environment.CurrentUserSid}\{target}");

        try
        {
            Assert.Throws<InvalidOperationException>(sandbox.Dispose);

            using var targetKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(target);
            Assert.True(targetKey is not null, "The raw fallback deleted the target of a registry link (another sandbox's key).");
            Assert.Equal("yes", targetKey.GetValue("keep"));
            using var child = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(target + @"\Child");
            Assert.True(child is not null, "The raw fallback deleted a subkey of the link target.");
            using var gone = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(registryRoot);
            Assert.Null(gone);
        }
        finally
        {
            RemoveLeftovers(null, registryRoot);
        }
    }

    /// <summary>Whatever the raw fallback left — removed by the Platform primitives (never follow links).</summary>
    private static void RemoveLeftovers(string? directory, string registryRoot)
    {
        var fs = new WindowsFileSystem();
        var tempRoot = fs.TryGetLongPath(TestSandbox.TempRoot()) ?? TestSandbox.TempRoot();
        if (directory is not null && fs.Exists(directory))
        {
            // S-17: only a sandbox directory of this test run.
            Assert.StartsWith(tempRoot + "\\", directory, StringComparison.OrdinalIgnoreCase);
            foreach (var entry in fs.EnumerateRecursive(directory).Reverse())
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    fs.SetAttributes(entry.Path, entry.Attributes & (FileAttributes.Hidden | FileAttributes.Archive));
                }

                if (entry.IsReparsePoint)
                {
                    fs.DeleteReparsePoint(entry.Path);
                }
                else if (entry.IsDirectory)
                {
                    fs.DeleteEmptyDirectory(entry.Path);
                }
                else
                {
                    fs.DeleteFile(entry.Path);
                }
            }

            fs.DeleteEmptyDirectory(directory);
        }

        Assert.StartsWith(TestSandbox.RegistryParent + "\\", registryRoot, StringComparison.Ordinal);
        var registry = new WindowsRegistry(new WindowsSystemEnvironment());
        if (registry.KeyExists(RegistryHive.CurrentUser, RegistryView.Registry64, registryRoot))
        {
            registry.DeleteKeyTree(RegistryHive.CurrentUser, RegistryView.Registry64, registryRoot);
        }
    }
}
