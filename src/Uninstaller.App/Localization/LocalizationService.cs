using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.Localization;

/// <summary>
/// The localizer of the application (F-006): strings from Strings.resx (English) and Strings.*.resx kept in memory, language switched at
/// run time — <see cref="PropertyChanged"/>("Item[]") refreshes every <see cref="LocExtension"/> binding.
/// </summary>
public sealed partial class LocalizationService : ILocalizer
{
    private const string MissingSizeText = "—";
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");
    private static readonly string[] SizeUnits = ["Size.B", "Size.KB", "Size.MB", "Size.GB", "Size.TB"];

    private readonly ResourceManager _resources;
    private readonly ConcurrentDictionary<string, bool> _reportedMissing = new(StringComparer.Ordinal);
    private volatile CultureInfo _culture = English;
    private volatile ILogger _logger;

    public LocalizationService(ResourceManager resources, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(logger);
        _resources = resources;
        _logger = logger;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Used by {l:Loc} and registered in DI as ILocalizer; English until <see cref="Apply"/>.</summary>
    public static LocalizationService Shared { get; } =
        new(new ResourceManager("Uninstaller.App.Localization.Strings", typeof(LocalizationService).Assembly), NullLogger.Instance);

    public CultureInfo Culture => _culture;

    public string this[string key]
    {
        get
        {
            ArgumentNullException.ThrowIfNull(key);

            // The ResourceManager falls back to the neutral (English) resources by itself (FR-10).
            var value = _resources.GetString(key, _culture);
            if (value is not null)
            {
                return value;
            }

            if (_reportedMissing.TryAdd(key, true))
            {
                _logger.LogWarning("Localization: no string for key {Key}.", key);
            }

            return "[" + key + "]";
        }
    }

    /// <summary>Attaches the application logger (startup); until then warnings go nowhere.</summary>
    public void SetLogger(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>Switches the language: culture, thread defaults, and a refresh of every string (Item[]).</summary>
    public void Apply(AppLanguage language)
    {
        var culture = CultureOf(language);
        _culture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Culture)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
    }

    private static CultureInfo CultureOf(AppLanguage language) => language switch
    {
        AppLanguage.Ru => CultureInfo.GetCultureInfo("ru-RU"),
        AppLanguage.De => CultureInfo.GetCultureInfo("de-DE"),
        AppLanguage.Es => CultureInfo.GetCultureInfo("es-ES"),
        AppLanguage.Fr => CultureInfo.GetCultureInfo("fr-FR"),
        AppLanguage.Uk => CultureInfo.GetCultureInfo("uk-UA"),
        _ => English,
    };

    public string Format(string key, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var template = this[key];
        var expected = PlaceholderCount(template);
        if (expected != args.Length)
        {
            _logger.LogWarning("Localization: {Key} expects {Expected} argument(s), got {Actual}.", key, expected, args.Length);
            return template;
        }

        try
        {
            return string.Format(_culture, template, args);
        }
        catch (FormatException e)
        {
            _logger.LogWarning(e, "Localization: {Key} is not a valid template.", key);
            return template;
        }
    }

    public string Plural(string key, long count)
    {
        var form = PluralForm(_culture, count);
        return Format($"{key}.{form}", count);
    }

    public string FormatEnum<T>(T value)
        where T : struct, Enum => this[$"Enum.{typeof(T).Name}.{value}"];

    public string FormatSize(long bytes)
    {
        if (bytes < 0)
        {
            _logger.LogWarning("Localization: negative size {Bytes}.", bytes);
            return MissingSizeText;
        }

        if (bytes < 1024)
        {
            return bytes.ToString(_culture) + " " + this[SizeUnits[0]];
        }

        var value = (double)bytes;
        var unit = 0;
        while (unit < SizeUnits.Length - 1 && Math.Round(value, 1) >= 1024)
        {
            value /= 1024;
            unit++;
        }

        return value.ToString("0.0", _culture) + " " + this[SizeUnits[unit]];
    }

    public string FormatDate(DateTime value) => value.ToString("d", _culture);

    public string FormatDateTime(DateTime value) => value.ToString("g", _culture);

    /// <summary>One / Few / Many: ru, uk — 1, 21 / 2–4, 22–24 / the rest (11–14 included); fr — 0, 1 / the rest; others — 1 / the rest.</summary>
    private static string PluralForm(CultureInfo culture, long count)
    {
        var n = Math.Abs(count % 100);
        if (culture.TwoLetterISOLanguageName is not ("ru" or "uk"))
        {
            return count == 1 || (count == 0 && culture.TwoLetterISOLanguageName == "fr") ? "One" : "Many";
        }

        return (n % 10, n) switch
        {
            (1, not 11) => "One",
            (2 or 3 or 4, not (12 or 13 or 14)) => "Few",
            _ => "Many",
        };
    }

    /// <summary>Highest placeholder index + 1 ("{{" escapes are not placeholders).</summary>
    private static int PlaceholderCount(string template)
    {
        var max = -1;
        foreach (Match match in PlaceholderPattern().Matches(template))
        {
            if (match.Groups[1].Success)
            {
                max = Math.Max(max, int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
            }
        }

        return max + 1;
    }

    [GeneratedRegex(@"\{\{|\}\}|\{(\d+)[^}]*\}")]
    private static partial Regex PlaceholderPattern();
}
