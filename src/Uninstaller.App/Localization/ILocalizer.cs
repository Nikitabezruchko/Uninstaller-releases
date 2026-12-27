using System.ComponentModel;
using System.Globalization;

namespace Uninstaller.App.Localization;

/// <summary>UI strings and culture-aware formatting for ViewModels (F-006 FR-2, FR-5–FR-9). Never does I/O.</summary>
public interface ILocalizer : INotifyPropertyChanged
{
    /// <summary>ru-RU or en-US (CultureInfo.GetCultureInfo: no user overrides).</summary>
    CultureInfo Culture { get; }

    /// <summary>The string of the selected language, the English one if missing there, "[key]" if missing everywhere.</summary>
    string this[string key] { get; }

    /// <summary>The template with arguments; a placeholder/argument count mismatch returns the template as is (FR-11).</summary>
    string Format(string key, params object?[] args);

    /// <summary>key.One / key.Few / key.Many by the plural rule of the language; "{0}" is the count.</summary>
    string Plural(string key, long count);

    /// <summary>"Enum.&lt;Type&gt;.&lt;Value&gt;".</summary>
    string FormatEnum<T>(T value)
        where T : struct, Enum;

    /// <summary>Base 1024, B..TB, one decimal from KB up ("1,5 ГБ" / "1.5 GB"); negative — "—".</summary>
    string FormatSize(long bytes);

    /// <summary>Short date pattern of the culture.</summary>
    string FormatDate(DateTime value);

    /// <summary>Short date + short time patterns of the culture.</summary>
    string FormatDateTime(DateTime value);
}
