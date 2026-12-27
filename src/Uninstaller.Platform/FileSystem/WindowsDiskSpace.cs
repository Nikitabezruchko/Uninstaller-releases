using Uninstaller.Core.Abstractions;

namespace Uninstaller.Platform.FileSystem;

public sealed class WindowsDiskSpace : IDiskSpace
{
    public IReadOnlyList<DiskSpace> Read()
    {
        var result = new List<DiskSpace>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                // Fixed only: a network drive may hang, a removable one is not where programs live.
                if (drive is { DriveType: DriveType.Fixed, IsReady: true, TotalSize: > 0 })
                {
                    result.Add(new DiskSpace(drive.Name.TrimEnd('\\'), drive.TotalSize, drive.TotalFreeSpace));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A drive that cannot be asked is not shown.
            }
        }

        return result;
    }
}
