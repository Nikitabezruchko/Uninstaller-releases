using Uninstaller.Core.LostPrograms;
using Uninstaller.Core.Packages;

namespace Uninstaller.Core.Findings;

/// <summary>Default selection of a finding: may the user tick it, and is it ticked initially.</summary>
public readonly record struct SelectionDefault(bool IsSelectable, bool IsSelected);

/// <summary>
/// S-11 — THE single place (F-009 FR-13). <see cref="Finding"/> calls it for itself (children too, FR-14); nobody else decides
/// default selection. First matching rule wins.
/// </summary>
public static class DefaultSelection
{
    public static SelectionDefault Evaluate(bool isSkipped, RemovalTarget owner, FindingGroup group, Confidence confidence, FindingTarget target)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(target);

        // 1. Skipped (S-06 conflict, unsupported volume): not selectable, not selected.
        if (isSkipped)
        {
            return new SelectionDefault(IsSelectable: false, IsSelected: false);
        }

        // 2. An additional removal target ("together with the launcher"): the user ticks it.
        // 3. Game saves: the user ticks them.
        if (owner.IsAdditional || group == FindingGroup.Saves)
        {
            return new SelectionDefault(IsSelectable: true, IsSelected: false);
        }

        // 4. A folder without an entry in Windows (F-093): that it is not needed is only a guess, so the user ticks everything.
        if (owner.Program.Value.StartsWith(LostProgramFinder.SourceId + ":", StringComparison.Ordinal))
        {
            return new SelectionDefault(IsSelectable: true, IsSelected: false);
        }

        // 5. A package (F-091) is named by its id ("python", "curl"): what is found by such a name alone may belong to a copy from elsewhere.
        if (confidence == Confidence.Medium && (owner.Program.Value.StartsWith(ScoopTool.ToolId + ":", StringComparison.Ordinal)
            || owner.Program.Value.StartsWith(ChocolateyTool.ToolId + ":", StringComparison.Ordinal)))
        {
            return new SelectionDefault(IsSelectable: true, IsSelected: false);
        }

        // 6–7. High/Medium — selected; Low (or anything else) — not.
        return new SelectionDefault(IsSelectable: true, IsSelected: confidence is Confidence.High or Confidence.Medium);
    }
}
