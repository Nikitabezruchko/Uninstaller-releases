using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>P-93: what lies in EVERY place named after the publisher - its folders in the known locations and its keys in Software.
/// A neighbour seen in one of them keeps all of them: the folder and the key are never judged apart.</summary>
internal static class PublisherPlaces
{
    /// <returns>Names of the direct children of all the places; null - one of them cannot be read (doubt).</returns>
    public static IReadOnlyList<string>? Children(NameProfile profile, ISystemEnvironment environment, IFileSystem files,
        IRegistry registry, PathNormalizer normalizer, ILogger log, Action<SystemIoException>? reportReadFailure = null)
    {
        bool Publisher(string name) => profile.Match(name, NameSubject.Directory).Kind == NameMatchKind.ExactPublisherName;
        var result = new List<string>();
        foreach (var location in StandardLocations.Create(environment, normalizer, log).WithPublishers)
        {
            if (Read(() => files.EnumerateDirectory(location.Value), log, reportReadFailure) is not { } entries)
            {
                return null;
            }

            foreach (var folder in entries.Where(e => e.IsDirectory && Publisher(e.Path[(e.Path.LastIndexOf('\\') + 1)..])))
            {
                if (folder.IsReparsePoint || Read(() => files.EnumerateDirectory(folder.Path), log, reportReadFailure) is not { } inside)
                {
                    return null;
                }

                result.AddRange(inside.Select(e => e.Path[(e.Path.LastIndexOf('\\') + 1)..]));
            }
        }

        foreach (var (hive, view, subKey) in RegistryLeftoverProvider.Roots)
        {
            if (Read(() => registry.GetSubKeyNames(hive, view, subKey), log, reportReadFailure) is not { } names)
            {
                return null;
            }

            foreach (var name in names.Where(Publisher))
            {
                var key = $@"{subKey}\{name}";
                if (Read(() => registry.GetKeyInfo(hive, view, key) is { IsLink: true } ? null : registry.GetSubKeyNames(hive, view, key),
                    log, reportReadFailure)
                    is not { } inside)
                {
                    return null;
                }

                result.AddRange(inside);
            }
        }

        return result;
    }

    /// <summary>A missing place holds nothing; null - unreadable.</summary>
    private static IReadOnlyList<T>? Read<T>(Func<IReadOnlyList<T>?> read, ILogger log, Action<SystemIoException>? reportReadFailure)
    {
        try
        {
            return read();
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return [];
        }
        catch (SystemIoException e)
        {
            reportReadFailure?.Invoke(e);
            log.LogInformation(e, "Leftovers: publisher location {Target} cannot be read ({Kind}).", e.Target, e.Kind);
            return null;
        }
    }
}
