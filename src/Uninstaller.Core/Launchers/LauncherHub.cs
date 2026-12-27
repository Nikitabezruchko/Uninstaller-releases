using System.Collections.Concurrent;

namespace Uninstaller.Core.Launchers;

/// <summary>
/// F-068: the registered providers and the result of their last successful scan. Written by <see cref="LauncherProgramSource"/>,
/// read by the anchor contributor and the uninstall method. Thread-safe. Adding a provider = one DI registration.
/// </summary>
public sealed class LauncherHub
{
    private readonly Dictionary<string, ILauncherProvider> _providers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LauncherScan> _scans = new(StringComparer.Ordinal);

    public LauncherHub(IEnumerable<ILauncherProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        foreach (var provider in providers)
        {
            if (string.IsNullOrWhiteSpace(provider.Id) || !provider.Id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
                || !_providers.TryAdd(provider.Id, provider))
            {
                throw new ArgumentException($"The launcher provider id '{provider.Id}' is empty or duplicated.", nameof(providers));
            }
        }
    }

    public IReadOnlyCollection<ILauncherProvider> Providers => _providers.Values;

    public ILauncherProvider? Provider(string launcherId) => _providers.GetValueOrDefault(launcherId);

    internal void Update(string launcherId, LauncherScan scan) => _scans[launcherId] = scan;

    /// <summary>The last successful scan; null if none yet.</summary>
    public LauncherScan? LastScan(string launcherId) => _scans.GetValueOrDefault(launcherId);

    public LauncherGame? FindGame(string launcherId, string gameId) =>
        LastScan(launcherId)?.Games?.FirstOrDefault(g => string.Equals(g.Id, gameId, StringComparison.Ordinal));
}
