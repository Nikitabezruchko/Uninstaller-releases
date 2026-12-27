using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Programs.Games;

/// <summary>
/// F-067: marks games of ordinary installers, launchers and anti-cheats among the registry/MSI programs. It only PATCHES
/// <see cref="ProgramData.Detected"/> (nothing is added, removed or changed on the machine; every call to the file system and the registry is
/// a read). A game needs at least two different groups of signs (A engine, B game components, C platform SDK, D GameConfigStore); one group is
/// not a game. Programs that already have a role from a launcher source, system components and Store packages are not checked (FR-1).
/// A folder is read only when it passes the same path rules as the size calculation (S-03, S-19) and lies on a fixed volume (FR-2).
/// </summary>
public sealed class GameDetectionEnricher(
    InstallPathChecker paths,
    PathNormalizer normalizer,
    ISystemEnvironment env,
    IFileSystem files,
    IRegistry registry,
    ILogger<GameDetectionEnricher> log) : IProgramEnricher
{
    private const ProgramTraits Excluded = ProgramTraits.System | ProgramTraits.NoLeftoverSearch | ProgramTraits.Hidden | ProgramTraits.Game | ProgramTraits.Launcher | ProgramTraits.AntiCheat;

    public string Id => "games";

    public Task EnrichAsync(CatalogSnapshot current, IPatchSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(sink);
        return Task.Run(() =>
        {
            var session = paths.CreateSession();
            var rules = new FolderRules(env, normalizer);
            var gameExes = new Lazy<IReadOnlyList<NormalizedPath>>(() => GameConfigStoreReader.Read(registry, normalizer, log));
            var patches = new List<ProgramPatch>();
            foreach (var program in current.Programs)
            {
                ct.ThrowIfCancellationRequested();
                if (sink.Scope is { } scope && !scope.Contains(program.Id.Value))
                {
                    continue;
                }

                if (Detect(program, session, rules, gameExes, ct) is { } kind)
                {
                    var detected = kind;
                    patches.Add(new ProgramPatch(program.Id, d => d with { Detected = detected }));
                }
            }

            sink.Submit(patches);
        }, ct);
    }

    private static bool IsCandidate(InstalledProgram program)
    {
        var data = program.Data;
        return (program.Traits & Excluded) == 0
            && !data.SystemComponent
            && data.LauncherRole == LauncherRole.None
            && data.InstallerType != InstallerType.Store
            && data.Detected == DetectedKind.None;
    }

    private DetectedKind? Detect(InstalledProgram program, InstallPathSession session, FolderRules rules, Lazy<IReadOnlyList<NormalizedPath>> gameExes, CancellationToken ct)
    {
        if (!IsCandidate(program))
        {
            return null;
        }

        var data = program.Data;
        if (GameSignatures.Launchers.Any(l => GameSignatures.NameEquals(data.DisplayName, l.Names) && ContainsAny(data.Publisher, l.Publishers)))
        {
            return DetectedKind.Launcher;
        }

        if (GameSignatures.AntiCheats.Any(a => GameSignatures.NameStartsWith(data.DisplayName, a.Names)))
        {
            return DetectedKind.AntiCheat;
        }

        if (TargetFolder(data, session, rules) is not { } folder)
        {
            return null;
        }

        var facts = GameFolderReader.Read(files, folder.Value, log, ct);
        return FolderGameClassifier.Classify(facts, () => gameExes.Value.Any(exe => exe.IsDescendantOf(folder))) switch
        {
            FolderKind.Launcher => DetectedKind.Launcher,
            FolderKind.Game => DetectedKind.Game,
            FolderKind.AntiCheat => DetectedKind.AntiCheat,
            _ => null,
        };
    }

    private static bool ContainsAny(string? text, string[] parts) =>
        !string.IsNullOrWhiteSpace(text) && parts.Any(p => p.StartsWith('=')
            ? string.Equals(text.Trim(), p[1..], StringComparison.OrdinalIgnoreCase)
            : text.Contains(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>FR-2: InstallLocation, or when it is empty the folder of the exe of DisplayIcon; null when the folder must not be read.</summary>
    private NormalizedPath? TargetFolder(ProgramData data, InstallPathSession session, FolderRules rules)
    {
        NormalizedPath? folder;
        if (data.InstallLocation is { Value: { } location } && !string.IsNullOrWhiteSpace(location))
        {
            folder = Normalize(location);
        }
        else if (data.DisplayIcon is { } icon && UninstallCommand.IconFilePath(icon.Value) is { } iconFile
            && iconFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            folder = Normalize(iconFile)?.Parent;
        }
        else
        {
            return null;
        }

        if (folder is null || !session.IsJudgeable(folder) || rules.IsSharedOrTemp(folder))
        {
            return null; // empty, %VAR%, relative, protected, Common Files, Temp: no signs by such a folder (S-03, S-19)
        }

        if (env.GetVolumeForPath(folder.Value) is not { Kind: VolumeKind.Fixed })
        {
            return null; // removable, network, unplugged: never read
        }

        try
        {
            return files.GetEntry(folder.Value) is { IsDirectory: true, IsReparsePoint: false } ? folder : null;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            log.LogInformation(e, "Game detection: folder {Folder} cannot be checked; skipped.", folder.Value);
            return null;
        }
    }

    private NormalizedPath? Normalize(string text)
    {
        var result = normalizer.Normalize(text, PathInputKind.Text);
        return result.IsSuccess ? result.Value : null;
    }

    /// <summary>FR-2: Common Files and Temp are not program folders. Built once per run; a known folder that is unknown is simply not a rule.</summary>
    private sealed class FolderRules
    {
        private readonly List<NormalizedPath> _folders = [];

        public FolderRules(ISystemEnvironment env, PathNormalizer normalizer)
        {
            foreach (var (folder, relative) in new (KnownFolder, string?)[]
            {
                (KnownFolder.CommonProgramFiles, null), (KnownFolder.CommonProgramFilesX86, null), (KnownFolder.UserTemp, null), (KnownFolder.LocalAppData, "Temp"),
            })
            {
                if (env.GetKnownFolder(folder) is { } actual
                    && normalizer.Normalize(relative is null ? actual : actual.TrimEnd('\\') + "\\" + relative, PathInputKind.Literal).Value is { } path)
                {
                    _folders.Add(path);
                }
            }
        }

        public bool IsSharedOrTemp(NormalizedPath path)
        {
            if (_folders.Any(path.IsSameOrDescendantOf))
            {
                return true;
            }

            var s = path.Segments;
            return s.Count >= 2 && s[0].StartsWith("Program Files", StringComparison.OrdinalIgnoreCase) && s[1].Equals("Common Files", StringComparison.OrdinalIgnoreCase);
        }
    }
}
