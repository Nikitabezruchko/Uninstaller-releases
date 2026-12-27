using System.Reflection;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Platform.IntegrationTests.Sandbox;

/// <summary>F-003 FR-12, FR-13 (SAFETY S-17): the sandbox itself — interception, cleanup in any outcome, opt-in category.</summary>
public sealed class SandboxSelfTests
{
    private const RegistryView View64 = RegistryView.Registry64;

    /// <summary>AC-12: mutations outside the sandbox never reach the system and are reported with their target.</summary>
    [Fact]
    public void MutationsOutsideSandbox_Intercepted_NothingCreated()
    {
        using var other = new TestSandbox();
        using var sandbox = new TestSandbox();
        var otherKey = @"Software\UninstallerTests_Other\" + Guid.NewGuid().ToString("N");
        var otherFile = Path.Combine(other.Directory, "f.txt");
        var missing = Path.Combine(TestSandbox.TempRoot(), Guid.NewGuid().ToString("N") + ".txt");

        var keyViolation = Assert.Throws<SandboxViolationException>(() => sandbox.Registry.CreateKey(RegistryHive.CurrentUser, View64, otherKey));
        var prefixViolation = Assert.Throws<SandboxViolationException>(() =>
            sandbox.Registry.CreateKey(RegistryHive.CurrentUser, View64, sandbox.RegistryRoot + "x"));
        var fileViolation = Assert.Throws<SandboxViolationException>(() => sandbox.FileSystem.WriteAllBytesAtomic(otherFile, new byte[] { 1 }));
        var deleteViolation = Assert.Throws<SandboxViolationException>(() => sandbox.FileSystem.DeleteFile(missing));
        var dotViolation = Assert.Throws<SandboxViolationException>(() =>
            sandbox.FileSystem.CreateDirectory(sandbox.Directory + @"\..\" + Guid.NewGuid().ToString("N")));

        Assert.Contains(otherKey, keyViolation.Target, StringComparison.Ordinal);
        Assert.Contains(sandbox.RegistryRoot + "x", prefixViolation.Target, StringComparison.Ordinal);
        Assert.Equal(otherFile, fileViolation.Target);
        Assert.Equal(missing, deleteViolation.Target);
        Assert.Contains("..", dotViolation.Target, StringComparison.Ordinal);
        using (var created = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(otherKey))
        {
            Assert.Null(created);
        }

        using (var created = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(sandbox.RegistryRoot + "x"))
        {
            Assert.Null(created);
        }

        Assert.Null(RawSetup.GetAttributes(otherFile));
        Assert.Equal(5, sandbox.TakeViolations().Count);
    }

    [Fact]
    public void UnacknowledgedViolation_FailsDispose_SandboxStillRemoved()
    {
        var sandbox = new TestSandbox();
        var outside = Path.Combine(TestSandbox.TempRoot(), Guid.NewGuid().ToString("N"));
        Assert.Throws<SandboxViolationException>(() => sandbox.FileSystem.CreateDirectory(outside));

        var e = Assert.Throws<InvalidOperationException>(sandbox.Dispose);

        Assert.Contains(outside, e.Message, StringComparison.Ordinal);
        Assert.Null(RawSetup.GetAttributes(sandbox.Directory));
        Assert.Null(RawSetup.GetAttributes(outside));
    }

    /// <summary>
    /// AC-13: a failing test still leaves nothing behind — files, a ReadOnly file, a junction and a registry link are removed
    /// with the sandbox, and their targets in another sandbox stay intact (links are never followed by the cleanup).
    /// </summary>
    [Fact]
    public void ExceptionInsideSandbox_DirectoryAndKeyRemoved()
    {
        using var other = new TestSandbox();
        var otherFile = Path.Combine(other.Directory, "keep.txt");
        File.WriteAllBytes(otherFile, [7]);
        using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(other.RegistryRoot + @"\Target"))
        {
            key.SetValue("keep", "yes");
        }

        string directory = string.Empty;
        string registryRoot = string.Empty;
        var e = Assert.Throws<InvalidOperationException>(FailingTest);

        void FailingTest()
        {
            using var sandbox = new TestSandbox();
            directory = sandbox.Directory;
            registryRoot = sandbox.RegistryRoot;
            Directory.CreateDirectory(Path.Combine(directory, @"a\b"));
            File.WriteAllBytes(Path.Combine(directory, @"a\b\f.bin"), [1, 2, 3]);
            var readOnly = Path.Combine(directory, @"a\ro.txt");
            File.WriteAllBytes(readOnly, [4]);
            RawSetup.SetAttributes(readOnly, FileAttributes.ReadOnly);
            RawSetup.CreateJunction(Path.Combine(directory, "junction"), other.Directory);
            Microsoft.Win32.Registry.CurrentUser.CreateSubKey(registryRoot + @"\Sub").Dispose();
            RawSetup.CreateRegistryLink(
                registryRoot + @"\Sub\Link",
                $@"\REGISTRY\USER\{sandbox.Environment.CurrentUserSid}\{other.RegistryRoot}\Target");
            throw new InvalidOperationException("Simulated test failure.");
        }

        Assert.Equal("Simulated test failure.", e.Message);
        Assert.Null(RawSetup.GetAttributes(directory));
        Assert.Null(RawSetup.GetAttributes(directory + ".owner"));
        using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(registryRoot))
        {
            Assert.Null(key);
        }

        Assert.Equal([7], File.ReadAllBytes(otherFile));
        using (var target = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(other.RegistryRoot + @"\Target"))
        {
            Assert.Equal("yes", target?.GetValue("keep"));
        }
    }

    /// <summary>NFR-3: after Dispose nothing of the sandbox is left (directory, owner marker, key, owner value).</summary>
    [Fact]
    public void AfterDispose_NothingLeft()
    {
        var sandbox = new TestSandbox();
        var guid = Path.GetFileName(sandbox.Directory);
        sandbox.FileSystem.CreateDirectory(Path.Combine(sandbox.Directory, "x"));
        sandbox.Registry.CreateKey(RegistryHive.CurrentUser, View64, sandbox.RegistryRoot + @"\k");
        sandbox.Registry.SetValue(RegistryHive.CurrentUser, View64, sandbox.RegistryRoot + @"\k", "v", RegistryValue.DWord(1));

        sandbox.Dispose();

        AssertSandboxGone(sandbox.Directory, sandbox.RegistryRoot, guid);
    }

    /// <summary>NFR-3: a sandbox whose owner process no longer runs is removed by the sweep; live ones are kept.</summary>
    [Fact]
    public void StaleSandboxOfDeadProcess_RemovedBySweep_LiveKept()
    {
        using var live = new TestSandbox();
        var guid = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(TestSandbox.TempRoot(), guid);
        var registryRoot = TestSandbox.RegistryParent + "\\" + guid;
        Directory.CreateDirectory(Path.Combine(directory, "left"));
        var readOnly = Path.Combine(directory, @"left\ro.txt");
        File.WriteAllBytes(readOnly, [1]);
        RawSetup.SetAttributes(readOnly, FileAttributes.ReadOnly);

        // No process has this id (ids are multiples of 4): the owner is dead.
        const string deadOwner = "2147483647|1";
        File.WriteAllText(directory + ".owner", deadOwner);
        Microsoft.Win32.Registry.CurrentUser.CreateSubKey(registryRoot + @"\k").Dispose();
        using (var parent = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(TestSandbox.RegistryParent))
        {
            parent.SetValue(guid, deadOwner);
        }

        TestSandbox.SweepStaleSandboxes(force: true);

        AssertSandboxGone(directory, registryRoot, guid);
        Assert.NotNull(RawSetup.GetAttributes(live.Directory));
        using var liveKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(live.RegistryRoot);
        Assert.NotNull(liveKey);
    }

    /// <summary>AC-14: the Sandbox category is opt-in — the attribute skips unless UNINSTALLER_SANDBOX=1 and carries the trait.</summary>
    [Fact]
    public void SandboxFact_SkippedWithoutVariable()
    {
        var attribute = typeof(SandboxSelfTests).GetMethod(nameof(Canary_MustNotRun))!.GetCustomAttribute<SandboxFactAttribute>()!;

        Assert.False(string.IsNullOrEmpty(attribute.Skip));
        Assert.Equal(nameof(SandboxEnvironment.IsEnabled), attribute.SkipUnless);
        Assert.Equal(typeof(SandboxEnvironment), attribute.SkipType);
        Assert.Contains(new KeyValuePair<string, string>("Category", "Sandbox"), attribute.GetTraits());
        Assert.Equal(System.Environment.GetEnvironmentVariable("UNINSTALLER_SANDBOX") == "1", SandboxEnvironment.IsEnabled);
    }

    /// <summary>AC-14 canary: without UNINSTALLER_SANDBOX=1 this body must never execute (the run shows it as skipped).</summary>
    [SandboxFact]
    public void Canary_MustNotRun()
    {
        if (!SandboxEnvironment.IsEnabled)
        {
            Assert.Fail("A Category=Sandbox test ran without UNINSTALLER_SANDBOX=1.");
        }
    }

    private static void AssertSandboxGone(string directory, string registryRoot, string guid)
    {
        Assert.Null(RawSetup.GetAttributes(directory));
        Assert.Null(RawSetup.GetAttributes(directory + ".owner"));
        using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(registryRoot))
        {
            Assert.Null(key);
        }

        using var parent = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(TestSandbox.RegistryParent);
        Assert.Null(parent?.GetValue(guid));
    }
}
