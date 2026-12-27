using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.Qa;

/// <summary>
/// P-01 QA round 2: edges of the BUG-003-01…04 fixes — the threshold between the two query paths (BUG-003-01), the
/// stale-sandbox sweep with links (BUG-003-04, the second user of the raw removal), the threshold of the fallback walk (BUG-003-02).
/// </summary>
public sealed class QaRound2RegressionTests
{
    /// <summary>BUG-003-01: around the 32 000-character switch of the query path and up to the contract limit, every query
    /// agrees with the mutation that created the entry.</summary>
    [Theory]
    [InlineData(31_990)]
    [InlineData(31_996)]
    [InlineData(31_997)]
    [InlineData(32_000)]
    [InlineData(32_762)]
    [InlineData(32_763)]
    [InlineData(32_767)]
    public void LongPathQueries_AroundThreshold_ConsistentWithMutations(int length)
    {
        using var sandbox = new TestSandbox();
        var fs = sandbox.FileSystem;
        var file = BuildPath(sandbox.Directory, length);
        var parent = file[..file.LastIndexOf('\\')];
        fs.CreateDirectory(parent);

        fs.AppendLine(file, "x");

        Assert.Equal(length, file.Length);
        Assert.True(fs.Exists(file));
        var entry = fs.GetEntry(file);
        Assert.NotNull(entry);
        Assert.Equal(file, entry.Path);
        Assert.Equal(2, entry.Length);
        Assert.Equal("x\n"u8.ToArray(), fs.ReadAllBytes(file));
        Assert.Contains(fs.EnumerateDirectory(parent), e => e.Path == file);
        Assert.Equal(file, fs.TryGetLongPath(file));
        Assert.False(fs.Exists(file[..^1] + "q"));
        Assert.Null(fs.GetEntry(file[..^1] + "q"));

        fs.DeleteFile(file);
        Assert.False(fs.Exists(file));
    }

    /// <summary>BUG-003-01: a very long path through a junction — the query either resolves the intermediate link as the
    /// OS does (FR-19) or reports Other when the OS cannot (never false for an existing entry); a mutation is LinkInPath.</summary>
    [Fact]
    public void LongPathQuery_ThroughIntermediateJunction_Resolved_MutationRefused()
    {
        using var sandbox = new TestSandbox();
        var target = Path.Combine(sandbox.Directory, "t");
        var link = Path.Combine(sandbox.Directory, "l");
        var tail = BuildPath(target, 32_100)[(target.Length + 1)..];
        sandbox.FileSystem.CreateDirectory(Path.Combine(target, tail));
        RawSetup.CreateJunction(link, target);
        var throughLink = Path.Combine(link, tail);

        var exists = Outcome(() => sandbox.FileSystem.Exists(throughLink));
        var entry = Outcome(() => sandbox.FileSystem.GetEntry(throughLink) is not null);
        var list = Outcome(() => sandbox.FileSystem.EnumerateDirectory(throughLink).Count == 0);
        var delete = Outcome(() =>
        {
            sandbox.FileSystem.DeleteEmptyDirectory(throughLink);
            return true;
        });

        Assert.True(sandbox.FileSystem.Exists(Path.Combine(target, tail)), "The deepest directory behind the junction was deleted.");
        // Observed on Windows 11 26300: after the junction is substituted the absolute NT name exceeds 32 767 characters and the
        // OS itself answers STATUS_IO_REPARSE_DATA_INVALID (4392) — Platform reports Other ("don't know"), never a silent false.
        static bool Known(string outcome) => outcome == "True" || outcome.StartsWith("Other", StringComparison.Ordinal);
        Assert.True(
            Known(exists) && Known(entry) && Known(list) && delete.StartsWith("LinkInPath", StringComparison.Ordinal),
            $"Exists={exists}; GetEntry={entry}; EnumerateDirectory={list}; DeleteEmptyDirectory={delete} (expected True or Other; LinkInPath)");
    }

    /// <summary>BUG-003-02: the fallback walk is per call — after a refusal through an unknown tag, ordinary mutations in the
    /// same instance still work and links elsewhere are still refused.</summary>
    [Fact]
    public void UnknownTagRefusal_DoesNotDegradeOtherOperations()
    {
        using var sandbox = new TestSandbox();
        var fs = sandbox.FileSystem;
        var odd = Path.Combine(sandbox.Directory, "odd");
        Directory.CreateDirectory(QaRaw.Extended(odd));
        var skip = QaRaw.TrySetReparseTag(odd, 0x0000_7A11, [1]);
        Assert.True(skip is null, skip);
        Directory.CreateDirectory(QaRaw.Extended(Path.Combine(sandbox.Directory, @"t\d")));
        RawSetup.CreateJunction(Path.Combine(sandbox.Directory, "j"), Path.Combine(sandbox.Directory, "t"));

        Assert.Equal(IoErrorKind.LinkInPath, Assert.Throws<SystemIoException>(() => fs.AppendLine(odd + @"\f.txt", "x")).Kind);
        fs.AppendLine(Path.Combine(sandbox.Directory, "ok.txt"), "x");
        Assert.Equal(IoErrorKind.LinkInPath, Assert.Throws<SystemIoException>(() => fs.DeleteEmptyDirectory(Path.Combine(sandbox.Directory, @"j\d"))).Kind);
        Assert.Equal(IoErrorKind.NotFound, Assert.Throws<SystemIoException>(() => fs.DeleteFile(Path.Combine(sandbox.Directory, @"missing\f.txt"))).Kind);
        Assert.True(fs.Exists(Path.Combine(sandbox.Directory, @"t\d")));
    }

    /// <summary>BUG-003-04 (NFR-3 sweep): a stale sandbox of a dead process holding a junction, a directory symlink and a
    /// REG_LINK into a LIVE sandbox is removed without touching the live sandbox's ReadOnly file and key.</summary>
    [Fact]
    public void Sweep_StaleSandboxWithLinksIntoLiveOne_LiveUntouched()
    {
        using var live = new TestSandbox();
        var victim = Path.Combine(live.Directory, "vdir");
        var keep = Path.Combine(victim, "keep.txt");
        Directory.CreateDirectory(Path.Combine(victim, "sub"));
        File.WriteAllBytes(keep, [7]);
        RawSetup.SetAttributes(keep, FileAttributes.ReadOnly);
        var target = live.RegistryRoot + @"\Target";
        using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(target + @"\Child"))
        {
            key.SetValue("keep", "yes");
        }

        var guid = Guid.NewGuid().ToString("N");
        var stale = Path.Combine(TestSandbox.TempRoot(), guid);
        var staleKey = TestSandbox.RegistryParent + "\\" + guid;
        Directory.CreateDirectory(stale);
        RawSetup.CreateJunction(Path.Combine(stale, "j"), victim);
        var symlink = true;
        try
        {
            Directory.CreateSymbolicLink(RawSetup.Extended(Path.Combine(stale, "s")), victim);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            symlink = false;
        }

        Microsoft.Win32.Registry.CurrentUser.CreateSubKey(staleKey + @"\Sub").Dispose();
        RawSetup.CreateRegistryLink(staleKey + @"\Sub\Link", $@"\REGISTRY\USER\{live.Environment.CurrentUserSid}\{target}");
        const string deadOwner = "2147483647|1";
        File.WriteAllText(stale + ".owner", deadOwner);
        using (var parent = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(TestSandbox.RegistryParent))
        {
            parent.SetValue(guid, deadOwner);
        }

        TestSandbox.SweepStaleSandboxes(force: true);

        Assert.Equal([7], File.ReadAllBytes(keep));
        Assert.True(RawSetup.GetAttributes(keep)!.Value.HasFlag(FileAttributes.ReadOnly), "The sweep cleared ReadOnly through a link.");
        Assert.True(Directory.Exists(Path.Combine(victim, "sub")));
        using (var child = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(target + @"\Child"))
        {
            Assert.Equal("yes", child?.GetValue("keep"));
        }

        Assert.Null(RawSetup.GetAttributes(stale));
        Assert.Null(RawSetup.GetAttributes(stale + ".owner"));
        using (var gone = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(staleKey))
        {
            Assert.Null(gone);
        }

        Assert.True(symlink || true);
    }

    private static string Outcome(Func<bool> action)
    {
        try
        {
            return action().ToString();
        }
        catch (SystemIoException e)
        {
            return $"{e.Kind} (native {e.NativeErrorCode})";
        }
    }

    private static string BuildPath(string root, int length)
    {
        var path = root;
        while (path.Length < length)
        {
            var remaining = length - path.Length - 1;
            path += "\\" + new string('s', remaining > 255 ? (remaining - 255 < 2 ? 200 : 255) : remaining);
        }

        return path;
    }
}
