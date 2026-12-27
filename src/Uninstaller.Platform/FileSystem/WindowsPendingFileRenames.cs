using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.FileSystem;

/// <summary>ADR-014: <see cref="IPendingFileRenames"/> on Windows. One request per call, only the "rename into a slot at boot" form.</summary>
internal sealed class WindowsPendingFileRenames : IPendingFileRenames
{
    private readonly Func<string, string, int> _request;
    private readonly TimeProvider _time;

    public WindowsPendingFileRenames()
        : this(PendingFileRenameNative.Request, TimeProvider.System)
    {
    }

    /// <summary>Test seam (S-17): the native call and the clock are replaced; the real request is never made by a test.</summary>
    internal WindowsPendingFileRenames(Func<string, string, int> request, TimeProvider time)
    {
        _request = request;
        _time = time;
    }

    public void Schedule(string source, string slot)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentException.ThrowIfNullOrEmpty(slot);

        // Validated literal paths in the extended form, as everywhere in Platform; a quarantine source may carry a twin name.
        var from = LiteralPath.ToExtended(LiteralPath.Parse(source, nameof(source), quarantineSource: true).Display);
        var to = LiteralPath.ToExtended(LiteralPath.Parse(slot, nameof(slot)).Display);
        var error = _request(from, to);
        if (error != 0)
        {
            throw NativeErrorMapper.Win32Exception(error, source);
        }
    }

    public DateTimeOffset GetBootTimeUtc() => _time.GetUtcNow() - TimeSpan.FromMilliseconds(System.Environment.TickCount64);
}
