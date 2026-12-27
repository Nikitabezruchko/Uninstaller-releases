using Uninstaller.App.Localization;
using Uninstaller.Core.Programs;

namespace Uninstaller.App.Screens.Programs;

/// <summary>Texts of a list row (F-022 FR-3, FR-5, FR-6). Binary units; the decimal separator and unit names follow the interface language.</summary>
public static class RowFormatter
{
    public const string Unknown = "—";

    private const double Kb = 1024;
    private const double Mb = 1024 * 1024;
    private const double Gb = 1024 * 1024 * 1024;

    /// <summary>"…" while the folder is being measured, "—" when unknown, "≥ X" for a lower bound, X otherwise.</summary>
    public static string Size(ProgramData data, ILocalizer l)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(l);
        if (data.SizeState == SizeState.Calculating)
        {
            return "…";
        }

        if (data.SizeBytes is not >= 0)
        {
            return Unknown;
        }

        var bytes = data.SizeBytes.Value;

        var text = Bytes(bytes, l);
        return data.SizeState == SizeState.AtLeast ? "≥ " + text : text;
    }

    /// <summary>F-022 FR-5: below 1 MB whole KB (at least 1 KB for a non-zero size); below 1 GB MB with one decimal; else GB with one decimal.</summary>
    public static string Bytes(long bytes, ILocalizer l)
    {
        ArgumentNullException.ThrowIfNull(l);
        var culture = l.Culture;
        if (bytes < Mb)
        {
            var kb = Math.Round(bytes / Kb, MidpointRounding.AwayFromZero);
            if (bytes > 0 && kb < 1)
            {
                kb = 1;
            }

            if (kb < 1024)
            {
                return kb.ToString("0", culture) + " " + l["Size.KB"];
            }
        }

        var mb = Math.Round(bytes / Mb, 1, MidpointRounding.AwayFromZero);
        if (mb < 1000 && bytes < Gb)
        {
            return mb.ToString("0.0", culture) + " " + l["Size.MB"];
        }

        return Math.Round(bytes / Gb, 1, MidpointRounding.AwayFromZero).ToString("0.0", culture) + " " + l["Size.GB"];
    }

    public static string Date(ProgramData data, ILocalizer l)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(l);
        return data.InstallDate is { } date ? l.FormatDate(date.ToDateTime(TimeOnly.MinValue)) : Unknown;
    }

    /// <summary>Badges in the order of F-022 FR-3: launcher, anti-cheat, 32-bit, new, not on disk.</summary>
    public static IReadOnlyList<RowBadge> Badges(ProgramTraits traits, ILocalizer l)
    {
        ArgumentNullException.ThrowIfNull(l);
        if ((traits & (ProgramTraits.Launcher | ProgramTraits.AntiCheat | ProgramTraits.Is32Bit | ProgramTraits.New | ProgramTraits.Broken)) == 0)
        {
            return [];
        }

        var badges = new List<RowBadge>(5);
        if (traits.HasFlag(ProgramTraits.Launcher))
        {
            badges.Add(new RowBadge(l["Badge.Launcher"], false));
        }

        if (traits.HasFlag(ProgramTraits.AntiCheat))
        {
            badges.Add(new RowBadge(l["Badge.AntiCheat"], false));
        }

        if (traits.HasFlag(ProgramTraits.Is32Bit))
        {
            badges.Add(new RowBadge(l["Badge.X86"], false));
        }

        if (traits.HasFlag(ProgramTraits.New))
        {
            badges.Add(new RowBadge(l["Badge.New"], false));
        }

        if (traits.HasFlag(ProgramTraits.Broken))
        {
            badges.Add(new RowBadge(l["Badge.Missing"], true));
        }

        return badges;
    }
}

/// <summary>A pill of a row; <paramref name="IsWarning"/> — the "not on disk" look.</summary>
public sealed record RowBadge(string Text, bool IsWarning);
