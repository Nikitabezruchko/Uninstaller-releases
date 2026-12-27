using System.Diagnostics.CodeAnalysis;

namespace Uninstaller.Core.Paths;

/// <summary>
/// Either a normalized value or the code of the refusal (F-007 FR-1). Never both. <c>default</c> is a failure with
/// <see cref="PathRejectReason.Empty"/>, so "<see cref="Reason"/> is None iff success" holds for every instance.
/// </summary>
public readonly struct NormalizationResult<T>
    where T : class
{
    private readonly PathRejectReason _reason;

    private NormalizationResult(T? value, PathRejectReason reason)
    {
        Value = value;
        _reason = reason;
    }

    public T? Value { get; }

    /// <summary><see cref="PathRejectReason.None"/> iff <see cref="IsSuccess"/>.</summary>
    public PathRejectReason Reason =>
        IsSuccess ? PathRejectReason.None : _reason == PathRejectReason.None ? PathRejectReason.Empty : _reason;

    [MemberNotNullWhen(true, nameof(Value))]
    public bool IsSuccess => Value is not null;

    public static NormalizationResult<T> Success(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new(value, PathRejectReason.None);
    }

    /// <exception cref="ArgumentOutOfRangeException">reason is None or undefined.</exception>
    public static NormalizationResult<T> Failure(PathRejectReason reason)
    {
        if (reason == PathRejectReason.None || !Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "A failure needs a defined reason other than None.");
        }

        return new(null, reason);
    }

    public override string ToString() => IsSuccess ? Value.ToString() ?? string.Empty : $"Rejected: {Reason}";
}
