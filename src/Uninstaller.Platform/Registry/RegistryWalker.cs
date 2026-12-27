using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Registry;

/// <summary>How the last segment is treated.</summary>
internal enum RegistryOpenMode
{
    /// <summary>KeyExists / GetKeyInfo / DeleteKeyTree: the last segment is never followed (a link is described as a link).</summary>
    Describe,

    /// <summary>Contents: a System link is followed, a Foreign link is WrongEntryType.</summary>
    Content,

    /// <summary>As Content; missing segments are created.</summary>
    Create,
}

/// <summary>An opened key: the last segment itself (Describe) or the key whose contents are used.</summary>
internal sealed record OpenedKey(SafeRegistryHandle Handle, RegistryLinkKind LastLink, string? RawLinkTarget, string PhysicalName, bool Created = false) : IDisposable
{
    public void Dispose() => Handle.Dispose();
}

/// <summary>
/// Physical path → key handle (FR-23, ADR-009 p.6) — the single place of the registry link rule (S-04, S-08). Fast path: one
/// open with REG_OPTION_OPEN_LINK whose full kernel name proves that no link was passed. Otherwise a segment-by-segment walk:
/// every segment opened relative to the previous one with REG_OPTION_OPEN_LINK, a link recognised by its own REG_LINK
/// SymbolicLinkValue and classified ONLY by <see cref="RegistrySystemLinks"/>; a System link is continued from its validated
/// target by absolute path, a Foreign one is never passed. The WOW64 redirector is never used (KEY_WOW64_64KEY, ADR-009 p.8).
/// </summary>
internal sealed class RegistryWalker(Func<string> currentUserSid)
{
    private const int MaxLinkHops = 63;
    private const string MachinePrefix = @"\REGISTRY\MACHINE\";
    private const string UserPrefix = @"\REGISTRY\USER\";

    private static readonly SafeRegistryHandle LocalMachineRoot = new(Native.HkeyLocalMachine, ownsHandle: false);
    private static readonly SafeRegistryHandle UsersRoot = new(Native.HkeyUsers, ownsHandle: false);

    private readonly Lock _gate = new();
    private SafeRegistryHandle? _currentUserRoot;

    /// <param name="access">Access for the final key; KEY_QUERY_VALUE and KEY_WOW64_64KEY are always added.</param>
    /// <param name="lastSegmentDenied">True (and null returned) when the last segment exists but cannot be opened.</param>
    /// <returns>Null if the key does not exist (and mode is not Create) or the last segment is denied.</returns>
    /// <exception cref="SystemIoException">LinkInPath, WrongEntryType (Content on a foreign link), AccessDenied, Other.</exception>
    public OpenedKey? Open(RegistryHive hive, string physicalSubKey, RegistryOpenMode mode, int access, string display, out bool lastSegmentDenied)
    {
        lastSegmentDenied = false;
        var desired = access | Native.KeyQueryValue | Native.KeyWow64_64Key;
        var root = RootOf(hive, display);
        if (physicalSubKey.Length == 0)
        {
            var error = Advapi32.RegOpenKeyEx(root, null, 0, desired, out var self);
            if (error != Win32Error.Success)
            {
                self.Dispose();
                throw NativeErrorMapper.Win32Exception(error, display);
            }

            return new OpenedKey(self, RegistryLinkKind.None, null, display);
        }

        return TryFastPath(hive, root, physicalSubKey, desired)
            ?? Walk(hive, root, physicalSubKey.Split('\\'), mode, desired, display, out lastSegmentDenied);
    }

    /// <summary>One open; accepted only when the kernel name equals the requested physical path and the key is not a link.</summary>
    private OpenedKey? TryFastPath(RegistryHive hive, SafeRegistryHandle root, string physical, int desired)
    {
        var error = Advapi32.RegOpenKeyEx(root, physical, Native.RegOptionOpenLink, desired, out var handle);
        if (error != Win32Error.Success)
        {
            handle.Dispose();
            return null;
        }

        try
        {
            var expected = hive == RegistryHive.LocalMachine
                ? MachinePrefix + physical
                : UserPrefix + currentUserSid() + @"\" + physical;
            var name = RegistryHandles.KernelName(handle);
            if (name is not null
                && name.Equals(expected, StringComparison.OrdinalIgnoreCase)
                && RegistryHandles.ReadLinkTarget(handle, expected) is null)
            {
                return new OpenedKey(handle, RegistryLinkKind.None, null, expected);
            }
        }
        catch (SystemIoException)
        {
            // Any doubt: the walk decides (and reports the category).
        }

        handle.Dispose();
        return null;
    }

    private OpenedKey? Walk(
        RegistryHive hive, SafeRegistryHandle root, string[] segments, RegistryOpenMode mode, int desired, string display, out bool lastSegmentDenied)
    {
        lastSegmentDenied = false;
        var sid = currentUserSid();
        var remaining = segments.ToList();
        var position = new List<string>();
        var positionHive = hive;
        string? positionAlias = null;
        var current = root;
        var owned = false;
        var hops = 0;
        var createAttempts = 0;
        var i = 0;
        try
        {
            while (i < remaining.Count)
            {
                var segment = remaining[i];
                var isLast = i == remaining.Count - 1;
                var segmentAccess = isLast ? desired : Native.KeyQueryValue | Native.KeyWow64_64Key;
                var error = Advapi32.RegOpenKeyEx(current, segment, Native.RegOptionOpenLink, segmentAccess, out var handle);
                if (error == Win32Error.FileNotFound && mode == RegistryOpenMode.Create)
                {
                    handle.Dispose();
                    if (++createAttempts > 3)
                    {
                        throw NativeErrorMapper.Create(IoErrorKind.Other, display, "The key keeps appearing and disappearing.");
                    }

                    error = Advapi32.RegCreateKeyEx(current, segment, 0, null, 0, segmentAccess, IntPtr.Zero, out handle, out var disposition);
                    if (error != Win32Error.Success)
                    {
                        handle.Dispose();
                        throw NativeErrorMapper.Win32Exception(error, display);
                    }

                    if (disposition == Native.RegOpenedExistingKey)
                    {
                        // Created by someone else meanwhile (it may even be a link that was followed): reopen it as itself.
                        handle.Dispose();
                        continue;
                    }

                    // A new key is never a link.
                    if (isLast)
                    {
                        return new OpenedKey(handle, RegistryLinkKind.None, null, display, Created: true);
                    }

                    Advance(handle, positionAlias ?? segment);
                    positionAlias = null;
                    continue;
                }

                if (error != Win32Error.Success)
                {
                    handle.Dispose();
                    if (error == Win32Error.FileNotFound)
                    {
                        return null;
                    }

                    if (error == Win32Error.AccessDenied && isLast)
                    {
                        lastSegmentDenied = true;
                        return null;
                    }

                    // An intermediate key that cannot be read cannot be told to be a link or not: AccessDenied.
                    throw NativeErrorMapper.Win32Exception(error, display);
                }

                string? target;
                try
                {
                    target = RegistryHandles.ReadLinkTarget(handle, display);
                }
                catch
                {
                    handle.Dispose();
                    throw;
                }

                if (target is null)
                {
                    if (isLast)
                    {
                        return new OpenedKey(handle, RegistryLinkKind.None, null, display);
                    }

                    Advance(handle, positionAlias ?? segment);
                    positionAlias = null;
                    continue;
                }

                var location = string.Join('\\', [.. position, positionAlias ?? segment]);
                var kind = RegistrySystemLinks.IsSystemLink(positionHive, location, target, sid) ? RegistryLinkKind.System : RegistryLinkKind.Foreign;
                if (isLast && mode == RegistryOpenMode.Describe)
                {
                    return new OpenedKey(handle, kind, target, display);
                }

                handle.Dispose();
                if (kind == RegistryLinkKind.Foreign)
                {
                    throw isLast
                        ? NativeErrorMapper.Create(IoErrorKind.WrongEntryType, display, "The key is a foreign registry link; it is never followed.")
                        : NativeErrorMapper.Create(IoErrorKind.LinkInPath, display, $"A foreign registry link in the path: '{location}'.");
                }

                if (++hops > MaxLinkHops)
                {
                    throw NativeErrorMapper.Create(IoErrorKind.Other, display, "Too many registry link hops.");
                }

                // System link: continue from its validated target by absolute path (never by the link's own name).
                var rest = remaining.Skip(i + 1).ToList();
                ReleaseCurrent();
                if (target.StartsWith(MachinePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    current = LocalMachineRoot;
                    positionHive = RegistryHive.LocalMachine;
                    position.Clear();
                    positionAlias = null;
                    remaining = [.. target[MachinePrefix.Length..].Split('\\'), .. rest];
                }
                else
                {
                    // Rule 1: \REGISTRY\USER\<SID>_Classes — classified from now on as HKCU\Software\Classes\...
                    current = UsersRoot;
                    positionHive = RegistryHive.CurrentUser;
                    position.Clear();
                    position.Add("Software");
                    positionAlias = "Classes";
                    remaining = [target[UserPrefix.Length..], .. rest];
                }

                i = 0;
            }

            // Unreachable for a non-empty path: every branch above returns on the last segment.
            throw NativeErrorMapper.Create(IoErrorKind.Other, display, "Registry walk ended without a key.");
        }
        finally
        {
            ReleaseCurrent();
        }

        void Advance(SafeRegistryHandle next, string positionName)
        {
            ReleaseCurrent();
            current = next;
            owned = true;
            position.Add(positionName);
            i++;

            // The "keeps appearing and disappearing" limit is per segment, not per path (BUG-003-03).
            createAttempts = 0;
        }

        void ReleaseCurrent()
        {
            if (owned)
            {
                current.Dispose();
                owned = false;
            }
        }
    }

    private SafeRegistryHandle RootOf(RegistryHive hive, string display)
    {
        if (hive == RegistryHive.LocalMachine)
        {
            return LocalMachineRoot;
        }

        lock (_gate)
        {
            if (_currentUserRoot is not null)
            {
                return _currentUserRoot;
            }

            var error = Advapi32.RegOpenKeyEx(UsersRoot, currentUserSid(), 0, Native.KeyRead | Native.KeyWow64_64Key, out var handle);
            if (error != Win32Error.Success)
            {
                handle.Dispose();
                throw NativeErrorMapper.Win32Exception(error, display);
            }

            _currentUserRoot = handle;
            return handle;
        }
    }
}
