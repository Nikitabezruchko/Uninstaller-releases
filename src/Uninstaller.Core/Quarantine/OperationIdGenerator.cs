namespace Uninstaller.Core.Quarantine;

/// <summary>
/// FR-7, AC-13: operation IDs are GUID v7 whose "D" strings grow strictly in creation order. The 48-bit millisecond timestamp
/// leads the string, so an ID taken in the same (or an earlier) millisecond as the previous one gets the previous millisecond + 1.
/// Thread-safe.
/// </summary>
internal sealed class OperationIdGenerator(TimeProvider time)
{
    private readonly Lock _gate = new();
    private long _lastMilliseconds = long.MinValue;

    public Guid Next()
    {
        lock (_gate)
        {
            var now = time.GetUtcNow().ToUnixTimeMilliseconds();
            if (now <= _lastMilliseconds)
            {
                now = _lastMilliseconds + 1;
            }

            _lastMilliseconds = now;
            return Guid.CreateVersion7(DateTimeOffset.FromUnixTimeMilliseconds(now));
        }
    }
}
