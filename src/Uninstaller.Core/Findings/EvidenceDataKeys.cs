namespace Uninstaller.Core.Findings;

/// <summary>Keys of <see cref="Evidence.Data"/> (raw values for localized text, F-059).</summary>
public static class EvidenceDataKeys
{
    public const string Root = "root";
    public const string Exe = "exe";
    public const string ProductCode = "productCode";
    public const string PackageFamilyName = "packageFamilyName";
    public const string Name = "name";
    public const string Tokens = "tokens";
    public const string ValueName = "valueName";

    /// <summary>F-030 FR-5: normalized paths from the values of a key, '\n'-separated ('\n' is not allowed in Windows names).</summary>
    public const string ReferencedPaths = "paths";

    /// <summary>F-031: how the referenced path is read on re-check. Absent — from the value data (F-030); <see cref="BindingName"/> —
    /// from the value NAME (SharedDLLs, MuiCache, Compatibility Assistant); <see cref="BindingAll"/> — a list in the data, EVERY directory must match (App Paths).</summary>
    public const string Binding = "binding";

    /// <summary>F-035 FR-6: the normalized target path stored in the shortcut when it was found; compared with a fresh read.</summary>
    public const string ShortcutTarget = "target";

    /// <summary>F-034 FR-3: where the paired source of a StartupApproved mark lives — the physical sub key of Run/Run32, or the full
    /// path of the .lnk in the Startup folder. Re-derived and compared on re-check.</summary>
    public const string SourceLocation = "source";

    /// <summary>F-034 FR-4: the mark's type code and bytes at the search (hex); the mark is removed only while they are unchanged.</summary>
    public const string MarkBytes = "markBytes";

    /// <summary>F-034 FR-1 (informational: the re-check reads a Run/RunOnce value strictly by its key): the value is a command line; its executable is read by the strict rule (one unambiguous exe).</summary>
    public const string BindingCommand = "command";

    /// <summary>F-036: the ProgID a file extension points to (the expected value of the association reset).</summary>
    public const string ProgId = "progId";

    /// <summary>F-036 FR-3a: "1" — the ProgID no longer exists; the ownership was proved by the chain captured before the uninstall.</summary>
    public const string RemovedProgId = "removedProgId";

    /// <summary>F-032 FR-5: the raw start command (ImagePath) of the service at the search; the re-check compares a fresh read with it.</summary>
    public const string ServiceCommand = "serviceCommand";

    /// <summary>F-033 FR-5: the raw Path of the Exec action at the search; the re-check compares a fresh read with it.</summary>
    public const string TaskCommand = "taskCommand";

    /// <summary>F-033 FR-5: the raw arguments of the action at the search (may be empty).</summary>
    public const string TaskArguments = "taskArguments";

    /// <summary>F-033 FR-5: the position of the action in the task (0-based).</summary>
    public const string TaskIndex = "taskIndex";

    /// <summary>F-037 FR-5: the raw application path of the rule at the search; the re-check compares a fresh read with it.</summary>
    public const string FirewallApplication = "firewallApplication";

    /// <summary>F-037 FR-5: the direction of the rule at the search ("In" / "Out").</summary>
    public const string FirewallDirection = "firewallDirection";

    /// <summary>F-037 FR-5: the action of the rule at the search ("Allow" / "Block").</summary>
    public const string FirewallAction = "firewallAction";

    /// <summary>F-052 AC-2: the profile mask of the rule at the search (a changed profile is another rule).</summary>
    public const string FirewallProfiles = "firewallProfiles";

    /// <summary>F-052 AC-2: the enabled state of the rule at the search ("Enabled" / "Disabled").</summary>
    public const string FirewallEnabled = "firewallEnabled";

    /// <summary>P-105: several rules share the name: every one of them (application, direction, action, profiles, state), as written by
    /// <c>FirewallLocations</c>. Absent for a single rule.</summary>
    public const string FirewallRules = "firewallRules";

    /// <summary>P-105: how many rules share the name (shown to the user). Absent for a single rule.</summary>
    public const string FirewallRuleCount = "firewallRuleCount";

    /// <summary>F-071 FR-7: "1" when the saves lie inside a OneDrive folder (deleting them is synchronized to the cloud).</summary>
    public const string OneDrive = "oneDrive";

    /// <summary>F-072: the AppID of the target (decimal) from steam_appid.txt.</summary>
    public const string SteamAppId = "steamAppId";

    /// <summary>F-070: id of the anti-cheat entry of the catalog.</summary>
    public const string AntiCheat = "antiCheat";

    /// <summary>F-070: the marker file (relative to the root of the target) that proves the target used the anti-cheat.</summary>
    public const string Marker = "marker";

    /// <summary>F-070: the name of a program / game in a skip reason (raw catalog name).</summary>
    public const string Program = "program";

    /// <summary>The root of the target looks like a folder of many programs (<see cref="Anchors.RootTrust.Shared"/>): no evidence covers its contents (S-10).</summary>
    public const string SharedFolder = "sharedFolder";

    public const string BindingName = "name";
    public const string BindingAll = "all";
}
