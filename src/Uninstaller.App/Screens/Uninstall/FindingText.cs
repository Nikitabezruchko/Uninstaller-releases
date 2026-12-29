using Uninstaller.App.Localization;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Wpf.Ui.Controls;

namespace Uninstaller.App.Screens.Uninstall;

/// <summary>Texts of findings and removal results (F-059 FR-5, FR-7; F-061 FR-9). Pure: no I/O.</summary>
public static class FindingText
{
    /// <summary>The full path or key of what would be removed.</summary>
    public static string Name(FindingTarget target, ILocalizer l) => target switch
    {
        FileSystemTarget file => file.Path.Value,
        RegistryKeyTarget key => Key(key.Key),
        RegistryValueTarget value => Key(value.Key) + " → " + (value.ValueName.Length == 0 ? l["Results.DefaultValue"] : value.ValueName),
        AssociationResetTarget reset => Key(reset.ExtensionKey) + " → " + reset.ProgId,
        ServiceTarget service => service.ServiceName,
        ScheduledTaskTarget task => task.TaskPath,
        FirewallRuleTarget rule => rule.RuleId,
        _ => target.ToString() ?? string.Empty,
    };

    public static SymbolRegular Symbol(FindingTarget target) => target switch
    {
        FileSystemTarget { IsDirectory: true } => SymbolRegular.Folder24,
        FileSystemTarget => SymbolRegular.Document24,
        RegistryKeyTarget => SymbolRegular.Key24,
        RegistryValueTarget => SymbolRegular.NumberSymbol24,
        _ => SymbolRegular.Settings24,
    };

    /// <summary>The text of an evidence code; a code without a resource gives the general text (F-059 AC-17).</summary>
    public static string Evidence(EvidenceKind kind, ILocalizer l)
    {
        var key = $"Evidence.{kind}";
        var text = l[key];
        return text == "[" + key + "]" ? l["Evidence.Unknown"] : text;
    }

    public static string Evidence(Evidence evidence, ILocalizer l)
    {
        var text = Evidence(evidence.Kind, l);
        string[] keys =
        [
            EvidenceDataKeys.Name, EvidenceDataKeys.Tokens, EvidenceDataKeys.ValueName, EvidenceDataKeys.Root,
            EvidenceDataKeys.Exe, EvidenceDataKeys.ProductCode, EvidenceDataKeys.PackageFamilyName,
        ];
        var data = keys.Select(k => evidence.Data.GetValueOrDefault(k)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        text = data is null ? text : $"{text}: {data}";
        if (evidence.Data.TryGetValue(EvidenceDataKeys.FirewallRuleCount, out var rules)) // P-105
        {
            text = $"{text} ({l.Format("Firewall.RuleCount", rules)})";
        }

        return evidence.Data.ContainsKey(EvidenceDataKeys.OneDrive) ? $"{text} ({l["Results.Saves.OneDrive"]})" : text; // F-071 FR-7
    }

    /// <summary>Records without a name of their own carry a service id; the user sees the launcher instead.</summary>
    private static string OwnerName(string name)
    {
        const string roots = "launcher-roots:";
        if (name.StartsWith(roots, StringComparison.Ordinal) && name.Length > roots.Length)
        {
            return char.ToUpperInvariant(name[roots.Length]) + name[(roots.Length + 1)..];
        }

        return name.StartsWith("Steam App ", StringComparison.Ordinal) ? "Steam" : name;
    }

    public static string Skip(SkipReason reason, ILocalizer l) => reason.Kind switch
    {
        SkipReasonKind.PossiblyOwnedByOtherProgram => l.Format("Results.Skip.OtherProgram", string.Join(", ", reason.Programs.Select(p => OwnerName(p.DisplayName)).Distinct(StringComparer.OrdinalIgnoreCase))),
        SkipReasonKind.AntiCheatInUse or SkipReasonKind.AntiCheatCannotVerify =>
            l.Format($"Results.Skip.{reason.Kind}", reason.Data.GetValueOrDefault(EvidenceDataKeys.Program) ?? string.Empty), // F-070: the program
        _ => l[$"Results.Skip.{reason.Kind}"],
    };

    /// <summary>A reason code of F-049 ("S-05", "Busy", …) in words; an unknown code is shown as it is.</summary>
    public static string RemovalReason(string? code, ILocalizer l)
    {
        var key = $"Removal.Reason.{code}";
        var text = l[key];
        return text == "[" + key + "]" ? l.Format("Removal.Reason.Other", code ?? string.Empty) : text;
    }

    private static string Key(RegistryPath key)
    {
        var hive = key.Hive switch
        {
            RegistryHive.LocalMachine => "HKLM",
            RegistryHive.CurrentUser => "HKCU",
            _ => key.Hive.ToString(),
        };
        return $@"{hive}\{key.PhysicalSubKey}"; // the physical form: WOW6432Node is visible
    }
}
