using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Programs;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Inspect;
using Uninstaller.Core.Uninstall;
using Wpf.Ui.Controls;

namespace Uninstaller.App.Screens.Inspector;

/// <summary>F-025 FR-2…FR-4: an immutable snapshot of the texts of the inspector for one program. Pure: no I/O.</summary>
/// <param name="BadgeKey">Resource key of the status pill.</param>
/// <param name="FolderText">The install folder in full ("—" when none).</param>
/// <param name="FolderFull">The full text of the folder for the tooltip; null when none.</param>
public sealed record InspectorFacts(
    string BadgeKey,
    string Badge,
    string Name,
    string? Publisher,
    IReadOnlyList<InspectorMetric> Metrics,
    string FolderText,
    string? FolderFull,
    string? Signature = null)
{

    /// <summary>The letter tile shown while the program has no icon; the same as in the list.</summary>
    public string Letter => PlaceholderTile.For(Name).Letter;

    public int TileIndex => PlaceholderTile.For(Name).Index;

    public static InspectorFacts From(InstalledProgram program, ILocalizer l, InstallerInfo? info = null, ProgramInsight? insight = null, DateTimeOffset now = default)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(l);
        var data = program.Data;
        var badgeKey = BadgeKeyOf(program);
        var metrics = new List<InspectorMetric>
        {
            new(l["Inspector.Metric.Version"], string.IsNullOrWhiteSpace(data.Version) ? RowFormatter.Unknown : data.Version, SymbolRegular.Tag24),
            new(l["Inspector.Metric.Size"], RowFormatter.Size(data, l), SymbolRegular.Database24),
            new(l["Inspector.Metric.Date"], RowFormatter.Date(data, l), SymbolRegular.CalendarLtr24),
            new(l["Inspector.Metric.Installer"], l[data.InstallerType switch
            {
                InstallerType.Msi => "Inspector.Installer.Msi",
                InstallerType.Store => "Inspector.Installer.Store",
                InstallerType.Scoop => "Inspector.Installer.Scoop",
                InstallerType.Chocolatey => "Inspector.Installer.Chocolatey",
                _ => "Inspector.Installer." + (info?.Family ?? InstallerFamily.Unknown),
            }], SymbolRegular.Box24),
        };

        if (insight is not null)
        {
            metrics.Insert(3, new(l["Inspector.Metric.LastUsed"], Ago(insight.LastUsedUtc, now, l), SymbolRegular.Clock24));
        }

        if (data.InstallerType == InstallerType.Msi)
        {
            metrics.Add(new(l["Inspector.Metric.Msi"], l[data.MsiState switch
            {
                MsiRegistration.Registered => "Inspector.Msi.Registered",
                MsiRegistration.NotRegistered => "Inspector.Msi.NotRegistered",
                _ => "Inspector.Msi.NotChecked",
            }], SymbolRegular.Info24));
        }

        var full = data.InstallLocation is { } location && !string.IsNullOrWhiteSpace(location.Value) ? location.Value.Trim() : null;
        return new InspectorFacts(
            badgeKey,
            l[badgeKey],
            program.DisplayName,
            string.IsNullOrWhiteSpace(data.Publisher) ? null : data.Publisher,
            metrics,
            full is null ? RowFormatter.Unknown : full,
            full,
            insight is not { SignatureChecked: true } ? null
                : insight.Signer is null ? l["Inspector.Signature.None"]
                : string.Format(System.Globalization.CultureInfo.CurrentCulture, l["Inspector.Signature.By"], insight.Signer));
    }

    private static string Ago(DateTimeOffset? last, DateTimeOffset now, ILocalizer l)
    {
        if (last is not { } when)
        {
            return RowFormatter.Unknown;
        }

        var days = (now.ToLocalTime().Date - when.ToLocalTime().Date).Days;
        var (key, count) = days switch
        {
            <= 0 => ("Today", 0),
            1 => ("Yesterday", 0),
            < 31 => ("Days", days),
            < 365 => ("Months", days / 30),
            _ => ("Years", days / 365),
        };
        return string.Format(System.Globalization.CultureInfo.CurrentCulture, l["Inspector.Ago." + key], count);
    }

    /// <summary>First applicable: not on disk, system, hidden, Store, an ordinary program.</summary>
    public static string BadgeKeyOf(InstalledProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (program.PathState == InstallPathState.Missing || (program.Traits & ProgramTraits.Broken) != 0)
        {
            return "Inspector.Badge.Missing";
        }

        if ((program.Traits & ProgramTraits.System) != 0)
        {
            return "Inspector.Badge.System";
        }

        if ((program.Traits & ProgramTraits.Hidden) != 0)
        {
            return "Inspector.Badge.Hidden";
        }

        return program.Data.InstallerType == InstallerType.Store ? "Inspector.Badge.Store" : "Inspector.Badge.Program";
    }
}

/// <summary>A cell of the metrics grid.</summary>
public sealed record InspectorMetric(string Label, string Value, SymbolRegular Icon = SymbolRegular.Empty)
{
    public static implicit operator InspectorMetric((string Label, string Value) pair) => new(pair.Label, pair.Value);
}
