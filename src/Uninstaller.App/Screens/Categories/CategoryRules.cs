using System.Collections.Immutable;
using Uninstaller.Core.Launchers.Steam;
using Uninstaller.Core.Programs;

namespace Uninstaller.App.Screens.Categories;

/// <summary>What the rules need besides the program: the "show system components" setting and the ids of the new programs.</summary>
public readonly record struct CategoryContext(bool ShowSystem, IReadOnlySet<ProgramId>? NewPrograms = null);

/// <summary>F-023 FR-2: category membership. Pure; display only — nothing here affects what a removal may touch (S-15).</summary>
public static class CategoryRules
{
    public const long LargeBytes = 5L << 30;
    public static readonly int CategoryCount = Enum.GetValues<ProgramCategory>().Length;

    public static bool Matches(InstalledProgram program, ProgramCategory category, in CategoryContext context)
    {
        ArgumentNullException.ThrowIfNull(program);
        var traits = program.Traits;
        if (IsNothingToShow(program))
        {
            return false;
        }

        switch (category)
        {
            case ProgramCategory.Hidden:
                return (traits & ProgramTraits.Hidden) != 0;
            case ProgramCategory.System:
                return (traits & ProgramTraits.System) != 0 && (traits & ProgramTraits.Hidden) == 0;
        }

        if (!IsInAll(traits, context.ShowSystem))
        {
            return false;
        }

        var data = program.Data;
        return category switch
        {
            ProgramCategory.All => true,
            ProgramCategory.Apps => IsApplication(program),
            ProgramCategory.New => context.NewPrograms?.Contains(program.Id) == true,
            ProgramCategory.Large => data.SizeState != SizeState.Calculating && data.SizeBytes is { } size && size >= LargeBytes,
            ProgramCategory.Games => IsGame(program),
            ProgramCategory.Store => data.InstallerType == InstallerType.Store || program.SourceId == "store",
            ProgramCategory.Broken => (traits & ProgramTraits.Broken) != 0,
            _ => false,
        };
    }

    /// <summary>One pass over the programs: the counters of all categories, indexed by <see cref="ProgramCategory"/>.</summary>
    public static int[] Count(ImmutableArray<InstalledProgram> programs, in CategoryContext context)
    {
        var counts = new int[CategoryCount];
        foreach (var program in programs)
        {
            if (IsNothingToShow(program))
            {
                continue;
            }

            var traits = program.Traits;
            var hidden = (traits & ProgramTraits.Hidden) != 0;
            if (hidden)
            {
                counts[(int)ProgramCategory.Hidden]++;
            }
            else if ((traits & ProgramTraits.System) != 0)
            {
                counts[(int)ProgramCategory.System]++;
            }

            if (!IsInAll(traits, context.ShowSystem))
            {
                continue;
            }

            counts[(int)ProgramCategory.All]++;
            if (IsApplication(program))
            {
                counts[(int)ProgramCategory.Apps]++;
            }

            if (context.NewPrograms?.Contains(program.Id) == true)
            {
                counts[(int)ProgramCategory.New]++;
            }

            var data = program.Data;
            if (data.SizeState != SizeState.Calculating && data.SizeBytes is { } size && size >= LargeBytes)
            {
                counts[(int)ProgramCategory.Large]++;
            }

            if (IsGame(program))
            {
                counts[(int)ProgramCategory.Games]++;
            }

            if (data.InstallerType == InstallerType.Store || program.SourceId == "store")
            {
                counts[(int)ProgramCategory.Store]++;
            }

            if ((traits & ProgramTraits.Broken) != 0)
            {
                counts[(int)ProgramCategory.Broken]++;
            }
        }

        return counts;
    }

    /// <summary>A game the launcher only remembers: it is not on the disk and Windows has no entry for it, so there is nothing to
    /// show or remove. A dead Windows entry of a game comes from the registry source and stays visible.</summary>
    private static bool IsLauncherMemory(InstalledProgram program) =>
        (program.Traits & ProgramTraits.Broken) != 0 && program.SourceId.StartsWith("launcher:", StringComparison.Ordinal)
        && program.Data.LauncherRole is LauncherRole.Game or LauncherRole.Application;

    private static bool IsNothingToShow(InstalledProgram program) => IsLauncherMemory(program) || IsEmptySteamEntry(program.Data);

    /// <summary>A "Steam App N" entry Steam left in the registry with nothing in it: no folder, size or command to remove with.</summary>
    private static bool IsEmptySteamEntry(ProgramData data) =>
        data is { LauncherId: "steam", LauncherRole: LauncherRole.Game, InstallLocation: null, SizeBytes: null, UninstallString: null };

    /// <summary>Of the programs in "All": not a game, system, hidden or broken one, and not a driver or a runtime (P-78).</summary>
    private static bool IsApplication(InstalledProgram program) =>
        (program.Traits & (ProgramTraits.System | ProgramTraits.Hidden | ProgramTraits.Broken | ProgramTraits.AntiCheat)) == 0
        && !IsGame(program)
        && program.Data.LauncherRole != LauncherRole.Game
        && !ComponentRules.IsComponent(program);

    /// <summary>The Game trait, or the Uninstall entry a game store wrote for what it installed. The second is for the list only: it gives
    /// no trait, so neither the leftover search nor the removal changes. Unreal Engine of the Epic store is a tool.</summary>
    private static bool IsGame(InstalledProgram program)
    {
        if ((program.Traits & ProgramTraits.Game) != 0)
        {
            return true;
        }

        var data = program.Data;
        if (data.LauncherRole != LauncherRole.None || data.KeyName is not { } key || data.UninstallString?.Value is not { } command)
        {
            return false;
        }

        const string steamKey = "Steam App ";
        return key.StartsWith(steamKey, StringComparison.OrdinalIgnoreCase)
            ? !SteamProvider.IsServiceApp(key[steamKey.Length..]) && command.Contains("steam://uninstall/", StringComparison.OrdinalIgnoreCase)
            : key.StartsWith("EpicGames-", StringComparison.OrdinalIgnoreCase) && !key.StartsWith("EpicGames-UE_", StringComparison.OrdinalIgnoreCase)
                && command.Contains("com.epicgames.launcher://apps/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInAll(ProgramTraits traits, bool showSystem) =>
        (traits & ProgramTraits.Hidden) == 0 && (showSystem || (traits & ProgramTraits.System) == 0);
}
