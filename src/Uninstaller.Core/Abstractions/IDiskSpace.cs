namespace Uninstaller.Core.Abstractions;

/// <summary>Size and free space of one fixed drive. <paramref name="Name"/> is like "C:".</summary>
public sealed record DiskSpace(string Name, long TotalBytes, long FreeBytes);

/// <summary>The fixed drives of the computer. Read-only.</summary>
public interface IDiskSpace
{
    IReadOnlyList<DiskSpace> Read();
}
