using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// F-071: saves of the removed GAMES (targets with <see cref="ProgramTraits.Game"/>, additional ones too; others — nothing, FR-1).
/// FR-2: <c>Documents\My Games\X</c>, <c>Saved Games\X</c> (first level) and <c>LocalLow\X</c> / <c>LocalLow\Studio\X</c>; the group
/// is <see cref="FindingGroup.Saves"/> (ticked by the common rules of S-11, P-100). FR-5: a folder named after the game in
/// Roaming / Local / ProgramData that holds a save marker also goes to Saves — the same target found by F-029 is merged into one
/// finding (F-028 FR-7). Only PROPOSES (the guard and S-06 decide); never enters a reparse point nor a root of a foreign program.
/// P-100: a company folder of <c>LocalLow</c> named by the <c>app.info</c> of a removed Unity game (<see cref="UnityStudios"/>) is a
/// studio folder whatever its name shares with the game; only the game's own product folder in it is proposed.
/// Read-only. Stateless, thread-safe.
/// </summary>
public sealed class GameSaveLeftoverProvider(
    ISystemEnvironment environment,
    IFileSystem fileSystem,
    PathNormalizer normalizer,
    ILogger<GameSaveLeftoverProvider> log) : IFindingProvider
{
    private static readonly string[] MarkerFolders = ["Saved", "SaveGames", "Saves", "Savegames", "Save"];

    private enum Mode
    {
        /// <summary>A folder of saves by itself (FR-2).</summary>
        Location,

        /// <summary>A shared data folder: Saves only when it holds a save marker (FR-5).</summary>
        Marker,
    }

    private sealed record Place(NormalizedPath Path, Mode Mode, bool Publishers);

    public string Id => "saves";

    public IReadOnlyList<FindingGroup> Groups { get; } = [FindingGroup.Saves];

    public Task<IReadOnlyList<Candidate>> ScanAsync(ScanContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.Run(() => Scan(context, ct), ct);
    }

    private IReadOnlyList<Candidate> Scan(ScanContext context, CancellationToken ct)
    {
        var games = context.ScannedTargets.Where(t => t.Anchors.Traits.HasFlag(ProgramTraits.Game)).ToList();
        if (games.Count == 0 || context.Index is not { } index)
        {
            return [];
        }

        var places = Places();
        var oneDrive = OneDriveRoots();
        var folders = new SubfolderListing(fileSystem, normalizer, index, log, "saves");
        var partial = new PartialNameRule(index);
        var result = new List<Candidate>();
        var studios = UnityStudios.Read(context, index);
        var low = Known(KnownFolder.LocalAppDataLow);
        foreach (var place in places)
        {
            ct.ThrowIfCancellationRequested();
            var proven = low is not null && place.Path.Equals(low) ? studios : [];
            foreach (var game in games)
            {
                ScanPlace(place, game, proven, oneDrive, folders, partial, result, ct);
            }

            AddProven(place, proven, oneDrive, folders, partial, result, ct);
        }

        // The one check of the path against what the programs that stay declare (first and second level, proven or not).
        var staying = context.Targets.All.Except(context.ScannedTargets);
        return new UnityClaims(index, staying, environment, fileSystem, normalizer, log, ct).Apply(result);
    }

    private void ScanPlace(
        Place place,
        RemovalTarget game,
        IReadOnlyList<(RemovalTarget Game, UnityDeclaration Declaration)> studios,
        IReadOnlyList<NormalizedPath> oneDrive,
        SubfolderListing folders,
        PartialNameRule partial,
        List<Candidate> result,
        CancellationToken ct)
    {
        var profile = game.Anchors.Name;

        // S-10: a folder found by a part of the name may hold the saves of another game of the studio.
        bool Shared(NormalizedPath folder, FileSystemEntry item, NameAssessment by) => MayBeShared(game, folder, item, by, folders, partial);
        foreach (var (entry, path) in folders.Of(place.Path) ?? [])
        {
            ct.ThrowIfCancellationRequested();
            if (profile.Assess(entry.Name, NameSubject.Directory, isStandardLocation: true) is not { } found
                || UnityStudios.IsStudioByWords(studios, entry.Name, found) // see AddProven
                || Shared(path, entry, found))
            {
                continue;
            }

            if (found.Match.Kind != NameMatchKind.ExactPublisherName)
            {
                Add(place.Mode, game, path, entry, entry.Name, found.Match.SingleWordVariantOnly ? found with { Confidence = Confidence.Low } : found, oneDrive, result, ct);
                continue;
            }

            // A studio folder is never a candidate itself (FR-2); its games are the second level, never through a link.
            if (!place.Publishers || entry.IsReparsePoint)
            {
                continue;
            }

            foreach (var (child, childPath) in folders.Of(path) ?? [])
            {
                ct.ThrowIfCancellationRequested();
                if (profile.Assess(child.Name, NameSubject.Directory, isStandardLocation: true) is { } childFound
                    && childFound.Match.Kind != NameMatchKind.ExactPublisherName && !Shared(childPath, child, childFound))
                {
                    // FR-3: the studio must be a not common publisher of the target, otherwise Low at most (S-07).
                    var level = profile.IsCommonPublisher || childFound.Match.SingleWordVariantOnly ? childFound with { Confidence = Confidence.Low } : childFound;
                    Add(place.Mode, game, childPath, child, child.Name, level, oneDrive, result, ct);
                }
            }
        }
    }

    private static bool MayBeShared(
        RemovalTarget game, NormalizedPath folder, FileSystemEntry item, NameAssessment by, SubfolderListing folders, PartialNameRule partial) =>
        partial.MayBeShared(game, by, item.Name, folder, () => item.IsReparsePoint ? null : folders.Of(folder)?.Select(f => f.Entry.Name));

    /// <summary>P-100: <c>Company\Product</c> of the game itself. The product must also carry the game's name, so a tampered
    /// <c>app.info</c> cannot point at another game's folder; S-06 judges the folder as any other.</summary>
    private void AddProven(
        Place place,
        IReadOnlyList<(RemovalTarget Game, UnityDeclaration Declaration)> studios,
        IReadOnlyList<NormalizedPath> oneDrive,
        SubfolderListing folders,
        PartialNameRule partial,
        List<Candidate> result,
        CancellationToken ct)
    {
        foreach (var (game, declaration) in studios)
        {
            ct.ThrowIfCancellationRequested();
            var (studio, studioPath) = (folders.Of(place.Path) ?? [])
                .FirstOrDefault(f => f.Entry.Name.Equals(declaration.Company, StringComparison.OrdinalIgnoreCase));
            if (studio is null || studio.IsReparsePoint)
            {
                continue;
            }

            var (entry, path) = (folders.Of(studioPath) ?? [])
                .FirstOrDefault(f => f.Entry.Name.Equals(declaration.Product, StringComparison.OrdinalIgnoreCase));
            if (entry is null
                || game.Anchors.Name.Assess(entry.Name, NameSubject.Directory, isStandardLocation: true) is not { } found
                || found.Match.Kind == NameMatchKind.ExactPublisherName
                || MayBeShared(game, path, entry, found, folders, partial))
            {
                continue;
            }

            // The exact name plus the game's own file: certain enough to be ticked, never High (S-06 keeps every conflict). A part of
            // the name stays Low (S-07): "SUPERHOT VR" may be another game.
            var level = found.Match.Kind == NameMatchKind.ExactProgramName ? found with { Confidence = Confidence.Medium }
                : found.Match.SingleWordVariantOnly || found.Match.Kind == NameMatchKind.Token ? found with { Confidence = Confidence.Low } : found;
            Add(place.Mode, game, path, entry, entry.Name, level, oneDrive, result, ct);
        }
    }

    private void Add(
        Mode mode,
        RemovalTarget game,
        NormalizedPath path,
        FileSystemEntry entry,
        string name,
        NameAssessment found,
        IReadOnlyList<NormalizedPath> oneDrive,
        List<Candidate> result,
        CancellationToken ct)
    {
        if (mode == Mode.Marker && (entry.IsReparsePoint || !HasSaveMarker(path, ct)))
        {
            return; // FR-5: no marker — the folder stays a plain F-029 finding in "Files" (accepted residual risk)
        }

        var nameData = found.EvidenceKind == EvidenceKind.NameToken
            ? new KeyValuePair<string, string>(EvidenceDataKeys.Tokens, string.Join(';', found.Match.MatchedTokens))
            : new KeyValuePair<string, string>(EvidenceDataKeys.Name, name);
        var byName = new Evidence(found.EvidenceKind, found.Confidence, game.Program, path.Value, [nameData], coversContents: true);

        var data = new List<KeyValuePair<string, string>> { new(EvidenceDataKeys.Root, path.Value) };
        if (oneDrive.Any(path.IsDescendantOf))
        {
            data.Add(new(EvidenceDataKeys.OneDrive, "1"));
        }

        var proof = new Evidence(
            mode == Mode.Location ? EvidenceKind.SaveGameLocation : EvidenceKind.SavesContainer,
            Confidence.Low, game.Program, path.Value, data, coversContents: true);
        result.Add(new Candidate(new FileSystemTarget(path, IsDirectory: true), FindingGroup.Saves, [byName, proof]));
    }

    /// <summary>FR-5: a save folder or a *.sav / *.save file at depth 1 or 2 (links are not entered). A listing error — no marker.</summary>
    private bool HasSaveMarker(NormalizedPath folder, CancellationToken ct)
    {
        try
        {
            var subfolders = new List<string>();
            foreach (var entry in fileSystem.EnumerateDirectory(folder.Value))
            {
                ct.ThrowIfCancellationRequested();
                if (IsMarker(entry))
                {
                    return true;
                }

                if (entry.IsDirectory && !entry.IsReparsePoint)
                {
                    subfolders.Add(entry.Path);
                }
            }

            foreach (var subfolder in subfolders)
            {
                foreach (var entry in fileSystem.EnumerateDirectory(subfolder))
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsMarker(entry))
                    {
                        return true;
                    }
                }
            }
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (saves): {Folder} cannot be listed ({Kind}); no marker.", folder, e.Kind);
        }

        return false;
    }

    private static bool IsMarker(FileSystemEntry entry) => entry.IsDirectory
        ? MarkerFolders.Contains(entry.Name, StringComparer.OrdinalIgnoreCase)
        : entry.Name.EndsWith(".sav", StringComparison.OrdinalIgnoreCase) || entry.Name.EndsWith(".save", StringComparison.OrdinalIgnoreCase);

    /// <summary>FR-2 / FR-5 places of the CURRENT user (S-02); an unknown known folder is skipped and logged.</summary>
    private List<Place> Places()
    {
        var places = new List<Place>();
        void Add(NormalizedPath? path, Mode mode, bool publishers)
        {
            if (path is { } p && !places.Any(x => x.Path.Equals(p) && x.Mode == mode))
            {
                places.Add(new Place(p, mode, publishers));
            }
        }

        Add(Known(KnownFolder.Documents, "My Games"), Mode.Location, publishers: false);
        Add(Known(KnownFolder.SavedGames), Mode.Location, publishers: false);
        Add(Known(KnownFolder.LocalAppDataLow), Mode.Location, publishers: true);
        Add(Known(KnownFolder.RoamingAppData), Mode.Marker, publishers: true);
        Add(Known(KnownFolder.LocalAppData), Mode.Marker, publishers: true);
        Add(Known(KnownFolder.ProgramData), Mode.Marker, publishers: true);
        return places;
    }

    private List<NormalizedPath> OneDriveRoots()
    {
        var roots = new List<NormalizedPath>();
        string?[] raw =
        [
            environment.GetKnownFolder(KnownFolder.OneDrive),
            Variable("OneDrive"),
            Variable("OneDriveConsumer"),
            Variable("OneDriveCommercial"),
        ];
        foreach (var value in raw)
        {
            if (!string.IsNullOrWhiteSpace(value) && normalizer.Normalize(value.TrimEnd('\\'), PathInputKind.Literal) is { IsSuccess: true } ok
                && !roots.Contains(ok.Value))
            {
                roots.Add(ok.Value);
            }
        }

        return roots;
    }

    private string? Variable(string name)
    {
        var token = $"%{name}%";
        var value = environment.ExpandEnvironmentVariables(token);
        return value == token ? null : value;
    }

    private NormalizedPath? Known(KnownFolder folder, string? relative = null)
    {
        if (environment.GetKnownFolder(folder) is not { } path)
        {
            log.LogInformation("Leftovers (saves): known folder {Folder} is unknown; it is not searched.", folder);
            return null;
        }

        var raw = relative is null ? path : $@"{path.TrimEnd('\\')}\{relative}";
        var result = normalizer.Normalize(raw, PathInputKind.Literal);
        if (!result.IsSuccess)
        {
            log.LogInformation("Leftovers (saves): '{Path}' is not a path ({Reason}); it is not searched.", raw, result.Reason);
        }

        return result.Value;
    }
}
