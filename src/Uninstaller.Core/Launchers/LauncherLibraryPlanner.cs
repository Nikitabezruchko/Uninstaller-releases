using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Msi;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.Core.Launchers;

/// <summary>
/// F-069 FR-1…FR-3: when the primary target is a launcher with installed games, asks what to do with them. The games stay unless the user
/// explicitly chooses some. Only ids the planner itself offered can come out (the interaction cannot add a program). Read-only.
/// </summary>
public sealed class LauncherLibraryPlanner(LauncherHub hub, ILogger<LauncherLibraryPlanner> log) : IAdditionalTargetPlanner
{
    private const int MaxBackSteps = 50;

    public async Task<LibraryPlan> PlanAsync(InstalledProgram primary, CatalogSnapshot snapshot, IUninstallInteraction interaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(interaction);
        var games = Candidates(primary, snapshot);
        if (games.IsEmpty)
        {
            return LibraryPlan.None;
        }

        var known = games.Where(g => g.SizeBytes is not null).Sum(g => g.SizeBytes!.Value);
        var question = new LibraryQuestion(games.Length, known, games.Any(g => g.SizeBytes is null));
        for (var step = 0; step < MaxBackSteps; step++)
        {
            // FR-2: closing, Esc and a cancelled token are "keep the games".
            if (await UninstallSession.AskConservativeAsync(interaction, question, ct).ConfigureAwait(false) != LibraryAnswer.Choose)
            {
                return new LibraryPlan([], games.Length);
            }

            GameChoice choice;
            try
            {
                choice = await interaction.ChooseGamesAsync(new GameChoiceRequest(games), ct).ConfigureAwait(false) ?? GameChoice.Closed;
            }
            catch (OperationCanceledException)
            {
                return new LibraryPlan([], games.Length);
            }

            if (choice.IsBack)
            {
                continue;
            }

            var offered = games.ToDictionary(g => g.Id);
            var chosen = new List<LibraryGame>();
            foreach (var id in choice.Chosen ?? [])
            {
                if (id is not null && offered.TryGetValue(id, out var game) && !chosen.Contains(game))
                {
                    chosen.Add(game);
                }
                else
                {
                    log.LogWarning("Library: the choice named {Program}, which was not offered; ignored.", id);
                }
            }

            return new LibraryPlan(chosen, games.Length);
        }

        return new LibraryPlan([], games.Length);
    }

    /// <summary>FR-1, FR-3: games of the launcher of the primary, by the F-068 link; not S-15, not the primary, not its related records.</summary>
    internal ImmutableArray<LibraryGame> Candidates(InstalledProgram primary, CatalogSnapshot snapshot)
    {
        if (!primary.Traits.HasFlag(ProgramTraits.Launcher) || LauncherIdOf(primary) is not { } launcher || hub.Provider(launcher) is null)
        {
            return [];
        }

        var related = RelatedPrograms.Find(primary, snapshot.Programs, p => p.Data.ProductCode is { Length: > 0 } code ? [code] : [], MsiUpgradeCodes.Empty)
            .Select(p => p.Id).ToHashSet();
        return [.. snapshot.Programs
            .Where(p => p.Id != primary.Id
                && !related.Contains(p.Id)
                && p.Data is { LauncherRole: LauncherRole.Game, LauncherGameId: { Length: > 0 } }
                && string.Equals(p.Data.LauncherId, launcher, StringComparison.Ordinal)
                && (p.Traits & (ProgramTraits.NoLeftoverSearch | ProgramTraits.System | ProgramTraits.Hidden)) == 0
                && !p.Data.SystemComponent)
            .OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(p => new LibraryGame(p.Id, p.DisplayName, p.Data.SizeBytes))];
    }

    private static string? LauncherIdOf(InstalledProgram program)
    {
        if (program.Data.LauncherId is { Length: > 0 } id)
        {
            return id;
        }

        return program.Registrations.IsDefault ? null : program.Registrations.Select(d => d.LauncherId).FirstOrDefault(i => !string.IsNullOrEmpty(i));
    }
}
