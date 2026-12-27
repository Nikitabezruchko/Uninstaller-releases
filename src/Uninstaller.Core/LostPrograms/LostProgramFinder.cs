using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.Core.LostPrograms;

/// <summary>A folder of a program that Windows has no entry of.</summary>
public sealed record LostProgram(string Name, string Folder, long SizeBytes, DateTimeOffset ChangedUtc);

/// <param name="SharedFoldersSkipped">Another user of the computer is signed out: a program may be theirs, so Program Files was not searched.</param>
public sealed record LostSearch(IReadOnlyList<LostProgram> Programs, bool SharedFoldersSkipped);

/// <summary>
/// F-093: folders in the standard program folders that hold what an installer left (its uninstaller), while no installed program owns them.
/// On demand and NOT a source of the catalog: there the folder of a program that was just removed would become a foreign root and hide its own
/// leftovers. Any doubt excludes the folder. Read-only; what is removed the user marks in the ordinary list of leftovers, nothing is marked at first.
/// </summary>
public sealed partial class LostProgramFinder(
    ICatalogRefresh catalog,
    IAnchorService anchors,
    ISafetyGuard guard,
    PathNormalizer normalizer,
    IFileSystem files,
    ISystemEnvironment environment,
    IRegistry registry,
    IUserRegistries users,
    IServiceManager services,
    ITaskScheduler tasks,
    IProcessManager processes,
    IFileSignatureReader signatures,
    TimeProvider time,
    ILogger<LostProgramFinder> log)
{
    public const string SourceId = "lost";
    private const int MaxSignatures = 40;
    private const int MinRelatedName = 4;

    /// <summary>Words of a signer that name nobody. A missing one only hides a folder.</summary>
    private static readonly HashSet<string> LegalForms = new(StringComparer.OrdinalIgnoreCase)
    {
        "inc", "ltd", "llc", "gmbh", "corp", "corporation", "limited", "company", "the", "usa", "and", "software",
    };

    /// <summary>A folder this fresh may belong to an installer that is still running.</summary>
    private static readonly TimeSpan MinAge = TimeSpan.FromDays(1);

    /// <summary>Folders of Windows, of shared parts and of vendors whose drivers live there.</summary>
    [GeneratedRegex(@"^(windows|microsoft|common files|internet explorer|dotnet|msbuild|reference assemblies|uninstall information|package cache|packagemanagement"
        + @"|modifiablewindowsapps|installshield|nvidia|amd|ati |intel|realtek|git$|java$|python|nodejs)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Reserved();

    /// <summary>What Inno Setup, NSIS, InstallShield and Wise leave next to a program. An exe alone proves nothing: it may be a portable copy.</summary>
    [GeneratedRegex(@"^(unins\d{3}\.(exe|dat)|uninst(all(er)?)?\.(exe|dat|ini)|unwise(32)?\.exe)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UninstallerFile();

    /// <param name="Neighbours">The folders of all roots.</param>
    private sealed record World(CatalogSnapshot Snapshot, ForeignInstallIndex Index, SafetyContext Context, Usage Usage,
        IReadOnlyList<string> Searched, IReadOnlyList<FileSystemEntry> Neighbours);

    /// <summary>The candidates by name. A catalog that is not fully loaded is an exception: an unknown program could own a folder.</summary>
    public Task<LostSearch> FindAsync(CancellationToken ct) => Task.Run(
        async () =>
        {
            var world = await LookAsync(await catalog.RefreshAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            var result = new List<LostProgram>();
            foreach (var folder in world.Neighbours)
            {
                ct.ThrowIfCancellationRequested();
                if (IsSearched(folder.Path, world) && Check(folder, world, ct) is { } lost)
                {
                    result.Add(lost);
                }
            }

            return new LostSearch([.. result.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)], !world.Usage.AllUsersKnown);
        },
        ct);

    /// <summary>Checks the folder again on a fresh catalog. The request searches its leftovers; null — it is no longer a lost program.</summary>
    public Task<UninstallRequest?> PrepareAsync(LostProgram lost, IUninstallInteraction interaction, IProgress<WorkflowEvent>? events, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lost);
        return Task.Run(
            async () =>
            {
                var world = await LookAsync(await catalog.RefreshAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                if (Again(lost, world, ct) is not { } current)
                {
                    log.LogWarning("Lost programs: {Folder} is not one any more; nothing is searched.", lost.Folder);
                    return null;
                }

                var program = ProgramOf(current);
                var with = world.Snapshot with { Programs = [.. world.Snapshot.Programs.Append(program).OrderBy(p => p.Id.Value, StringComparer.Ordinal)] };
                var targets = await anchors.CaptureTargetsAsync(with, program.Id, [], ct).ConfigureAwait(false);
                return targets.Primary.Anchors.Roots.IsEmpty
                    ? null
                    : new UninstallRequest(program, world.Snapshot, interaction, events)
                    {
                        Leftovers = targets,
                        StillLost = async (fresh, token) => Again(current, await LookAsync(fresh, token).ConfigureAwait(false), token) is not null,
                    };
            },
            ct);
    }

    private LostProgram? Again(LostProgram lost, World world, CancellationToken ct) =>
        IsSearched(lost.Folder, world) && files.GetEntry(lost.Folder) is { } entry ? Check(entry, world, ct) : null;

    private static bool IsSearched(string folder, World world) =>
        world.Searched.Any(r => r.Equals(Path.GetDirectoryName(folder), StringComparison.OrdinalIgnoreCase));

    /// <summary>The folder as a program. The publisher is unknown, so nothing is searched by it.</summary>
    public static InstalledProgram ProgramOf(LostProgram lost)
    {
        ArgumentNullException.ThrowIfNull(lost);
        var data = new ProgramData { DisplayName = lost.Name, InstallLocation = new RegText(lost.Folder, false), SizeBytes = lost.SizeBytes };
        return new InstalledProgram(new ProgramId($"{SourceId}:{lost.Folder}"), lost.Name, SourceId, data, [], ProgramTraits.None, InstallPathState.Present);
    }

    private List<string> Roots()
    {
        var local = environment.GetKnownFolder(KnownFolder.LocalAppData);
        return
        [
            .. new[]
                {
                    environment.GetKnownFolder(KnownFolder.ProgramFiles), environment.GetKnownFolder(KnownFolder.ProgramFilesX86),
                    local is null ? null : local + @"\Programs",
                }
                .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Where(r => files.GetEntry(r) is { IsDirectory: true, IsReparsePoint: false }),
        ];
    }

    private async Task<World> LookAsync(CatalogSnapshot snapshot, CancellationToken ct)
    {
        var index = await anchors.BuildForeignOnlyIndexAsync(snapshot, ct).ConfigureAwait(false);
        var roots = Roots();
        var usage = await new UsageTraces(normalizer, files, environment, registry, users, services, tasks, processes, log).CollectAsync(roots, ct).ConfigureAwait(false);
        var own = environment.GetKnownFolder(KnownFolder.LocalAppData) + @"\";
        return new World(snapshot, index, new SafetyContext { Index = index }, usage,
            usage.AllUsersKnown ? roots : [.. roots.Where(r => r.StartsWith(own, StringComparison.OrdinalIgnoreCase))], [.. roots.SelectMany(files.EnumerateDirectory)]);
    }

    private LostProgram? Check(FileSystemEntry folder, World world, CancellationToken ct)
    {
        try
        {
            if (!folder.IsDirectory || folder.IsReparsePoint || (folder.Attributes & (FileAttributes.System | FileAttributes.Hidden)) != 0
                || Reserved().IsMatch(folder.Name) || SharedFolderNames.Contains(folder.Name)
                || time.GetUtcNow() - folder.CreationTimeUtc < MinAge || time.GetUtcNow() - folder.LastWriteTimeUtc < MinAge
                || normalizer.Normalize(folder.Path, PathInputKind.Literal) is not { IsSuccess: true, Value: { } path }
                || IsOwned(path, folder.Name, world)
                || world.Usage.Contains(folder.Path)
                || world.Neighbours.Any(n => IsRelative(folder, n) && (world.Usage.Contains(n.Path) || HasOwner(n, world))))
            {
                return null;
            }

            var top = files.EnumerateDirectory(folder.Path);
            var near = top.Where(e => e is { IsDirectory: true, IsReparsePoint: false }).SelectMany(d => files.EnumerateDirectory(d.Path)).Concat(top)
                .Where(e => e is { IsDirectory: false, IsReparsePoint: false }).ToList();
            var programs = near.Where(f => f.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
            if (!near.Any(f => UninstallerFile().IsMatch(f.Name)) || programs.Count > MaxSignatures
                || programs.Select(f => signatures.SignerOf(f.Path)).OfType<string>().Distinct().Any(signer => IsKnownSigner(signer, world))
                || !guard.Evaluate(new FileSystemTarget(path, IsDirectory: true), world.Context).IsAllowed)
            {
                return null;
            }

            long size = 0;
            foreach (var entry in files.EnumerateRecursive(folder.Path))
            {
                ct.ThrowIfCancellationRequested();
                if (entry.ContentError is not null || (!entry.IsDirectory && world.Usage.UnknownProcesses.Contains(Path.GetFileNameWithoutExtension(entry.Name))
                    && entry.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
                {
                    return null; // what cannot be looked into, or may be running, is not offered
                }

                size += entry.Length;
            }

            return new LostProgram(folder.Name, folder.Path, size, folder.LastWriteTimeUtc);
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            log.LogInformation(e, "Lost programs: {Folder} cannot be checked; it is not offered.", folder.Path);
            return null;
        }
    }

    private bool HasOwner(FileSystemEntry folder, World world) =>
        normalizer.Normalize(folder.Path, PathInputKind.Literal) is not { IsSuccess: true, Value: { } path }
        || world.Index.GetOwners(path).Programs.Count > 0 || world.Index.GetProgramsWithRootsBelow(path).Count > 0;

    /// <summary>"XUpdater" and "XUpdaterAgent", "Foo Agent" and "Foo Updater", "Foo" in both Program Files: parts of one program may lie apart,
    /// and only one of them is known to Windows.</summary>
    private static bool IsRelative(FileSystemEntry folder, FileSystemEntry other)
    {
        if (!other.IsDirectory || other.Path.Equals(folder.Path, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var (a, b) = (folder.Name, other.Name);
        return a.Equals(b, StringComparison.OrdinalIgnoreCase)
            || (Math.Min(a.Length, b.Length) >= MinRelatedName && (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase)))
            || (Words(a).FirstOrDefault() is { Length: >= MinRelatedName } first && first.Equals(Words(b).FirstOrDefault(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Signed by Microsoft or by the publisher of anything installed: a helper of that program, which has no entry of its own.</summary>
    private static bool IsKnownSigner(string signer, World world)
    {
        var words = Words(signer).Where(w => w.Length > 1 && !LegalForms.Contains(w)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return words.Contains("Microsoft") || world.Snapshot.Programs.Any(p => Words(p.Data.Publisher).Concat(Words(p.DisplayName)).Any(words.Contains))
            || world.Usage.Names.SelectMany(Words).Any(words.Contains);
    }

    private static List<string> Words(string? text)
    {
        var result = new List<string>();
        foreach (var word in new NameWords(text ?? string.Empty))
        {
            result.Add(text!.Substring(word.Start, word.Length));
        }

        return result;
    }

    /// <summary>A root of any program at, above or below the folder, or a name it shares with an installed program or publisher.</summary>
    private static bool IsOwned(NormalizedPath path, string name, World world)
    {
        if (world.Index.GetOwners(path).Programs.Count > 0 || world.Index.GetProgramsWithRootsBelow(path).Count > 0)
        {
            return true;
        }

        var own = NameProfile.Create(name, null, []);
        return world.Index.Foreign.Any(p => p.Name.Match(name, NameSubject.Directory).Kind != NameMatchKind.None
            || own.Match(p.DisplayName, NameSubject.Directory).Kind != NameMatchKind.None)
            || world.Usage.Names.Any(n => own.Match(n, NameSubject.Directory).Kind != NameMatchKind.None);
    }
}
