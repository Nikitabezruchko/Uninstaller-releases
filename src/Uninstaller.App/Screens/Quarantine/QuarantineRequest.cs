namespace Uninstaller.App.Screens.Quarantine;

/// <summary>BUG-077-01: from the summary of a removal to the records of that run on the quarantine screen. <paramref name="Erase"/> —
/// ask right away to erase them; otherwise only show them (restoring is there).</summary>
public sealed record QuarantineRequest(IReadOnlyList<Guid> Operations, bool Erase);
