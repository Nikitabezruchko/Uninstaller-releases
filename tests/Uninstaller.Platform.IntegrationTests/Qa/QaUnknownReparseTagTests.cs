using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.Qa;

/// <summary>
/// P-01 QA, safety-1 T-3 / O-4 (F-003 FR-15, FR-18): an intermediate segment that is a reparse point with a NON-surrogate tag.
/// Normal run: a third-party tag that no filter handles (created in the sandbox, no privilege needed). Category=Sandbox: a
/// cloud-files placeholder tag (the filter may handle it itself) — the case O-4 suspects the OBJ_DONT_REPARSE path misses.
/// Contract: every mutation through it → LinkInPath, in both modes (OBJ_DONT_REPARSE and the FR-21 segment walk).
/// </summary>
public sealed class QaUnknownReparseTagTests
{
    /// <summary>Third-party (non-Microsoft, non-surrogate) tag; REPARSE_GUID_DATA_BUFFER.</summary>
    private const uint ThirdPartyTag = 0x0000_7A11;

    /// <summary>IO_REPARSE_TAG_CLOUD_6 (OneDrive placeholder family, non-surrogate).</summary>
    private const uint CloudTag = 0x9000_601A;

    public static TheoryData<bool, string> Cases()
    {
        var data = new TheoryData<bool, string>();
        foreach (var walk in new[] { false, true })
        {
            foreach (var operation in Operations.Keys)
            {
                data.Add(walk, operation);
            }
        }

        return data;
    }

    /// <remarks>BUG-003-02: in the normal (OBJ_DONT_REPARSE) mode the refusal comes as Other instead of LinkInPath. The
    /// refusal itself happens (nothing is changed — asserted first), only the category differs from FR-15 / the fake.</remarks>
    [Theory]
    [MemberData(nameof(Cases))]
    [Trait("Bug", "BUG-003-02")]
    public void Mutation_ThroughThirdPartyTagDirectory_LinkInPath(bool forceSegmentWalk, string operation)
    {
        using var sandbox = new TestSandbox(forceSegmentWalk);
        var odd = Prepare(sandbox, ThirdPartyTag, out var skip);
        Assert.True(skip is null, skip);

        var e = Assert.Throws<SystemIoException>(() => Operations[operation](sandbox.FileSystem, odd, sandbox.Directory));

        AssertUntouched(sandbox, odd, ThirdPartyTag);
        Assert.True(e.Kind == IoErrorKind.LinkInPath, $"Expected LinkInPath, got {e.Kind} (native {e.NativeErrorCode}): {e.Message}");
    }

    /// <summary>The entry itself: described as a reparse point of kind Other with its tag; never descended; deletable as a link.</summary>
    [Fact]
    public void ThirdPartyTagDirectory_DescribedAsOtherLink_NotDescended_DeletedAsLink()
    {
        using var sandbox = new TestSandbox();
        var odd = Prepare(sandbox, ThirdPartyTag, out var skip);
        Assert.True(skip is null, skip);
        var fs = sandbox.FileSystem;

        var entry = fs.GetEntry(odd);
        Assert.NotNull(entry);
        Assert.NotNull(entry.ReparsePoint);
        Assert.Equal(ReparsePointKind.Other, entry.ReparsePoint.Kind);
        Assert.Equal(ThirdPartyTag, entry.ReparsePoint.Tag);
        Assert.Null(entry.ReparsePoint.Target);
        var listed = fs.EnumerateRecursive(sandbox.Directory).ToList();
        Assert.Contains(listed, x => x.Path == odd && x.IsReparsePoint);
        Assert.DoesNotContain(listed, x => x.Path.StartsWith(odd + "\\", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(IoErrorKind.WrongEntryType, Assert.Throws<SystemIoException>(() => fs.DeleteEmptyDirectory(odd)).Kind);

        fs.DeleteReparsePoint(odd);

        Assert.False(fs.Exists(odd));
    }

    /// <summary>T-3 on a real cloud placeholder tag — Windows Sandbox / VM only (the cloud filter may react to the tag).</summary>
    [SandboxFact]
    public void Mutation_ThroughCloudTagDirectory_LinkInPath_BothModes()
    {
        foreach (var walk in new[] { false, true })
        {
            using var sandbox = new TestSandbox(walk);
            var odd = Prepare(sandbox, CloudTag, out var skip);
            if (skip is not null)
            {
                Assert.Skip("The OS refused a cloud placeholder tag from user mode: " + skip);
            }

            var answers = new List<string>();
            foreach (var (name, operation) in Operations)
            {
                var e = Record.Exception(() => operation(sandbox.FileSystem, odd, sandbox.Directory));
                answers.Add($"{name}: {(e is SystemIoException s ? s.Kind.ToString() : e?.GetType().Name ?? "succeeded")}");
            }

            Assert.True(
                answers.All(a => a.EndsWith(": LinkInPath", StringComparison.Ordinal)),
                $"forceSegmentWalk={walk}; answers through a cloud-tag directory:{System.Environment.NewLine}{string.Join(System.Environment.NewLine, answers)}");
        }
    }

    private static readonly Dictionary<string, Action<IFileSystem, string, string>> Operations = new()
    {
        ["CreateDirectory"] = (fs, odd, _) => fs.CreateDirectory(odd + @"\new"),
        ["CreateProtectedDirectory"] = (fs, odd, _) => fs.CreateProtectedDirectory(odd + @"\new", grantUsersRead: true),
        ["SetAttributes"] = (fs, odd, _) => fs.SetAttributes(odd + @"\f.txt", FileAttributes.Hidden),
        ["MoveSource"] = (fs, odd, root) => fs.Move(odd + @"\f.txt", root + @"\moved.txt"),
        ["MoveDestination"] = (fs, odd, root) => fs.Move(root + @"\src.txt", odd + @"\moved.txt"),
        ["DeleteFile"] = (fs, odd, _) => fs.DeleteFile(odd + @"\f.txt"),
        ["DeleteEmptyDirectory"] = (fs, odd, _) => fs.DeleteEmptyDirectory(odd + @"\d"),
        ["DeleteReparsePoint"] = (fs, odd, _) => fs.DeleteReparsePoint(odd + @"\l"),
        ["WriteAllBytesAtomic"] = (fs, odd, _) => fs.WriteAllBytesAtomic(odd + @"\f.txt", new byte[] { 1 }),
        ["AppendLine"] = (fs, odd, _) => fs.AppendLine(odd + @"\f.txt", "x"),
    };

    /// <returns>"&lt;sandbox&gt;\outer\odd" — an empty directory carrying the tag; "&lt;sandbox&gt;\src.txt" exists.</returns>
    private static string Prepare(TestSandbox sandbox, uint tag, out string? skip)
    {
        var odd = Path.Combine(sandbox.Directory, @"outer\odd");
        sandbox.EnsureInside(odd);
        Directory.CreateDirectory(QaRaw.Extended(odd));
        File.WriteAllBytes(QaRaw.Extended(Path.Combine(sandbox.Directory, "src.txt")), [1]);
        skip = QaRaw.TrySetReparseTag(odd, tag, [1, 2, 3, 4]);
        return odd;
    }

    private static void AssertUntouched(TestSandbox sandbox, string odd, uint tag)
    {
        var entry = sandbox.FileSystem.GetEntry(odd);
        Assert.NotNull(entry);
        Assert.Equal(tag, entry.ReparsePoint?.Tag);
        Assert.True(File.Exists(QaRaw.Extended(Path.Combine(sandbox.Directory, "src.txt"))));
        Assert.False(File.Exists(QaRaw.Extended(Path.Combine(sandbox.Directory, "moved.txt"))));
    }
}
