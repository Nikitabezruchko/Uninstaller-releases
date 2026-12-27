using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Programs.Registry;

/// <summary>
/// F-016: reads the Uninstall keys of HKLM 64, HKLM 32 and HKCU (the HKCU 32-bit view is the same physical key and is not read).
/// Read-only. Runs off the caller's thread (ADR-002); the physical views are read in parallel; cancellation gives no partial result.
/// </summary>
public sealed class RegistryUninstallReader(IRegistry registry, TimeProvider time, ILogger<RegistryUninstallReader> log)
{
    private static readonly (RegistryHive Hive, RegistryView View)[] Views =
    [
        (RegistryHive.LocalMachine, RegistryView.Registry64),
        (RegistryHive.LocalMachine, RegistryView.Registry32),
        (RegistryHive.CurrentUser, RegistryView.Registry64),
        (RegistryHive.CurrentUser, RegistryView.Registry32),
    ];

    public Task<RegistryUninstallResult> ReadAsync(CancellationToken ct) => Task.Run(() => ReadCoreAsync(ct), ct);

    private async Task<RegistryUninstallResult> ReadCoreAsync(CancellationToken ct)
    {
        var maxDate = DateOnly.FromDateTime(time.GetLocalNow().DateTime).AddDays(1);
        var tasks = Views.Select(v => IsAlias(v.Hive, v.View)
            ? Task.FromResult(new ViewResult(new ViewReadStatus(v.Hive, v.View, ViewState.SameAsRegistry64, null, 0), []))
            : Task.Run(() => ReadView(v.Hive, v.View, maxDate, ct), ct)).ToArray();
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new RegistryUninstallResult(
            [.. results.SelectMany(r => r.Entries)],
            [.. results.Select(r => r.Status)]);
    }

    /// <summary>A 32-bit view that leads to the same physical key as the 64-bit one (HKCU) — compared by mapping, not by hive name.</summary>
    private static bool IsAlias(RegistryHive hive, RegistryView view)
    {
        if (view == RegistryView.Registry64)
        {
            return false;
        }

        var root = UninstallKeyPaths.For(hive);
        return string.Equals(
            RegistryViewMapping.ToPhysical(hive, RegistryView.Registry32, root),
            RegistryViewMapping.ToPhysical(hive, RegistryView.Registry64, root),
            StringComparison.OrdinalIgnoreCase);
    }

    private ViewResult ReadView(RegistryHive hive, RegistryView view, DateOnly maxDate, CancellationToken ct)
    {
        var root = UninstallKeyPaths.For(hive);
        IReadOnlyList<string> names;
        try
        {
            names = registry.GetSubKeyNames(hive, view, root);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return new ViewResult(new ViewReadStatus(hive, view, ViewState.NoKey, null, 0), []);
        }
        catch (SystemIoException e)
        {
            log.LogWarning(e, "Uninstall key {Hive}[{View}] cannot be listed ({Kind}).", hive, view, e.Kind);
            return new ViewResult(new ViewReadStatus(hive, view, ViewState.Incomplete, $"{e.Kind}: {e.Target}", 0), []);
        }

        var entries = new List<RegistryUninstallEntry>(names.Count);
        var skipped = 0;
        foreach (var name in names.Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (name.Length == 0)
            {
                continue;
            }

            if (ReadEntry(hive, view, root, name, maxDate, out var entry))
            {
                if (entry is not null)
                {
                    entries.Add(entry);
                }
            }
            else
            {
                skipped++;
            }
        }

        return new ViewResult(new ViewReadStatus(hive, view, ViewState.Read, null, skipped), entries);
    }

    /// <summary>False — the key was skipped with a warning (counted); true with a null entry — filtered or already gone (not counted).</summary>
    private bool ReadEntry(RegistryHive hive, RegistryView view, string root, string name, DateOnly maxDate, out RegistryUninstallEntry? entry)
    {
        entry = null;
        var subKey = root + @"\" + name;
        var origin = new UninstallKeyOrigin(hive, view, name);
        HashSet<string> present;
        try
        {
            present = new HashSet<string>(registry.GetValueNames(hive, view, subKey), StringComparer.OrdinalIgnoreCase);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            log.LogDebug("Uninstall key {Path} disappeared while it was being read.", origin.PhysicalPath);
            return true;
        }
        catch (SystemIoException e)
        {
            log.LogWarning(e, "Uninstall key {Path} was skipped ({Kind}).", origin.PhysicalPath, e.Kind);
            return false;
        }

        RegistryValue? Get(string valueName)
        {
            if (!present.Contains(valueName))
            {
                return null;
            }

            try
            {
                return registry.GetValue(hive, view, subKey, valueName);
            }
            catch (SystemIoException e)
            {
                log.LogDebug(e, "Value {Value} of {Path} cannot be read; treated as absent.", valueName, origin.PhysicalPath);
                return null;
            }
        }

        var displayName = UninstallValueParser.ReadString(Get("DisplayName"));
        var uninstall = UninstallValueParser.ReadText(Get("UninstallString"));
        var quiet = UninstallValueParser.ReadText(Get("QuietUninstallString"));
        if (displayName is null && uninstall is null && quiet is null)
        {
            log.LogDebug("Uninstall key {Path} has no name and no uninstall command; not a program.", origin.PhysicalPath);
            return true;
        }

        var installDate = UninstallValueParser.ParseInstallDate(UninstallValueParser.ReadString(Get("InstallDate")), maxDate);
        var fromKeyTime = false;
        DateTimeOffset? keyTime = null;
        if (installDate is null)
        {
            keyTime = ReadKeyTime(hive, view, subKey, origin);
            if (keyTime is { } utc)
            {
                installDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, time.LocalTimeZone).DateTime);
                fromKeyTime = true;
            }
        }

        var data = new ProgramData
        {
            DisplayName = displayName,
            Publisher = UninstallValueParser.ReadString(Get("Publisher")),
            Version = UninstallValueParser.Version(
                UninstallValueParser.ReadString(Get("DisplayVersion")),
                UninstallValueParser.ReadNumber(Get("VersionMajor")),
                UninstallValueParser.ReadNumber(Get("VersionMinor"))),
            InstallLocation = UninstallValueParser.ReadText(Get("InstallLocation"), stripQuotes: true),
            InstallSource = UninstallValueParser.ReadText(Get("InstallSource")),
            DisplayIcon = UninstallValueParser.ReadText(Get("DisplayIcon"), stripQuotes: true),
            UninstallString = uninstall,
            QuietUninstallString = quiet,
            ModifyPath = UninstallValueParser.ReadText(Get("ModifyPath")),
            UrlInfoAbout = UninstallValueParser.ReadString(Get("URLInfoAbout")),
            HelpLink = UninstallValueParser.ReadString(Get("HelpLink")),
            UrlUpdateInfo = UninstallValueParser.ReadString(Get("URLUpdateInfo")),
            ParentKeyName = UninstallValueParser.ReadString(Get("ParentKeyName")),
            ParentDisplayName = UninstallValueParser.ReadString(Get("ParentDisplayName")),
            ReleaseType = UninstallValueParser.ReadString(Get("ReleaseType")),
            InstallDate = installDate,
            InstallDateFromKeyTime = fromKeyTime,
            SizeBytes = UninstallValueParser.SizeBytes(UninstallValueParser.ReadNumber(Get("EstimatedSize"))),
            SystemComponent = UninstallValueParser.ReadNonZeroFlag(Get("SystemComponent")),
            WindowsInstaller = UninstallValueParser.ReadFlag(Get("WindowsInstaller")),
            NoRemove = UninstallValueParser.ReadFlag(Get("NoRemove")),
            NoModify = UninstallValueParser.ReadFlag(Get("NoModify")),
            Architecture = hive == RegistryHive.CurrentUser
                ? ProgramArchitecture.Unknown
                : view == RegistryView.Registry32 ? ProgramArchitecture.X86 : ProgramArchitecture.X64,
            Scope = hive == RegistryHive.LocalMachine ? InstallScope.Machine : InstallScope.CurrentUser,
            KeyName = name,
        };
        entry = new RegistryUninstallEntry(origin, data, keyTime);
        return true;
    }

    /// <summary>Only called when InstallDate is unusable (lazy): one extra registry call per such key. Any failure — null.</summary>
    private DateTimeOffset? ReadKeyTime(RegistryHive hive, RegistryView view, string subKey, UninstallKeyOrigin origin)
    {
        try
        {
            return registry.GetKeyInfo(hive, view, subKey)?.LastWriteTimeUtc;
        }
        catch (SystemIoException e)
        {
            log.LogDebug(e, "Last write time of {Path} is unavailable.", origin.PhysicalPath);
            return null;
        }
    }

    private sealed record ViewResult(ViewReadStatus Status, IReadOnlyList<RegistryUninstallEntry> Entries);
}
