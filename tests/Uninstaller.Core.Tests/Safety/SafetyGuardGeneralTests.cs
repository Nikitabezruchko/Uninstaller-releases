using Microsoft.Extensions.Logging;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Safety;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>F-008 FR-1 – FR-7: one rule set for both operations, fail-closed, logging, thread safety.</summary>
public sealed class SafetyGuardGeneralTests
{
    /// <summary>AC-1.</summary>
    [Fact]
    public void ProtectedPath_RejectedByEvaluateAndRecheck_Identically()
    {
        using var world = new GuardWorld();
        var target = world.File(@"C:\Windows\System32\x.dll");

        var evaluated = world.Evaluate(target);
        var rechecked = world.Recheck(target);

        VerdictAssert.Rejected(evaluated, SafetyRuleId.S03, SafetyReason.InsideProtectedFolder);
        Assert.Equal((evaluated.Rule, evaluated.Reason, evaluated.Subject), (rechecked.Rule, rechecked.Reason, rechecked.Subject));
    }

    /// <summary>AC-2, FR-2: an additional rule acts in both operations without changes of the callers.</summary>
    [Fact]
    public void AdditionalRule_ActsInEvaluateAndRecheck()
    {
        using var world = new GuardWorld(new RejectPathRule(@"C:\Test\X"));
        var target = world.File(@"C:\Test\X", isDirectory: true);

        VerdictAssert.Rejected(world.Evaluate(target), SafetyRuleId.S05, SafetyReason.ProtectedFolder);
        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S05, SafetyReason.ProtectedFolder);
        VerdictAssert.Allowed(world.Evaluate(world.File(@"C:\Test\Y")));
    }

    /// <summary>FR-4: an exception of an additional rule is CheckFailed attributed to that rule.</summary>
    [Fact]
    public void ThrowingRule_IsCheckFailed_NoException()
    {
        using var world = new GuardWorld(new ThrowingRule());

        var verdict = world.Recheck(world.File(@"C:\Users\u\AppData\Roaming\App\x.dat"));

        VerdictAssert.Rejected(verdict, SafetyRuleId.S09, SafetyReason.CheckFailed);
        Assert.Contains(world.Logger.Warnings, e => e.Exception is InvalidOperationException);
    }

    /// <summary>AC-3: an unreadable ancestor is CheckFailed in both operations.</summary>
    [Fact]
    public void UnreadableAncestor_IsCheckFailed()
    {
        using var world = new GuardWorld();
        world.Files.AddDirectory(@"C:\Users\u\AppData\Roaming\App");
        world.Files.InjectFault(FakeFileSystemOperation.EnumerateDirectory, @"C:\Users\u\AppData\Roaming\App", IoErrorKind.AccessDenied, times: 2);
        var target = world.File(@"C:\Users\u\AppData\Roaming\App\x.dat");

        Assert.Equal(SafetyReason.CheckFailed, world.Evaluate(target).Reason);
        Assert.Equal(SafetyReason.CheckFailed, world.Recheck(target).Reason);
    }

    /// <summary>FR-4: the path itself cannot be worked out — a refusal, not an exception.</summary>
    [Fact]
    public void PathCannotBeWorkedOut_IsCheckFailed()
    {
        using var world = new GuardWorld();
        world.Files.InjectFault(FakeFileSystemOperation.TryGetLongPath, @"C:\PROGRA~2", IoErrorKind.Other, times: 5);

        var verdict = world.EvaluatePath(@"C:\PROGRA~2\App\x.dll", isDirectory: false);

        Assert.False(verdict.IsAllowed);
        Assert.Equal(SafetyRuleId.S19, verdict.Rule);
    }

    [Fact]
    public void AMissingRule_IsAnErrorAtTheStart()
    {
        using var world = new GuardWorld(null!, new ThrowingRule());

        Assert.Throws<ArgumentException>(() => world.Guard);
    }

    /// <summary>AC-4: settings that cannot be read reject any file target.</summary>
    [Fact]
    public void UnreadableSettings_IsCheckFailed()
    {
        using var world = new GuardWorld();
        world.Settings.Current.Returns(_ => throw new InvalidOperationException("Not loaded."));

        var verdict = world.Recheck(world.File(@"C:\Users\u\AppData\Roaming\Discord\x"));

        VerdictAssert.Rejected(verdict, SafetyRuleId.S03, SafetyReason.CheckFailed);
    }

    /// <summary>AC-5, FR-14: a required known folder that cannot be determined rejects every file target.</summary>
    [Fact]
    public void MissingRequiredKnownFolder_IsCheckFailed()
    {
        using var world = new GuardWorld();
        world.Environment.SetKnownFolder(KnownFolder.Windows, null);

        var verdict = world.Evaluate(world.File(@"C:\Users\u\AppData\Roaming\App"));

        VerdictAssert.Rejected(verdict, SafetyRuleId.S03, SafetyReason.CheckFailed);
        Assert.Equal(nameof(KnownFolder.Windows), verdict.Subject);
    }

    /// <summary>Edge case: an optional known folder that does not exist is no error (standard location still protected).</summary>
    [Fact]
    public void MissingOptionalKnownFolder_IsNoError()
    {
        using var world = new GuardWorld();
        world.Environment.SetKnownFolder(KnownFolder.SavedGames, null);

        VerdictAssert.Rejected(world.Evaluate(world.File(@"C:\Users\u\Saved Games", isDirectory: true)), SafetyRuleId.S03, SafetyReason.ProtectedFolder);
        VerdictAssert.Allowed(world.Evaluate(world.File(@"C:\Users\u\Saved Games\Vendor", isDirectory: true)));
    }

    /// <summary>AC-6, FR-5: a rejection is logged with the rule, the reason and the key; an allowed target — Debug only.</summary>
    [Fact]
    public void Rejection_IsLogged_AllowedIsNot()
    {
        using var world = new GuardWorld();

        world.Evaluate(world.Key(@"HKLM\SOFTWARE\Microsoft"));

        var entry = Assert.Single(world.Logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("S-04", entry.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(SafetyReason.ProtectedKey), entry.Message, StringComparison.Ordinal);
        Assert.Contains(@"HKLM\SOFTWARE\Microsoft", entry.Message, StringComparison.Ordinal);

        var before = world.Logger.Entries.Count;
        VerdictAssert.Allowed(world.Evaluate(world.Key(@"HKCU\Software\Discord")));
        Assert.All(world.Logger.Entries.Skip(before), e => Assert.True(e.Level <= LogLevel.Debug));
    }

    /// <summary>FR-4: unknown kind of target — CheckFailed, no exception.</summary>
    [Fact]
    public void UnknownTargetKind_IsCheckFailed()
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Evaluate(new UnknownTarget()), SafetyRuleId.S19, SafetyReason.CheckFailed);
    }

    /// <summary>AC-7, FR-6: parallel Evaluate on one context gives the sequential verdicts.</summary>
    [Fact]
    public async Task ParallelEvaluate_EqualsSequential()
    {
        using var world = new GuardWorld();
        world.Files.AddDirectory(@"C:\Users\u\AppData\Roaming\Discord\cache");
        world.Files.AddJunction(@"C:\Users\u\AppData\Roaming\Link", @"C:\Windows");
        FindingTarget[] Targets(int thread) =>
        [
            .. Enumerable.Range(0, 1_000).Select(i => (i % 5) switch
            {
                0 => (FindingTarget)world.File($@"C:\Users\u\AppData\Roaming\Discord\cache\{thread}_{i}"),
                1 => world.File($@"C:\Windows\System32\{i}.dll"),
                2 => world.File($@"C:\Users\u\AppData\Roaming\Link\{i}"),
                3 => world.Key($@"HKCU\Software\Vendor{i}"),
                _ => world.Key(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
            }),
        ];

        var sequentialContext = new SafetyContext();
        var expected = Enumerable.Range(0, 8)
            .Select(t => Targets(t).Select(x => Describe(world.Guard.Evaluate(x, sequentialContext))).ToArray())
            .ToArray();
        var actual = await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(
            () => Targets(t).Select(x => Describe(world.Evaluate(x))).ToArray(),
            TestContext.Current.CancellationToken)));

        for (var t = 0; t < 8; t++)
        {
            Assert.Equal(expected[t], actual[t]);
        }

        Assert.Contains(actual[0], d => d.StartsWith("allowed", StringComparison.Ordinal));
        Assert.Contains(actual[0], d => d.Contains(nameof(SafetyReason.ReparsePointInPath), StringComparison.Ordinal));

        static string Describe(SafetyVerdict v) => v.IsAllowed ? $"allowed {v.TargetLink}" : $"{v.Rule} {v.Reason}";
    }

    /// <summary>ISafetyRule contract (review-1 R1-4): an additional rule cannot mark the target as a link.</summary>
    [Fact]
    public void AdditionalRule_CannotSetTargetLink()
    {
        using var world = new GuardWorld(new LinkClaimingRule());

        VerdictAssert.Allowed(world.Evaluate(world.File(@"C:\Users\u\AppData\Roaming\App\x.dat")), TargetLinkKind.None);
    }

    private sealed record UnknownTarget : FindingTarget;

    private sealed class LinkClaimingRule : ISafetyRule
    {
        public SafetyRuleId Id => SafetyRuleId.S05;

        public SafetyVerdict? Check(SafetyCheck check) => SafetyVerdict.Allow(check.Target, TargetLinkKind.ReparsePoint);
    }

    private sealed class RejectPathRule(string path) : ISafetyRule
    {
        public SafetyRuleId Id => SafetyRuleId.S05;

        public SafetyVerdict? Check(SafetyCheck check) =>
            check.Target is FileSystemTarget file && file.Path.Value.Equals(path, StringComparison.OrdinalIgnoreCase)
                ? SafetyVerdict.Reject(SafetyRuleId.S05, SafetyReason.ProtectedFolder, path)
                : null;
    }

    private sealed class ThrowingRule : ISafetyRule
    {
        public SafetyRuleId Id => SafetyRuleId.S09;

        public SafetyVerdict? Check(SafetyCheck check) => throw new InvalidOperationException("Rule failure.");
    }
}
