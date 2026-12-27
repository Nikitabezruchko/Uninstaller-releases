using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;

namespace Uninstaller.Core.Launchers;

/// <summary>
/// F-068 FR-1, FR-2, FR-4, FR-5, FR-7: one provider as a catalog source (id <c>launcher:&lt;id&gt;</c>). Records: the games, the launcher (hidden
/// when it has no Uninstall entry) and the hidden holder of its protected folders. A provider failure is the status of THIS source; the
/// last good games stay and the holder with the default roots is still emitted. Read-only; cancellation propagates.
/// </summary>
public sealed class LauncherProgramSource(ILauncherProvider provider, LauncherHub hub, LauncherPathChecker checker, ILogger<LauncherProgramSource> log) : IProgramSource
{
    // After the registry (0…2): a registry record stays the primary of a merged program (F-044 keeps working for it).
    private const int Priority = 10;

    private IReadOnlyList<ProgramRecord> _lastGood = [];

    public string Id => SourceIdOf(provider.Id);

    public static string SourceIdOf(string launcherId) => "launcher:" + launcherId;

    public async Task<SourceReadResult> ReadAsync(CancellationToken ct)
    {
        try
        {
            var scan = await provider.ScanAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException("The provider returned null.");
            hub.Update(provider.Id, scan);
            var records = Build(scan);
            _lastGood = records;
            return new SourceReadResult(records, new SourceStatus(SourceState.Loaded, null));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            log.LogError(e, "Launcher provider {Launcher} failed; its source is marked failed, the default roots stay protected.", provider.Id);
            var kept = _lastGood.Where(r => r.Data.LauncherRole != LauncherRole.RootsHolder).ToList();
            kept.Add(Holder());
            return new SourceReadResult(kept, new SourceStatus(SourceState.Failed, e.Message));
        }
    }

    private ProgramRecord Holder() => new(ProgramIds.LauncherRoots(provider.Id), Id, null, Priority,
        new ProgramData { LauncherId = provider.Id, LauncherRole = LauncherRole.RootsHolder }, []);

    private static ImmutableArray<ProgramId> RegistryIds(string? keyName)
    {
        if (string.IsNullOrWhiteSpace(keyName) || keyName.IndexOfAny(['\\', '\0']) >= 0)
        {
            return [];
        }

        return
        [
            ProgramIds.Registry(new UninstallKeyOrigin(RegistryHive.LocalMachine, RegistryView.Registry64, keyName)),
            ProgramIds.Registry(new UninstallKeyOrigin(RegistryHive.LocalMachine, RegistryView.Registry32, keyName)),
            ProgramIds.Registry(new UninstallKeyOrigin(RegistryHive.CurrentUser, RegistryView.Registry64, keyName)),
        ];
    }

    private List<ProgramRecord> Build(LauncherScan scan)
    {
        var records = new List<ProgramRecord> { Holder() };
        if (!scan.Found)
        {
            return records;
        }

        // FR-4: the launcher record. Merged into its Uninstall entry by the explicit key name; otherwise a hidden record (no name).
        records.Add(new ProgramRecord(ProgramIds.Launcher(provider.Id), Id, null, Priority,
            new ProgramData
            {
                LauncherId = provider.Id,
                LauncherRole = LauncherRole.Launcher,
                InstallLocation = scan.InstallFolder is { } folder ? new RegText(folder, false) : null,
                DisplayIcon = scan.InstallFolder is null && scan.Executable is { } exe ? new RegText(exe, false) : null,
            }, [])
        {
            MergeWith = RegistryIds(scan.UninstallKeyName),
        });

        var policy = checker.CreatePolicy();
        var libraries = (scan.LibraryRoots ?? []).Concat(scan.DataRoots ?? [])
            .Select(r => checker.NormalizeLibrary(r, scan.ServiceFolderName ?? provider.Id, provider.Id, policy)).OfType<NormalizedPath>().ToList();
        foreach (var game in scan.Games ?? [])
        {
            if (string.IsNullOrWhiteSpace(game.Id))
            {
                continue;
            }

            var gameFolder = checker.AcceptGameFolder(game.Id, game.InstallFolder, game.FolderIsOwn, libraries, policy);
            var data = new ProgramData
            {
                DisplayName = string.IsNullOrWhiteSpace(game.DisplayName) ? game.Id : game.DisplayName,
                Version = game.Version,
                SizeBytes = game.SizeBytes,
                InstallLocation = gameFolder is null ? null : new RegText(gameFolder.Value, false),
                LauncherId = provider.Id,
                LauncherGameId = game.Id,
                LauncherRole = game.IsGame ? LauncherRole.Game : LauncherRole.Application,
            };
            var key = ProgramIds.Game(provider.Id, game.Id);
            records.Add(new ProgramRecord(key, Id, key.Value, Priority, data, [])
            {
                MergeWith = RegistryIds(game.UninstallKeyName),
            });
        }

        return records;
    }
}
