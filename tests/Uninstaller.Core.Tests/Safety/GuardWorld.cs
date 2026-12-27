using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>
/// A SafetyGuard over FakeSystem.CreateDefault("u") with settings from NSubstitute (design §9). Disposing asserts that nothing
/// was changed: the guard and the normalizer never mutate (S-17).
/// </summary>
internal sealed class GuardWorld : IDisposable
{
    private SafetyGuard? _guard;

    public GuardWorld(params ISafetyRule[] additionalRules)
    {
        AdditionalRules = additionalRules;
        System = FakeSystem.CreateDefault("u");
        Settings = Substitute.For<ISettingsStore>();
        Settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\$UninstallerQuarantine" });
        Normalizer = new PathNormalizer(System.Environment, System.FileSystem);
    }

    public FakeSystem System { get; }

    public FakeFileSystem Files => System.FileSystem;

    public FakeRegistry Registry => System.Registry;

    public FakeSystemEnvironment Environment => System.Environment;

    public ISettingsStore Settings { get; }

    public PathNormalizer Normalizer { get; }

    public ListLogger<SafetyGuard> Logger { get; } = new();

    public IReadOnlyList<ISafetyRule> AdditionalRules { get; }

    public SafetyContext Context { get; } = new();

    /// <summary>Created on first use, so a test can change the world first.</summary>
    public SafetyGuard Guard => _guard ??= new SafetyGuard(
        Normalizer, System.Environment, System.FileSystem, System.Registry, Settings, AdditionalRules, Logger);

    public void SetQuarantine(string current, params string[] previous) =>
        Settings.Current.Returns(new AppSettings { QuarantineFolder = current, PreviousQuarantineFolders = new PathList(previous) });

    public FileSystemTarget File(string path, bool isDirectory = false)
    {
        var result = Normalizer.Normalize(path, PathInputKind.Literal);
        Assert.True(result.IsSuccess, $"'{path}': {result.Reason}");
        return new FileSystemTarget(result.Value, isDirectory);
    }

    public RegistryPath KeyPath(string path, RegistryView view = RegistryView.Registry64)
    {
        var result = Normalizer.NormalizeRegistryKey(path, view, PathInputKind.Literal);
        Assert.True(result.IsSuccess, $"'{path}': {result.Reason}");
        return result.Value;
    }

    public RegistryKeyTarget Key(string path, RegistryView view = RegistryView.Registry64) => new(KeyPath(path, view));

    public RegistryValueTarget Value(string keyPath, string valueName, RegistryView view = RegistryView.Registry64) =>
        new(KeyPath(keyPath, view), valueName);

    public SafetyVerdict Evaluate(FindingTarget target) => Guard.Evaluate(target, Context);

    public SafetyVerdict EvaluatePath(string path, bool isDirectory, PathInputKind kind = PathInputKind.Text) => Guard.EvaluatePath(path, kind, isDirectory, Context);

    public SafetyVerdict Recheck(FindingTarget target) => Guard.Recheck(target, Context);

    public void Dispose() => Assert.True(System.Mutations.IsEmpty, "The guard must never change anything.");
}

/// <summary>Verdict assertions.</summary>
internal static class VerdictAssert
{
    public static void Allowed(SafetyVerdict verdict, TargetLinkKind link = TargetLinkKind.None)
    {
        Assert.True(verdict.IsAllowed, $"Expected allowed, got {verdict.Rule?.ToCode()} {verdict.Reason} ({verdict.Subject}).");
        Assert.Null(verdict.Rule);
        Assert.Equal(SafetyReason.None, verdict.Reason);
        Assert.Equal(link, verdict.TargetLink);
        Assert.NotNull(verdict.Target);
    }

    public static void Rejected(SafetyVerdict verdict, SafetyRuleId rule, SafetyReason reason)
    {
        Assert.False(verdict.IsAllowed, $"Expected {rule.ToCode()} {reason}, got allowed.");
        Assert.Equal((rule, reason), (verdict.Rule!.Value, verdict.Reason));
    }

    public static void Rejected(SafetyVerdict verdict, SafetyRuleId rule)
    {
        Assert.False(verdict.IsAllowed, $"Expected {rule.ToCode()}, got allowed.");
        Assert.Equal(rule, verdict.Rule);
    }
}
