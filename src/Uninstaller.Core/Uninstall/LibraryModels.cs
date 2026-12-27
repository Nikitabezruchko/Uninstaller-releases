using System.Collections.Immutable;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Uninstall;

/// <summary>F-069 FR-2: the answers to <see cref="LibraryQuestion"/>.</summary>
public enum LibraryAnswer
{
    /// <summary>"Keep the games": the games stay untouched (the conservative answer; also what no answer means).</summary>
    Keep = 0,

    /// <summary>"Choose games to remove…": the choice list follows.</summary>
    Choose,
}

/// <summary>F-069 FR-2: the launcher being removed has installed games — keep them or choose some to remove?</summary>
/// <param name="Count">The number of games offered (S-15 and related records excluded).</param>
/// <param name="KnownBytes">The sum of the known sizes.</param>
/// <param name="SizeIncomplete">At least one size is unknown: the sum is "at least".</param>
public sealed record LibraryQuestion(int Count, long KnownBytes, bool SizeIncomplete)
    : UninstallQuestion<LibraryAnswer>(LibraryAnswer.Keep);

/// <summary>A game of the launcher as it is offered to the user (F-069 FR-3).</summary>
public sealed record LibraryGame(ProgramId Id, string Name, long? SizeBytes);

/// <summary>F-069 FR-3: the list to choose from. Nothing is chosen by default.</summary>
public sealed record GameChoiceRequest(ImmutableArray<LibraryGame> Games);

/// <summary>The outcome of the choice list: back to the question, closed (= keep), or the chosen ids (possibly none).</summary>
public sealed record GameChoice(IReadOnlyList<ProgramId>? Chosen, bool IsBack)
{
    public static GameChoice Back { get; } = new(null, true);

    public static GameChoice Closed { get; } = new(null, false);

    public static GameChoice Of(IReadOnlyList<ProgramId> chosen) => new(chosen, false);
}

/// <summary>
/// F-069 FR-1…FR-3: decides, before any anchor is captured, which programs are removed together with the primary one (additional targets).
/// Never changes anything. An exception or a cancellation means "no additional targets".
/// </summary>
public interface IAdditionalTargetPlanner
{
    /// <summary>The ids offered by the planner and accepted by the user; never anything the planner did not offer.</summary>
    Task<LibraryPlan> PlanAsync(InstalledProgram primary, CatalogSnapshot snapshot, IUninstallInteraction interaction, CancellationToken ct);
}

/// <summary>What the planner decided: the chosen ids and how many games were offered but kept (FR-10).</summary>
public sealed record LibraryPlan(IReadOnlyList<LibraryGame> Chosen, int Offered)
{
    public static LibraryPlan None { get; } = new([], 0);
}

/// <summary>F-069 FR-10: the library part of the outcome.</summary>
/// <param name="Removed">Chosen games whose record is gone after the step.</param>
/// <param name="Kept">Offered games that were not chosen.</param>
/// <param name="NotRemoved">Chosen games that are still installed after the step (FR-7).</param>
/// <param name="GameFindings">Findings of games marked by the user for removal.</param>
public sealed record LibrarySummary(int Removed, int Kept, ImmutableArray<LibraryGame> NotRemoved, int GameFindings);
