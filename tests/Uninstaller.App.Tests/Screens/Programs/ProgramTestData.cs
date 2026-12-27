using System.Collections.Immutable;
using System.Resources;
using Microsoft.Extensions.Logging.Abstractions;
using Uninstaller.App.Localization;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.Tests.Screens.Programs;

/// <summary>Programs, snapshots and localizers for the list tests.</summary>
internal static class ProgramTestData
{
    public static InstalledProgram P(
        string id, string name, string? publisher = null, long? size = null, DateOnly? date = null, ProgramTraits traits = ProgramTraits.None,
        SizeState sizeState = SizeState.None, string? icon = null) =>
        new(
            new ProgramId(id), name, "registry",
            new ProgramData
            {
                DisplayName = name,
                Publisher = publisher,
                SizeBytes = size,
                SizeState = sizeState,
                InstallDate = date,
                DisplayIcon = icon is null ? null : new RegText(icon, false),
                KeyName = id,
            },
            [id], traits, InstallPathState.NoPaths);

    public static CatalogSnapshot Snapshot(long version, params InstalledProgram[] programs) =>
        new(version, [.. programs.OrderBy(p => p.Id.Value, StringComparer.Ordinal)], ImmutableDictionary<string, SourceStatus>.Empty.Add("registry", new SourceStatus(SourceState.Loaded, null)));

    public static CatalogSnapshot Snapshot(long version, IEnumerable<InstalledProgram> programs) => Snapshot(version, programs.ToArray());

    public static LocalizationService Localizer(AppLanguage language)
    {
        var service = new LocalizationService(new ResourceManager("Uninstaller.App.Localization.Strings", typeof(LocalizationService).Assembly), NullLogger.Instance);
        service.Apply(language);
        return service;
    }

    public static ProgramRecord Record(string id, string name, string? publisher = null, long? size = null, DateOnly? date = null) =>
        new(new ProgramId(id), "registry", null, 0, new ProgramData { DisplayName = name, Publisher = publisher, SizeBytes = size, InstallDate = date, KeyName = id }, [id]);

    /// <summary>The best of <paramref name="attempts"/> runs (a timing test must not fail on one slow run).</summary>
    public static TimeSpan Best(int attempts, Action action)
    {
        var best = TimeSpan.MaxValue;
        for (var i = 0; i < attempts; i++)
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            action();
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (elapsed < best)
            {
                best = elapsed;
            }
        }

        return best;
    }
}
