namespace Uninstaller.Core.Abstractions;

/// <summary>
/// The only exception system abstractions throw for system state (ADR-009). Argument errors are <see cref="ArgumentException"/>.
/// </summary>
public sealed class SystemIoException : Exception
{
    public SystemIoException(
        IoErrorKind kind,
        string target,
        string? message = null,
        int? nativeErrorCode = null,
        Exception? innerException = null)
        : base(message ?? $"{kind}: {target}", innerException)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Undefined error kind.");
        }

        Kind = kind;
        Target = target;
        NativeErrorCode = nativeErrorCode;
    }

    public IoErrorKind Kind { get; }

    /// <summary>Path or registry key ("HKLM[32]\SOFTWARE\X") the operation failed on — for diagnostics only.</summary>
    public string Target { get; }

    /// <summary>Win32 error code when the error came from the OS (Platform); null in fakes.</summary>
    public int? NativeErrorCode { get; }
}
