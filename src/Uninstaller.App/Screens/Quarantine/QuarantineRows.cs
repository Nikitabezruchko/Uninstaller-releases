using CommunityToolkit.Mvvm.ComponentModel;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Programs;
using Uninstaller.Core.Quarantine;

namespace Uninstaller.App.Screens.Quarantine;

/// <summary>P-94: the heading of the upper block of the list (what is held in quarantine).</summary>
public sealed class QuarantineHeldHeading;

/// <summary>P-94: the heading of the lower block of the list (what was restored).</summary>
public sealed class QuarantineRestoredHeading;

/// <summary>
/// One row of the list (F-043 FR-3): a record as seen by one of the two blocks (P-94) - only the items of that block. Texts are
/// computed from the manifest data and the current language; never from a disk.
/// </summary>
public sealed class QuarantineRecordRow(QuarantineRecord record, bool isLive, ILocalizer l, bool isRestored = false) : ObservableObject
{
    public QuarantineRecord Record { get; } = record;

    /// <summary>The row of the "Restored" block.</summary>
    public bool IsRestored { get; } = isRestored;

    /// <summary>The items this row shows and acts on.</summary>
    public IReadOnlyList<QuarantineItem> Items { get; } = QuarantineActionRules.ItemsOf(record, isRestored);

    public bool IsLive { get; } = isLive;

    public RecordBlock Block { get; } = QuarantineActionRules.BlockOf(record, isLive);

    public string Name => Record.Header?.Info.Program.Name is { Length: > 0 } name ? name : l["Quarantine.UnknownProgram"];

    public string? Version => Record.Header?.Info.Program.Version;

    /// <summary>The letter tile of the program, the same as in the program list.</summary>
    public string Letter => PlaceholderTile.For(Name).Letter;

    public int TileIndex => PlaceholderTile.For(Name).Index;

    public string DateText => Record.Header is { } header ? l.FormatDateTime(header.StartedUtc.LocalDateTime) : l["Quarantine.NoDate"];

    /// <summary>For restored items empty rather than "0 B": registry entries and the like have no size.</summary>
    public string SizeText => !IsRestored ? l.FormatSize(Record.TotalBytes)
        : Items.Sum(i => Math.Max(0, i.SizeBytes)) is > 0 and var size ? l.FormatSize(size) : "";

    public int ItemCount => Items.Count;

    public string ItemsText => l.Plural("Quarantine.Items", ItemCount);

    /// <summary>Why the actions are off, or null.</summary>
    public string? BlockText => Block == RecordBlock.None ? null : l["Quarantine.Block." + Block];

    public IReadOnlyList<string> Badges
    {
        get
        {
            var badges = new List<string>();
            if ((Record.Flags & (QuarantineRecordFlags.Damaged | QuarantineRecordFlags.NoHeader)) != 0)
            {
                badges.Add(l["Quarantine.Badge.Damaged"]);
            }

            if (Record.Flags.HasFlag(QuarantineRecordFlags.Untrusted))
            {
                badges.Add(l["Quarantine.Badge.Untrusted"]);
            }

            if (Record.Flags.HasFlag(QuarantineRecordFlags.IncompatibleVersion))
            {
                badges.Add(l["Quarantine.Badge.Incompatible"]);
            }

            if (Items.Any(i => i.State == QuarantineItemState.PendingReboot))
            {
                badges.Add(l["Quarantine.Badge.PendingReboot"]);
            }

            if (IsLive)
            {
                badges.Add(l["Quarantine.Badge.InProgress"]);
            }

            return badges;
        }
    }

    public void RefreshTexts() => OnPropertyChanged(string.Empty);
}

/// <summary>One item of the inspector (F-043 FR-4, FR-5, FR-6). Paths are plain text: the slot is never read or opened (P-18 О-3).</summary>
public sealed partial class QuarantineItemRow : ObservableObject
{
    private readonly ILocalizer _l;
    private readonly Action<QuarantineItemRow>? _toggled;
    private bool _suppress;

    public QuarantineItemRow(QuarantineItem item, bool recordBlocked, ILocalizer l, Action<QuarantineItemRow>? toggled = null)
    {
        Item = item;
        RecordBlocked = recordBlocked;
        _l = l;
        _toggled = toggled;
    }

    public QuarantineItem Item { get; }

    public bool RecordBlocked { get; }

    public bool CanRestore => !RecordBlocked && QuarantineActionRules.CanRestore(Item);

    public bool CanPurge => !RecordBlocked && QuarantineActionRules.CanPurge(Item);

    /// <summary>P-94: "remove again" takes a restored item.</summary>
    public bool CanRequarantine => !RecordBlocked && Item.State == QuarantineItemState.Restored;

    /// <summary>Checking is allowed for an item the record's actions can reach (restore, purge or "remove again").</summary>
    public bool CanCheck => CanRestore || CanPurge || CanRequarantine;

    [ObservableProperty]
    private bool _isChecked;

    /// <summary>FR-6: checked only because a nested key is checked ("selected also the parent key").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoteText))]
    private bool _isAuto;

    public string KindText => _l.FormatEnum(Item.Kind);

    public string SourceText => Item.ValueName is { Length: > 0 } name ? Item.Source + "  [" + name + "]"
        : Item.Kind == QuarantineItemKind.FirewallRule && Item.Data.TryGetValue("rules", out var rules) // P-105
            ? $"{Item.Source}  ({_l.Format("Firewall.RuleCount", rules)})"
            : Item.Source;

    public string SizeText => Item.State == QuarantineItemState.Restored && Item.SizeBytes <= 0 ? "" : _l.FormatSize(Item.SizeBytes);

    public string StateText => _l.FormatEnum(Item.State);

    public string DetailsText => string.Join(" · ", new[] { KindText, SizeText, StateText }.Where(t => t.Length > 0));

    /// <summary>The reason of the last outcome (a code from the manifest, localized when known).</summary>
    public string? ReasonText => Item.ReasonCode is { Length: > 0 } code ? ReasonTexts.Of(_l, code) : null;

    /// <summary>The visible reason an item cannot be acted on (FR-5), or null.</summary>
    public string? DisabledText => RecordBlocked ? null : CanCheck ? null : _l["Quarantine.ItemState." + Item.State];

    public string? NoteText => IsAuto ? _l["Quarantine.ParentKeyAlso"] : null;

    public void RefreshTexts() => OnPropertyChanged(string.Empty);

    /// <summary>Sets the mark without notifying the screen (the screen applies the FR-6 rules itself).</summary>
    internal void SetChecked(bool value, bool auto)
    {
        _suppress = true;
        try
        {
            IsChecked = value;
            IsAuto = value && auto;
        }
        finally
        {
            _suppress = false;
        }
    }

    partial void OnIsCheckedChanged(bool value)
    {
        if (!_suppress)
        {
            IsAuto = false; // any change by the user makes the mark explicit (or removes it)

            _toggled?.Invoke(this);
        }
    }
}

/// <summary>Localized text of a reason/rule code; an unknown code is shown as it is (a diagnostic, never an empty cell).</summary>
internal static class ReasonTexts
{
    public static string Of(ILocalizer l, string code)
    {
        foreach (var candidate in Candidates(code))
        {
            var text = l["Quarantine.Reason." + candidate];
            if (candidate != "Other" && !(text.StartsWith('[') && text.EndsWith(']')))
            {
                return text;
            }
        }

        return l.Format("Quarantine.Reason.Other", code);
    }

    private static IEnumerable<string> Candidates(string code)
    {
        yield return code;
        var dot = code.IndexOf('.', StringComparison.Ordinal);
        if (dot > 0)
        {
            yield return code[..dot];
        }
    }
}
