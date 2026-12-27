using Uninstaller.App.Tests.Localization;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Tests.Screens.Uninstall;

/// <summary>P-21: the keys built from enum values exist in both languages (F-058 AC-13, F-061 AC-17).</summary>
public sealed class UninstallResourceTests
{
    [Theory]
    [InlineData("src/Uninstaller.App/Localization/Strings.resx")]
    [InlineData("src/Uninstaller.App/Localization/Strings.ru.resx")]
    public void EveryEnumValueShownByTheFlow_HasAText(string file)
    {
        var texts = ResourceParityTests.Load(file);
        var asked = new[]
        {
            NativeOutcome.Unconfirmed, NativeOutcome.PendingReboot, NativeOutcome.UserCancelled, NativeOutcome.Error,
            NativeOutcome.WaitStopped,
        };
        var keys = Keys<StepState>("Flow.State.")
            .Concat(Keys<FindingGroup>("Enum.FindingGroup."))
            .Concat(Keys<ExclusionReason>("Results.Exclusion."))
            .Concat(Keys<Confidence>("Results.Confidence."))
            .Concat(Keys<NativeReason>("Uninstall.Reason."))
            .Concat(Keys<NativeOutcome>("Uninstall.Outcome."))
            .Concat(asked.Select(o => $"Question.{o}"))
            .Concat(new[] { NativeOutcome.Unconfirmed, NativeOutcome.Error, NativeOutcome.WaitStopped }.Select(o => $"Question.Store.{o}"))
            .Append($"Results.Skip.{SkipReasonKind.VolumeNotSupported}");

        var missing = keys.Where(k => !texts.ContainsKey(k)).ToList();
        Assert.Empty(missing);
    }

    private static IEnumerable<string> Keys<T>(string prefix)
        where T : struct, Enum => Enum.GetValues<T>().Select(v => prefix + v);
}
