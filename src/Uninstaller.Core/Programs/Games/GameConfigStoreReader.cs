using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Programs.Games;

/// <summary>F-067 group D data: the exe paths of GameConfigStore, read by the enricher. Read-only.
/// An unreadable key means "no data" (FR-7).</summary>
internal static class GameConfigStoreReader
{
    private const string GameConfigChildren = @"System\GameConfigStore\Children";
    private const string MatchedExe = "MatchedExeFullPath";

    public static IReadOnlyList<NormalizedPath> Read(IRegistry registry, PathNormalizer normalizer, ILogger log)
    {
        var result = new List<NormalizedPath>();
        IReadOnlyList<string> children;
        try
        {
            children = registry.GetSubKeyNames(RegistryHive.CurrentUser, RegistryView.Registry64, GameConfigChildren);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (e is not SystemIoException { Kind: IoErrorKind.NotFound })
            {
                log.LogWarning(e, "Game detection: GameConfigStore cannot be read; group D is not counted.");
            }

            return result;
        }

        foreach (var child in children)
        {
            try
            {
                var raw = registry.GetValue(RegistryHive.CurrentUser, RegistryView.Registry64, GameConfigChildren + "\\" + child, MatchedExe) switch
                {
                    RegistryStringValue s => s.Value,
                    RegistryExpandStringValue x => x.Value,
                    _ => null,
                };
                if (!string.IsNullOrWhiteSpace(raw) && normalizer.Normalize(raw, PathInputKind.Text) is { IsSuccess: true } exe)
                {
                    result.Add(exe.Value!);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogInformation(e, "Game detection: GameConfigStore child {Child} cannot be read; skipped.", child);
            }
        }

        return result;
    }
}
