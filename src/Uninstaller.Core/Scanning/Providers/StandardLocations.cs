using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// S-02, F-029 FR-1: the known file locations of the CURRENT user and the machine (E5), normalized; an unknown folder is skipped and
/// logged. <see cref="Temp"/> is searched on the first level only. Documents, Saved Games and other profiles are never here.
/// </summary>
internal sealed class StandardLocations
{
    private StandardLocations(IReadOnlyList<NormalizedPath> withPublishers, NormalizedPath? temp, NormalizedPath? virtualStore,
        IReadOnlyList<NormalizedPath> programFiles)
    {
        WithPublishers = withPublishers;
        Temp = temp;
        VirtualStore = virtualStore;
        ProgramFiles = programFiles;
    }

    /// <summary>First level + second level inside a publisher folder of the target.</summary>
    public IReadOnlyList<NormalizedPath> WithPublishers { get; }

    /// <summary>AppData (Roaming, Local, LocalLow) and ProgramData: where programs keep data. A publisher folder with nothing named
    /// after the program is offered only here (P-93); in Program Files it is a shared folder (S-10).</summary>
    public IReadOnlyList<NormalizedPath> Data { get; private init; } = [];

    /// <summary>First level only.</summary>
    public NormalizedPath? Temp { get; }

    /// <summary>%LocalAppData%\VirtualStore (FR-1 p.6).</summary>
    public NormalizedPath? VirtualStore { get; }

    /// <summary>Program Files and Program Files (x86): roots inside them are mirrored in the VirtualStore.</summary>
    public IReadOnlyList<NormalizedPath> ProgramFiles { get; }

    public static StandardLocations Create(ISystemEnvironment environment, PathNormalizer normalizer, ILogger log)
    {
        NormalizedPath? Known(KnownFolder folder, string? relative = null)
        {
            if (environment.GetKnownFolder(folder) is not { } path)
            {
                log.LogInformation("Leftovers: known folder {Folder} is unknown; it is not searched.", folder);
                return null;
            }

            var raw = relative is null ? path : $@"{path.TrimEnd('\\')}\{relative}";
            var result = normalizer.Normalize(raw, PathInputKind.Literal);
            if (!result.IsSuccess)
            {
                log.LogInformation("Leftovers: known folder {Folder} '{Path}' is not a path ({Reason}); it is not searched.", folder, raw, result.Reason);
            }

            return result.Value;
        }

        var programFiles = new List<NormalizedPath>();
        var withPublishers = new List<NormalizedPath>();
        foreach (var path in new[]
        {
            Known(KnownFolder.ProgramFiles), Known(KnownFolder.ProgramFilesX86), Known(KnownFolder.CommonProgramFiles),
            Known(KnownFolder.CommonProgramFilesX86), Known(KnownFolder.RoamingAppData), Known(KnownFolder.LocalAppData),
            Known(KnownFolder.LocalAppData, "Programs"), Known(KnownFolder.LocalAppDataLow), Known(KnownFolder.ProgramData),
        })
        {
            if (path is not null && !withPublishers.Contains(path))
            {
                withPublishers.Add(path);
            }
        }

        foreach (var path in new[] { Known(KnownFolder.ProgramFiles), Known(KnownFolder.ProgramFilesX86) })
        {
            if (path is not null && !programFiles.Contains(path))
            {
                programFiles.Add(path);
            }
        }

        var data = new[] { Known(KnownFolder.RoamingAppData), Known(KnownFolder.LocalAppData), Known(KnownFolder.LocalAppDataLow), Known(KnownFolder.ProgramData) };
        return new StandardLocations(withPublishers, Known(KnownFolder.UserTemp), Known(KnownFolder.LocalAppData, "VirtualStore"), programFiles)
        {
            Data = [.. data.OfType<NormalizedPath>()],
        };
    }

    /// <summary>P-04 safety O-5: is a folder with this parent in a standard location for the target — the parent is a location, or a
    /// first-level folder named after the target's publisher. The only input that lifts a name match to Medium.</summary>
    public bool IsStandardParent(NormalizedPath parent, NameProfile profile)
    {
        if (WithPublishers.Contains(parent) || parent.Equals(Temp))
        {
            return true;
        }

        return parent.Parent is { } grand && WithPublishers.Contains(grand)
            && profile.Match(parent.Name, NameSubject.Directory).Kind == NameMatchKind.ExactPublisherName;
    }
}
