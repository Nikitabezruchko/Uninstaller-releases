using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Uninstall;

/// <summary>F-076 FR-2: why a program cannot get a check mark.</summary>
public enum BatchRefusal
{
    /// <summary>S-15: a system component, a Windows update, a runtime or a driver.</summary>
    SystemComponent,

    /// <summary>A scenario of F-054 is already running.</summary>
    Busy,

    /// <summary>The limit of the batch is reached.</summary>
    LimitReached,
}

/// <summary>
/// F-076 FR-1, FR-2: the programs checked in the list. Pure logic of the multi-select mode; the list's single selection (F-022 FR-9)
/// is not touched. Programs are identified by <see cref="ProgramId"/>.
/// </summary>
public sealed class BatchSelection
{
    public const int DefaultLimit = 20;

    private readonly Dictionary<ProgramId, InstalledProgram> _selected = [];

    public BatchSelection(int limit = DefaultLimit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        Limit = limit;
    }

    public int Limit { get; }

    public int Count => _selected.Count;

    public IReadOnlyCollection<InstalledProgram> Selected => _selected.Values;

    public bool Contains(ProgramId id) => _selected.ContainsKey(id);

    /// <summary>The reason the program cannot be added; null if it can. An already checked program has no refusal.</summary>
    public BatchRefusal? CanAdd(InstalledProgram program, bool busy)
    {
        ArgumentNullException.ThrowIfNull(program);
        if ((program.Traits & ProgramTraits.NoLeftoverSearch) != 0)
        {
            return BatchRefusal.SystemComponent;
        }

        if (busy)
        {
            return BatchRefusal.Busy;
        }

        return !_selected.ContainsKey(program.Id) && _selected.Count >= Limit ? BatchRefusal.LimitReached : null;
    }

    /// <summary>Adds the program; the refusal if it cannot be added (nothing changes then).</summary>
    public BatchRefusal? TryAdd(InstalledProgram program, bool busy)
    {
        if (CanAdd(program, busy) is { } refusal)
        {
            return refusal;
        }

        _selected[program.Id] = program;
        return null;
    }

    public bool Remove(ProgramId id) => _selected.Remove(id);

    public void Clear() => _selected.Clear();

    /// <summary>FR-1 Ctrl+A: only the visible rows, in their order; whatever cannot be added is left out; the limit stops the rest.</summary>
    /// <returns>How many programs were added.</returns>
    public int SelectVisible(IEnumerable<InstalledProgram> visible, bool busy)
    {
        ArgumentNullException.ThrowIfNull(visible);
        var added = 0;
        foreach (var program in visible)
        {
            if (_selected.ContainsKey(program.Id))
            {
                continue;
            }

            if (TryAdd(program, busy) is null)
            {
                added++;
            }
            else if (_selected.Count >= Limit)
            {
                break;
            }
        }

        return added;
    }

    /// <summary>FR-4: the queue in the order of the list at the moment of the confirmation (checked programs missing from it are dropped).</summary>
    public IReadOnlyList<InstalledProgram> BuildQueue(IEnumerable<InstalledProgram> listOrder)
    {
        ArgumentNullException.ThrowIfNull(listOrder);
        return [.. listOrder.Where(p => _selected.ContainsKey(p.Id)).DistinctBy(p => p.Id)];
    }
}
