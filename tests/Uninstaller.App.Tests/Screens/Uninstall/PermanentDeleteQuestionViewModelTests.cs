using Microsoft.Extensions.Logging.Abstractions;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Tests.Screens.Uninstall;

/// <summary>F-055 FR-2 + F-060 FR-1: the question shows the estimates of both answers and says what "permanently" means (SAFETY S-12, О-4/О-7).</summary>
public sealed class PermanentDeleteQuestionViewModelTests
{
    private const long Gb = 1L << 30;
    private readonly ILocalizer _l = ProgramTestData.Localizer(AppLanguage.Ru);

    private PermanentDeleteQuestionViewModel Dialog() => new(
        new PermanentDeleteQuestion(new PermanentDeleteAssessment(2 * Gb, Gb, false),
            new SpaceEstimates(SpaceFigure.Zero, new(2 * Gb, SpaceCompleteness.Exact)),
            new SpaceEstimates(new(Gb, SpaceCompleteness.Exact), new(Gb, SpaceCompleteness.KnownPart))),
        _l, NullLogger.Instance);

    [Fact]
    public void Text_ShowsBothEstimatesBeforeTheAnswer_AndSaysFoldersGoToQuarantine()
    {
        var text = Dialog().Message;

        Assert.Contains("сейчас освободится 0 Б; после очистки карантина " + _l.FormatSize(2 * Gb), text, StringComparison.Ordinal);
        Assert.Contains("сейчас освободится " + _l.FormatSize(Gb) + "; после очистки карантина " + _l.FormatSize(Gb) + " (известная часть)",
            text, StringComparison.Ordinal);
        Assert.Contains("Папки в любом случае уходят в карантин", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DefaultAndEscape_AreQuarantine_PermanentNeedsAnExplicitClick()
    {
        var byDefault = Dialog();
        Assert.False(byDefault.DefaultButton!.IsDanger);
        byDefault.AcceptDefaultCommand.Execute(null);
        Assert.Equal(PermanentDeleteAnswer.Quarantine, (await byDefault.Result)!.Value);

        var closed = Dialog();
        closed.Buttons.Single(b => b.IsCancel).Command.Execute(null);
        Assert.Null(await closed.Result); // the flow turns "no answer" into the conservative answer

        var chosen = Dialog();
        chosen.Buttons.Single(b => b.IsDanger).Command.Execute(null);
        Assert.Equal(PermanentDeleteAnswer.Permanent, (await chosen.Result)!.Value);
    }
}
