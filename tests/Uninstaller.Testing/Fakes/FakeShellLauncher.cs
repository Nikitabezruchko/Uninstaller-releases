using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>Records what would be opened; nothing is started (S-17). <see cref="Failure"/> makes every call throw.</summary>
public sealed class FakeShellLauncher : IShellLauncher
{
    private readonly List<string> _opened = [];
    private readonly List<Uri> _urls = [];

    public IReadOnlyList<string> OpenedFolders => Snapshot(_opened);

    public IReadOnlyList<Uri> OpenedUrls => Snapshot(_urls);

    public int CallCount => OpenedFolders.Count + OpenedUrls.Count;

    /// <summary>Thrown by every call while set (the call is not recorded).</summary>
    public Exception? Failure { get; set; }

    public void OpenFolder(string path) => Record(_opened, path);

    public void OpenUrl(Uri url) => Record(_urls, url);

    private void Record<T>(List<T> list, T item)
    {
        if (Failure is { } failure)
        {
            throw failure;
        }

        lock (list)
        {
            list.Add(item);
        }
    }

    private static List<T> Snapshot<T>(List<T> list)
    {
        lock (list)
        {
            return [.. list];
        }
    }
}
