using System.Collections.Concurrent;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>
/// Decorator over any <see cref="IFileSystem"/>: journals every call (operation + path), measures the peak of concurrent
/// <c>EnumerateDirectory</c> calls and can hold them at a gate until the test releases it. Calls are forwarded unchanged.
/// </summary>
public sealed class RecordingFileSystem(IFileSystem inner) : IFileSystem
{
    private readonly ConcurrentQueue<(string Operation, string Path)> _calls = new();
    private readonly Lock _gate = new();
    private ManualResetEventSlim? _hold;
    private int _active;
    private int _peak;

    /// <summary>Every call in order of arrival.</summary>
    public IReadOnlyList<(string Operation, string Path)> Calls => [.. _calls];

    public IReadOnlyList<string> PathsOf(string operation) => [.. _calls.Where(c => c.Operation == operation).Select(c => c.Path)];

    public bool Touched(string pathPrefix) => _calls.Any(c => c.Path.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>Highest number of <c>EnumerateDirectory</c> calls that were running at the same moment.</summary>
    public int PeakConcurrentEnumerations => Volatile.Read(ref _peak);

    /// <summary>Optional pause inside every <c>EnumerateDirectory</c> (models a slow disk).</summary>
    public Action<string>? OnEnumerate { get; set; }

    /// <summary>Following <c>EnumerateDirectory</c> calls block until <see cref="Release"/>.</summary>
    public void Hold()
    {
        lock (_gate)
        {
            _hold = new ManualResetEventSlim(false);
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            _hold?.Set();
        }
    }

    public bool Exists(string path) => Record(nameof(Exists), path, () => inner.Exists(path));

    public FileSystemEntry? GetEntry(string path) => Record(nameof(GetEntry), path, () => inner.GetEntry(path));

    public IReadOnlyList<FileSystemEntry> EnumerateDirectory(string path)
    {
        _calls.Enqueue((nameof(EnumerateDirectory), path));
        var now = Interlocked.Increment(ref _active);
        InterlockedMax(ref _peak, now);
        try
        {
            ManualResetEventSlim? hold;
            lock (_gate)
            {
                hold = _hold;
            }

            hold?.Wait();
            OnEnumerate?.Invoke(path);
            return inner.EnumerateDirectory(path);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    public IEnumerable<FileSystemEntry> EnumerateRecursive(string path) => Record(nameof(EnumerateRecursive), path, () => inner.EnumerateRecursive(path));

    public string? TryGetLongPath(string path) => Record(nameof(TryGetLongPath), path, () => inner.TryGetLongPath(path));

    public byte[] ReadAllBytes(string path) => Record(nameof(ReadAllBytes), path, () => inner.ReadAllBytes(path));
    public void ReadChunks(string path, Func<ReadOnlyMemory<byte>, bool> consume) => Record(nameof(ReadChunks), path, () => inner.ReadChunks(path, consume));

    public EntrySecurity? GetEntrySecurity(string path) => Record(nameof(GetEntrySecurity), path, () => inner.GetEntrySecurity(path));

    public FileObjectIdentity? GetObjectIdentity(string path) => Record(nameof(GetObjectIdentity), path, () => inner.GetObjectIdentity(path));

    public FileObjectIdentity? GetQuarantineSourceIdentity(string path) => Record(nameof(GetQuarantineSourceIdentity), path, () => inner.GetQuarantineSourceIdentity(path));

    public void CreateRestoreDirectory(string path) => Record(nameof(CreateRestoreDirectory), path, () => inner.CreateRestoreDirectory(path));

    public void MoveFromQuarantine(string sourcePath, string destinationPath, FileAttributes expectedAttributes, FileObjectIdentity expectedIdentity) =>
        Record(nameof(MoveFromQuarantine), sourcePath, () => inner.MoveFromQuarantine(sourcePath, destinationPath, expectedAttributes, expectedIdentity));

    public void CreateDirectory(string path) => Record(nameof(CreateDirectory), path, () => inner.CreateDirectory(path));

    public void CreateProtectedDirectory(string path, bool grantUsersRead) => Record(nameof(CreateProtectedDirectory), path, () => inner.CreateProtectedDirectory(path, grantUsersRead));

    public void CreateNewProtectedDirectory(string path, bool grantUsersRead) => Record(nameof(CreateNewProtectedDirectory), path, () => inner.CreateNewProtectedDirectory(path, grantUsersRead));

    public void SetAttributes(string path, FileAttributes attributes) => Record(nameof(SetAttributes), path, () => inner.SetAttributes(path, attributes));

    public FileSystemEntry? GetQuarantineSource(string path) => Record(nameof(GetQuarantineSource), path, () => inner.GetQuarantineSource(path));

    public IReadOnlyList<FileSystemEntry> ListQuarantineSource(string path) =>
        Record(nameof(ListQuarantineSource), path, () => inner.ListQuarantineSource(path));

    public void MoveToQuarantine(string sourcePath, string destinationPath, FileAttributes expectedAttributes, FileObjectIdentity? expectedIdentity = null, bool requireEmpty = false) =>
        Record(nameof(MoveToQuarantine), sourcePath, () => inner.MoveToQuarantine(sourcePath, destinationPath, expectedAttributes, expectedIdentity, requireEmpty));

    public void Move(string sourcePath, string destinationPath) => Record(nameof(Move), sourcePath, () => inner.Move(sourcePath, destinationPath));

    public void DeleteFile(string path) => Record(nameof(DeleteFile), path, () => inner.DeleteFile(path));

    public void DeleteEmptyDirectory(string path) => Record(nameof(DeleteEmptyDirectory), path, () => inner.DeleteEmptyDirectory(path));

    public void DeleteReparsePoint(string path) => Record(nameof(DeleteReparsePoint), path, () => inner.DeleteReparsePoint(path));

    public void WriteAllBytesAtomic(string path, ReadOnlyMemory<byte> content) => Record(nameof(WriteAllBytesAtomic), path, () => inner.WriteAllBytesAtomic(path, content));

    public void AppendLine(string path, string line) => Record(nameof(AppendLine), path, () => inner.AppendLine(path, line));

    private T Record<T>(string operation, string path, Func<T> call)
    {
        _calls.Enqueue((operation, path));
        return call();
    }

    private void Record(string operation, string path, Action call)
    {
        _calls.Enqueue((operation, path));
        call();
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        do
        {
            seen = Volatile.Read(ref target);
        }
        while (value > seen && Interlocked.CompareExchange(ref target, value, seen) != seen);
    }
}
