using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>
/// <see cref="IUpdateFiles"/> over a <see cref="FakeFileSystem"/>: while a write stream or a pin is open the file is busy, so
/// deleting it fails as on Windows.
/// </summary>
public sealed class FakeUpdateFiles(FakeFileSystem files) : IUpdateFiles
{
    /// <summary>Writing fails as on a full disk.</summary>
    public bool DiskFull { get; set; }

    public int OpenHandles { get; private set; }

    public Stream CreateNew(string path)
    {
        if (files.Exists(path))
        {
            throw new SystemIoException(IoErrorKind.AlreadyExists, path, "Exists.");
        }

        files.AddFile(path, Array.Empty<byte>());
        files.MarkBusy(path);
        OpenHandles++;
        return new WriteStream(this, path);
    }

    public IPinnedFile OpenPinned(string path)
    {
        var entry = files.GetEntry(path) ?? throw new SystemIoException(IoErrorKind.NotFound, path, "Missing.");
        if (entry.IsDirectory || entry.IsReparsePoint || files.GetEntrySecurity(path)!.HardLinkCount > 1)
        {
            throw new SystemIoException(IoErrorKind.WrongEntryType, path, "Not a regular file.");
        }

        var content = files.ReadAllBytes(path);
        files.MarkBusy(path);
        OpenHandles++;
        return new Pin(this, path, new MemoryStream(content));
    }

    private void Release(string path)
    {
        OpenHandles--;
        files.ReleaseBusy(path);
    }

    private sealed class Pin(FakeUpdateFiles owner, string path, Stream content) : IPinnedFile
    {
        private bool _disposed;

        public Stream Content => content;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                owner.Release(path);
            }
        }
    }

    private sealed class WriteStream(FakeUpdateFiles owner, string path) : MemoryStream
    {
        private bool _closed;

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (owner.DiskFull)
            {
                throw new IOException("Disk full.");
            }

            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (!_closed)
            {
                _closed = true;
                var content = ToArray();
                owner.Release(path);
                owner.Store(path, content);
            }

            base.Dispose(disposing);
        }
    }

    private void Store(string path, byte[] content) => files.AddFile(path, content);
}
