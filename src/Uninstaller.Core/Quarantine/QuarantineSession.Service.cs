namespace Uninstaller.Core.Quarantine;

public sealed partial class QuarantineSession
{
    /// <summary>
    /// F-050: one service into the quarantine (copy → [stop] → delete). Called by the removal handler of services after F-049's
    /// <c>Recheck</c>; <paramref name="validate"/> repeats the ownership checks on every fresh read (S-03, S-05, S-06, S-14).
    /// Once started, the item runs to its outcome (indivisible, S-14); cancellation applies between items.
    /// </summary>
    internal Task<ServiceQuarantineResult> QuarantineServiceChecked(
        Abstractions.IServiceManager services, string name, Func<Abstractions.ServiceDetails, string?> validate, TimeSpan stopTimeout,
        TimeSpan goneTimeout)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(validate);
        return ServiceQuarantine.RunAsync(this, services, Files, name, validate, stopTimeout, goneTimeout);
    }
}
