using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Programs.Inspect;

public enum FolderAvailability
{
    NotSpecified,
    NotFound,
    Available,
}

public sealed record FolderProbeResult(FolderAvailability State, string? Path);

/// <summary>
/// F-025 FR-4/FR-5: the install folder of a program and whether it may be opened: an existing plain directory (not a file, not a link)
/// on a fixed volume. A text that cannot be normalized (S-19, an unexpanded %VAR%) counts as "not specified"; a non-fixed volume
/// counts as "not found" WITHOUT touching it. Synchronous: call from a background thread.
/// </summary>
public sealed class InstallFolderProbe(PathNormalizer normalizer, ISystemEnvironment env, IFileSystem fs, ILogger<InstallFolderProbe> log)
{
    public FolderProbeResult Probe(ProgramData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.InstallLocation is not { } location || string.IsNullOrWhiteSpace(location.Value))
        {
            return new FolderProbeResult(FolderAvailability.NotSpecified, null);
        }

        var normalized = normalizer.Normalize(location.Value, PathInputKind.Text);
        if (!normalized.IsSuccess)
        {
            return new FolderProbeResult(FolderAvailability.NotSpecified, null);
        }

        var path = normalized.Value.Value;
        var volume = env.GetVolumeForPath(path);
        if (volume is null || volume.Kind != VolumeKind.Fixed)
        {
            return new FolderProbeResult(FolderAvailability.NotFound, path);
        }

        try
        {
            var entry = fs.GetEntry(path);
            return entry is { IsDirectory: true, IsReparsePoint: false }
                ? new FolderProbeResult(FolderAvailability.Available, path)
                : new FolderProbeResult(FolderAvailability.NotFound, path);
        }
        catch (SystemIoException e)
        {
            log.LogDebug(e, "Install folder {Path} could not be inspected.", path);
            return new FolderProbeResult(FolderAvailability.NotFound, path);
        }
    }
}
