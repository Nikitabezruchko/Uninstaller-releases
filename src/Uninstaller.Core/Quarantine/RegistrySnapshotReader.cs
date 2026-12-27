using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>Why a snapshot could not be taken (nothing was written or deleted).</summary>
/// <param name="ProblemKey">Full key "HKCU\…" of the missing / unreadable / link / unrepresentable key.</param>
internal sealed record RegistrySnapshotFailure(
    RegistryQuarantineStatus Status, RegistryQuarantineError? Error, string ProblemKey, IoErrorKind? IoError);

/// <summary>
/// F-039 FR-2, FR-3 (design §3.1): reads a key with all subkeys and values — exact type and bytes — or one value, through
/// <see cref="IRegistry"/> with the physical key and <see cref="RegistryView.Registry64"/> only. Reads only. A link (any kind) is
/// never entered: every child is described with GetKeyInfo before it is read.
/// </summary>
internal static class RegistrySnapshotReader
{
    private const RegistryView View = RegistryView.Registry64;

    /// <summary>The whole tree of <paramref name="root"/> (physical subKey, not the hive root).</summary>
    public static (RegistrySnapshot? Snapshot, RegistrySnapshotFailure? Failure) ReadKey(IRegistry registry, RegistryHive hive, string root)
    {
        if (CheckRoot(registry, hive, root) is { } failure)
        {
            return (null, failure);
        }

        var keys = new List<RegistrySnapshotKey>();
        var pending = new Stack<string>();
        pending.Push(string.Empty);
        var current = root;
        try
        {
            while (pending.TryPop(out var relative))
            {
                current = Join(root, relative);
                var values = ReadValues(registry, hive, current, out var valueFailure);
                if (valueFailure is not null)
                {
                    return (null, valueFailure);
                }

                var children = new List<string>();
                foreach (var name in registry.GetSubKeyNames(hive, View, current))
                {
                    var child = Join(current, name);
                    if (name is "." or ".." || !IsRepresentable(name))
                    {
                        return (null, Fail(RegistryQuarantineStatus.Failed, RegistryQuarantineError.UnrepresentableName, hive, child));
                    }

                    current = child;
                    var info = registry.GetKeyInfo(hive, View, child);
                    if (info is null)
                    {
                        return (null, Fail(RegistryQuarantineStatus.Failed, RegistryQuarantineError.ReadFailed, hive, child, IoErrorKind.NotFound));
                    }

                    if (info.IsLink)
                    {
                        // FR-3, AC-7: never entered; the whole item is skipped.
                        return (null, Fail(RegistryQuarantineStatus.SkippedRegistryLink, null, hive, child));
                    }

                    children.Add(relative.Length == 0 ? name : relative + "\\" + name);
                    current = Join(root, relative);
                }

                keys.Add(new RegistrySnapshotKey(relative, values!));
                for (var i = children.Count - 1; i >= 0; i--)
                {
                    pending.Push(children[i]);
                }
            }
        }
        catch (SystemIoException e)
        {
            return (null, FromException(e, hive, current));
        }

        return (new RegistrySnapshot(hive, root, keys), null);
    }

    /// <summary>One value of <paramref name="key"/>: a snapshot of the key with only this value.</summary>
    public static (RegistrySnapshot? Snapshot, RegistrySnapshotFailure? Failure) ReadValue(
        IRegistry registry, RegistryHive hive, string key, string valueName)
    {
        if (CheckRoot(registry, hive, key) is { } failure)
        {
            return (null, failure);
        }

        if (!IsRepresentable(valueName))
        {
            return (null, Fail(RegistryQuarantineStatus.Failed, RegistryQuarantineError.UnrepresentableName, hive, key));
        }

        try
        {
            var value = registry.GetValueBytes(hive, View, key, valueName);
            return value is null
                ? (null, Fail(RegistryQuarantineStatus.Failed, RegistryQuarantineError.NotFound, hive, key, IoErrorKind.NotFound))
                : (new RegistrySnapshot(hive, key, [new RegistrySnapshotKey(string.Empty, [new RegistrySnapshotValue(valueName, value)])]), null);
        }
        catch (SystemIoException e)
        {
            return (null, FromException(e, hive, key));
        }
    }

    /// <summary>REGEDIT5 cannot express a name with a control character or an unpaired surrogate losslessly.</summary>
    public static bool IsRepresentable(string name)
    {
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c < 0x20)
            {
                return false;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= name.Length || !char.IsLowSurrogate(name[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return false;
            }
        }

        return true;
    }

    public static string FullKey(RegistryHive hive, string subKey) => (hive == RegistryHive.LocalMachine ? "HKLM\\" : "HKCU\\") + subKey;

    /// <summary>The root exists and is not a link (FR-2: missing → NotFound, nothing changes; FR-3).</summary>
    private static RegistrySnapshotFailure? CheckRoot(IRegistry registry, RegistryHive hive, string root)
    {
        if (!IsRepresentable(root) || root.Split('\\').Any(s => s is "." or ".."))
        {
            return Fail(RegistryQuarantineStatus.Failed, RegistryQuarantineError.UnrepresentableName, hive, root);
        }

        try
        {
            var info = registry.GetKeyInfo(hive, View, root);
            if (info is null)
            {
                return Fail(RegistryQuarantineStatus.Failed, RegistryQuarantineError.NotFound, hive, root, IoErrorKind.NotFound);
            }

            return info.IsLink ? Fail(RegistryQuarantineStatus.SkippedRegistryLink, null, hive, root) : null;
        }
        catch (SystemIoException e)
        {
            return FromException(e, hive, root);
        }
    }

    private static List<RegistrySnapshotValue>? ReadValues(IRegistry registry, RegistryHive hive, string key, out RegistrySnapshotFailure? failure)
    {
        failure = null;
        var values = new List<RegistrySnapshotValue>();
        foreach (var name in registry.GetValueNames(hive, View, key))
        {
            if (!IsRepresentable(name))
            {
                failure = Fail(RegistryQuarantineStatus.Failed, RegistryQuarantineError.UnrepresentableName, hive, key);
                return null;
            }

            var value = registry.GetValueBytes(hive, View, key, name);
            if (value is null)
            {
                // Disappeared while reading: the copy would not be what is deleted.
                failure = Fail(RegistryQuarantineStatus.Failed, RegistryQuarantineError.ReadFailed, hive, key, IoErrorKind.NotFound);
                return null;
            }

            values.Add(new RegistrySnapshotValue(name, value));
        }

        return values;
    }

    private static RegistrySnapshotFailure FromException(SystemIoException e, RegistryHive hive, string subKey) =>
        e.Kind is IoErrorKind.LinkInPath or IoErrorKind.WrongEntryType
            ? Fail(RegistryQuarantineStatus.SkippedRegistryLink, null, hive, subKey, e.Kind)
            : Fail(RegistryQuarantineStatus.Failed, RegistryQuarantineError.ReadFailed, hive, subKey, e.Kind);

    private static RegistrySnapshotFailure Fail(
        RegistryQuarantineStatus status, RegistryQuarantineError? error, RegistryHive hive, string subKey, IoErrorKind? io = null) =>
        new(status, error, FullKey(hive, subKey), io);

    private static string Join(string root, string relative) => relative.Length == 0 ? root : root + "\\" + relative;
}
