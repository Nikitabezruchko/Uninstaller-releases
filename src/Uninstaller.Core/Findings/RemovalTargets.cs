using Uninstaller.Core.Anchors;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Findings;

/// <summary>
/// One program of the removal (ADR-003 p.10) with its frozen anchors (F-027). Created only by <see cref="RemovalTargets"/>, so
/// <see cref="IsAdditional"/> can't be forged.
/// </summary>
public sealed class RemovalTarget
{
    internal RemovalTarget(ProgramAnchors anchors, bool isAdditional)
    {
        Anchors = anchors;
        Program = anchors.Program;
        IsAdditional = isAdditional;
    }

    public ProgramId Program { get; }

    /// <summary>Anchors captured before any uninstaller ran (F-027 FR-10).</summary>
    public ProgramAnchors Anchors { get; }

    public bool IsAdditional { get; }

    public override string ToString() => IsAdditional ? $"{Program} (additional)" : Program.ToString();
}

/// <summary>
/// F-009 FR-12, F-027 FR-1..FR-3: exactly one primary + distinct additionals, each with its anchors (a batch, F-076: its programs are peers
/// of the primary, see <see cref="ForBatch"/>). Immutable (no operation adds,
/// removes or replaces a target). F-027 dedupes BEFORE calling (its FR-2): a duplicate here is a programming error.
/// </summary>
public sealed class RemovalTargets
{
    private readonly RemovalTarget[] _all;

    /// <exception cref="ArgumentNullException">A null argument or a null additional.</exception>
    /// <exception cref="ArgumentException">An additional equals the primary, or a duplicate among additionals (ProgramId equality).</exception>
    public RemovalTargets(ProgramAnchors primary, IEnumerable<ProgramAnchors> additional)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(additional);

        var all = new List<RemovalTarget> { new(primary, isAdditional: false) };
        var seen = new HashSet<ProgramId> { primary.Program };
        foreach (var anchors in additional)
        {
            if (anchors is null)
            {
                throw new ArgumentNullException(nameof(additional), "An additional target is null.");
            }

            if (!seen.Add(anchors.Program))
            {
                throw new ArgumentException($"The program '{anchors.Program}' is already in the removal targets.", nameof(additional));
            }

            all.Add(new RemovalTarget(anchors, isAdditional: true));
        }

        _all = [.. all];
        Primary = _all[0];
        All = Array.AsReadOnly(_all);
        Additional = Array.AsReadOnly(_all[1..]);
    }

    private RemovalTargets(RemovalTarget[] all)
    {
        _all = all;
        Primary = _all[0];
        All = Array.AsReadOnly(_all);
        Additional = Array.AsReadOnly(Array.FindAll(_all, t => t.IsAdditional));
    }

    /// <summary>
    /// F-076: the common search of a batch. The programs the user chose are equal: none is "additional", so each gets the ordinary default
    /// selection (S-11). The games of a launcher stay additional. The captured anchors are reused; a program met twice is taken once.
    /// </summary>
    /// <exception cref="ArgumentException">No programs.</exception>
    internal static RemovalTargets ForBatch(IReadOnlyList<RemovalTargets> programs)
    {
        ArgumentNullException.ThrowIfNull(programs);
        if (programs.Count == 0)
        {
            throw new ArgumentException("A batch search needs at least one program.", nameof(programs));
        }

        var seen = new HashSet<ProgramId>();
        var all = programs.Select(p => p.Primary).Where(t => seen.Add(t.Program)).Select(t => new RemovalTarget(t.Anchors, isAdditional: false)).ToList();
        all.AddRange(programs.SelectMany(p => p.Additional).Where(t => seen.Add(t.Program)).Select(t => new RemovalTarget(t.Anchors, isAdditional: true)));
        return new RemovalTargets([.. all]);
    }

    /// <summary>F-057: the same captured anchors, the primary marked as removed after a refused uninstaller.</summary>
    internal RemovalTargets WithUnusableUninstaller(string? chromiumFolder) =>
        new(Primary.Anchors.WithUnusableUninstaller(chromiumFolder), Additional.Select(t => t.Anchors));

    /// <summary>Targets with <see cref="ProgramAnchors.Minimal"/> anchors (model tests, callers without anchors).</summary>
    /// <exception cref="ArgumentNullException">A null argument or a null additional id.</exception>
    /// <exception cref="ArgumentException">An additional equals the primary, or a duplicate among additionals (ProgramId equality).</exception>
    internal RemovalTargets(ProgramId primary, IEnumerable<ProgramId> additional)
        : this(
            ProgramAnchors.Minimal(primary ?? throw new ArgumentNullException(nameof(primary))),
            (additional ?? throw new ArgumentNullException(nameof(additional))).Select(id =>
                ProgramAnchors.Minimal(id ?? throw new ArgumentNullException(nameof(additional), "An additional program id is null."))).ToList())
    {
    }

    public RemovalTarget Primary { get; }

    public IReadOnlyList<RemovalTarget> Additional { get; }

    /// <summary>Primary first, then the peers of a batch, then the additionals.</summary>
    public IReadOnlyList<RemovalTarget> All { get; }

    /// <summary>REFERENCE membership: a target of another set with the same id is not a member.</summary>
    public bool Contains(RemovalTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Array.IndexOf(_all, target) >= 0;
    }

    public RemovalTarget? Find(ProgramId program)
    {
        ArgumentNullException.ThrowIfNull(program);
        foreach (var target in _all)
        {
            if (target.Program.Equals(program))
            {
                return target;
            }
        }

        return null;
    }

    /// <summary>Position in <see cref="All"/> (primary = 0), or -1 for a target of another set.</summary>
    internal int IndexOf(RemovalTarget target) => Array.IndexOf(_all, target);
}
