using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Launchers;

namespace Uninstaller.Core.Programs.Store;

/// <summary>
/// F-066 FR-4, FR-5: marks the Store packages that are games. It only PATCHES existing records of F-019 (no record is added, the id, the name
/// and the removal stay F-019/F-046's): <see cref="LauncherRole.Game"/> gives the Game trait, <c>LauncherId = "xbox"</c> is the link to the Xbox
/// app (only when that package is in the catalog). <c>LauncherGameId</c> stays null ON PURPOSE: the launcher uninstall method (F-068) identifies a
/// launcher game by it, and a Store game must be removed by F-046. A package is a game when its folder lies inside <c>&lt;volume&gt;:\XboxGames\&lt;name&gt;\</c>
/// or has <c>MicrosoftGame.config</c> in its root; any error means "not a game". Xbox app, Gaming Services and Xbox components are never games (S-15).
/// </summary>
public sealed class XboxGameEnricher(IFileSystem files, ILogger<XboxGameEnricher> log) : IProgramEnricher
{
    public const string XboxLauncherId = "xbox";

    private const string XboxGames = "XboxGames";
    private const string ConfigFile = "MicrosoftGame.config";
    private const string XboxAppName = "Microsoft.GamingApp";

    private static readonly string[] NeverGames = ["Microsoft.GamingApp", "Microsoft.GamingServices", "Microsoft.Xbox"];

    public string Id => "xbox";

    public Task EnrichAsync(CatalogSnapshot current, IPatchSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(sink);
        return Task.Run(() =>
        {
            var hasXboxApp = current.Programs.Any(p => IsStore(p.Data) && FamilyName(p.Data).StartsWith(XboxAppName + "_", StringComparison.OrdinalIgnoreCase));
            var patches = new List<ProgramPatch>();
            foreach (var program in current.Programs)
            {
                ct.ThrowIfCancellationRequested();
                if (sink.Scope is { } scope && !scope.Contains(program.Id.Value))
                {
                    continue;
                }

                if (IsGame(program.Data))
                {
                    log.LogDebug("Store package {Package} is a game (F-066 FR-5).", program.Id);
                    patches.Add(new ProgramPatch(program.Id, d => d with { LauncherRole = LauncherRole.Game, LauncherId = hasXboxApp ? XboxLauncherId : d.LauncherId }));
                }
            }

            sink.Submit(patches);
        }, ct);
    }

    private static bool IsStore(ProgramData data) => data.InstallerType == InstallerType.Store;

    private static string FamilyName(ProgramData data) => data.PackageFamilyName ?? string.Empty;

    private bool IsGame(ProgramData data)
    {
        if (!IsStore(data) || data.SystemComponent || data.LauncherRole is not (LauncherRole.None or LauncherRole.Game) || data.LauncherGameId is not null
            || NeverGames.Any(n => FamilyName(data).StartsWith(n, StringComparison.OrdinalIgnoreCase))
            || data.InstallLocation is not { Value: { Length: > 0 } location })
        {
            return false;
        }

        if (ProviderReads.CleanFolder(location) is not { } folder)
        {
            return false; // not an absolute, normalized folder: nothing is assumed (S-19)
        }

        return InsideXboxGames(folder) || ProviderReads.IsFile(files, folder + @"\" + ConfigFile);
    }

    /// <summary>FR-5: <c>X:\XboxGames\&lt;name&gt;\…</c> — strictly inside a game folder, by segments only (no I/O).</summary>
    internal static bool InsideXboxGames(string folder)
    {
        var segments = folder.Split('\\');
        return segments.Length >= 4 && segments[0].Length == 2 && segments[0][1] == ':' && segments[1].Equals(XboxGames, StringComparison.OrdinalIgnoreCase);
    }
}
