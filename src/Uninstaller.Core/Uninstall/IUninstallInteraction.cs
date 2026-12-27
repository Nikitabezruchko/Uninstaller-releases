namespace Uninstaller.Core.Uninstall;

/// <summary>
/// F-054 FR-4 (ARCHITECTURE §2.7): a question of the uninstall workflow. Each question is its own record; its
/// <see cref="Conservative"/> answer is what closing the question without an answer means.
/// </summary>
public abstract record UninstallQuestion<TAnswer>(TAnswer Conservative) where TAnswer : struct, Enum;

/// <summary>F-054 FR-7: the answers to <see cref="UninstallerResultQuestion"/>.</summary>
public enum UninstallerResultAnswer
{
    /// <summary>End the workflow without a leftover search (the conservative answer).</summary>
    Finish = 0,

    /// <summary>Check the uninstall entry again without restarting the uninstaller (F-044 FR-8).</summary>
    RecheckEntry,

    /// <summary>Search for leftovers although the removal is not confirmed.</summary>
    SearchLeftovers,
}

/// <summary>F-054 FR-7: the uninstaller ended with a doubtful outcome — check again, search leftovers or finish?</summary>
public sealed record UninstallerResultQuestion(NativeResult Result)
    : UninstallQuestion<UninstallerResultAnswer>(UninstallerResultAnswer.Finish);

/// <summary>F-054 FR-4: questions in the middle of the workflow. Implemented by the App (F-061) and passed in the request.</summary>
public interface IUninstallInteraction
{
    /// <summary>Closing without an answer → return <c>question.Conservative</c> or throw <see cref="OperationCanceledException"/>
    /// (both mean Conservative). An unknown question type → Conservative.</summary>
    Task<TAnswer> AskAsync<TAnswer>(UninstallQuestion<TAnswer> question, CancellationToken ct) where TAnswer : struct, Enum;

    /// <summary>
    /// F-069 FR-3: the games to remove together with the launcher. <see cref="GameChoice.Back"/> asks the library question again;
    /// <see cref="GameChoice.Closed"/> (the default of an interaction that cannot show a list) keeps the games.
    /// </summary>
    Task<GameChoice> ChooseGamesAsync(GameChoiceRequest request, CancellationToken ct) => Task.FromResult(GameChoice.Closed);
}

/// <summary>F-055 FR-2: the answers to <see cref="PermanentDeleteQuestion"/>.</summary>
public enum PermanentDeleteAnswer
{
    /// <summary>Move to quarantine (the conservative answer; also what no answer means).</summary>
    Quarantine = 0,

    /// <summary>The explicit "delete permanently": no restore for the deleted files.</summary>
    Permanent,
}

/// <summary>F-055 FR-2: the known size of the selected files exceeds the threshold — quarantine or delete permanently?</summary>
/// <param name="Assessment">The known size against the threshold.</param>
/// <param name="Quarantine">F-060 FR-1: the estimates of the answer "quarantine", shown before the answer.</param>
/// <param name="Permanent">F-060 FR-1: the estimates of the answer "permanently" (single files only; folders go to quarantine).</param>
public sealed record PermanentDeleteQuestion(
    Removal.PermanentDeleteAssessment Assessment, Removal.SpaceEstimates Quarantine, Removal.SpaceEstimates Permanent)
    : UninstallQuestion<PermanentDeleteAnswer>(PermanentDeleteAnswer.Quarantine);
