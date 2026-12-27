using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Registry;

/// <summary>
/// <see cref="IRegistry"/> on Win32 (F-003). Stateless except a cached HKU\&lt;SID&gt; root handle; thread-safe.
/// View → physical key: <see cref="RegistryViewMapping"/> only (ADR-009 p.8); links: <see cref="RegistryWalker"/> only.
/// </summary>
public sealed class WindowsRegistry : IRegistry
{
    private readonly RegistryWalker _walker;

    /// <param name="environment">CurrentUserSid: HKCU = HKU\&lt;SID&gt;, system link rule 1.</param>
    public WindowsRegistry(ISystemEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var sid = new Lazy<string>(() => environment.CurrentUserSid, LazyThreadSafetyMode.ExecutionAndPublication);
        _walker = new RegistryWalker(() => sid.Value);
    }

    /// <summary>HKCU is the hive of <paramref name="sid"/>.</summary>
    internal WindowsRegistry(string sid) => _walker = new RegistryWalker(() => sid);

    public bool KeyExists(RegistryHive hive, RegistryView view, string subKey)
    {
        var (physical, display) = Map(hive, view, subKey);
        using var key = _walker.Open(hive, physical, RegistryOpenMode.Describe, 0, display, out var denied);
        return key is not null || denied;
    }

    public RegistryKeyInfo? GetKeyInfo(RegistryHive hive, RegistryView view, string subKey)
    {
        var (physical, display) = Map(hive, view, subKey);
        using var key = _walker.Open(hive, physical, RegistryOpenMode.Describe, 0, display, out var denied);
        if (key is null)
        {
            return denied ? throw Denied(display) : null;
        }

        return new RegistryKeyInfo(key.LastLink, key.RawLinkTarget, LastWriteTime(key));
    }

    /// <summary>The walker always opens with KEY_QUERY_VALUE, which RegQueryInfoKey needs. Any failure gives null, never an exception.</summary>
    private static DateTimeOffset? LastWriteTime(OpenedKey key)
    {
        var error = Advapi32.RegQueryInfoKeyLastWrite(
            key.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
            IntPtr.Zero, out var fileTime);
        return error == Win32Error.Success && fileTime > 0 ? DateTimeOffset.FromFileTime(fileTime).ToUniversalTime() : null;
    }

    public IReadOnlyList<string> GetSubKeyNames(RegistryHive hive, RegistryView view, string subKey)
    {
        var (physical, display) = Map(hive, view, subKey);
        using var key = OpenExisting(hive, physical, Native.KeyEnumerateSubKeys, display);
        return Sorted(RegistryHandles.SubKeyNames(key.Handle, display));
    }

    public IReadOnlyList<string> GetValueNames(RegistryHive hive, RegistryView view, string subKey)
    {
        var (physical, display) = Map(hive, view, subKey);
        using var key = OpenExisting(hive, physical, Native.KeyQueryValue, display);
        return Sorted(RegistryHandles.ValueNames(key.Handle, display));
    }

    public RegistryValue? GetValue(RegistryHive hive, RegistryView view, string subKey, string valueName)
    {
        ArgumentNullException.ThrowIfNull(valueName);
        var (physical, display) = Map(hive, view, subKey);
        using var key = _walker.Open(hive, physical, RegistryOpenMode.Content, Native.KeyQueryValue, display, out var denied);
        if (key is null)
        {
            return denied ? throw Denied(display) : null;
        }

        var data = RegistryHandles.QueryValue(key.Handle, valueName, out var type, display);
        return data is null ? null : RegistryValueCodec.Decode(type, data, display);
    }

    public IReadOnlyList<(string Name, RegistryValue Value)> GetValues(RegistryHive hive, RegistryView view, string subKey, Func<string, bool> wanted)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        var (physical, display) = Map(hive, view, subKey);
        using var key = OpenExisting(hive, physical, Native.KeyQueryValue, display);
        var result = new List<(string, RegistryValue)>();
        foreach (var name in Sorted(RegistryHandles.ValueNames(key.Handle, display)))
        {
            if (wanted(name) && RegistryHandles.QueryValue(key.Handle, name, out var type, display) is { } data)
            {
                result.Add((name, RegistryValueCodec.Decode(type, data, display)));
            }
        }

        return result;
    }

    public RegistryValueBytes? GetValueBytes(RegistryHive hive, RegistryView view, string subKey, string valueName)
    {
        ArgumentNullException.ThrowIfNull(valueName);
        var (physical, display) = Map(hive, view, subKey);
        using var key = _walker.Open(hive, physical, RegistryOpenMode.Content, Native.KeyQueryValue, display, out var denied);
        if (key is null)
        {
            return denied ? throw Denied(display) : null;
        }

        var data = RegistryHandles.QueryValue(key.Handle, valueName, out var type, display);
        return data is null ? null : new RegistryValueBytes(type, [.. data]);
    }

    public bool HasAccess(RegistryHive hive, RegistryView view, string subKey, RegistryAccess access)
    {
        var mask = access switch
        {
            RegistryAccess.DeleteKey => RegistryTreeDeleter.Access,
            RegistryAccess.WriteValues => Native.KeySetValue,
            _ => throw new ArgumentOutOfRangeException(nameof(access), access, "Undefined registry access."),
        };
        var (physical, display) = MapMutable(hive, view, subKey);
        OpenedKey? key;
        bool denied;
        try
        {
            // The last segment is opened as itself (REG_OPTION_OPEN_LINK) with the mask; nothing is changed.
            key = _walker.Open(hive, physical, RegistryOpenMode.Describe, mask, display, out denied);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.AccessDenied)
        {
            // An intermediate key cannot be opened: the action could not reach the key either.
            return false;
        }

        using (key)
        {
            if (key is null)
            {
                return denied ? false : throw NativeErrorMapper.Create(IoErrorKind.NotFound, display);
            }

            return key.LastLink == RegistryLinkKind.System
                ? throw NativeErrorMapper.Create(IoErrorKind.WrongEntryType, display, "A system link (part of the Windows layout) is not an object of an action.")
                : true;
        }
    }

    public bool TryCreateKey(RegistryHive hive, RegistryView view, string subKey)
    {
        var (physical, display) = MapMutable(hive, view, subKey);
        using var key = _walker.Open(hive, physical, RegistryOpenMode.Create, 0, display, out _) ?? throw Denied(display);
        return key.Created;
    }

    public IRegistryBatch BeginValueBatch(RegistryHive hive, RegistryView view) => new ValueBatch();

    private sealed class ValueBatch : IRegistryBatch
    {
        public SafeFileHandle Handle { get; } = Advapi32.CreateTransaction(0, 0, 0, 0, 0, 0, 0);

        public ValueBatch()
        {
            if (Handle.IsInvalid)
            {
                throw NativeErrorMapper.Win32Exception(Marshal.GetLastPInvokeError(), "CreateTransaction");
            }
        }

        public void Commit()
        {
            if (Advapi32.CommitTransaction(Handle) == 0)
            {
                throw NativeErrorMapper.Win32Exception(Marshal.GetLastPInvokeError(), "CommitTransaction");
            }
        }

        public void Dispose() => Handle.Dispose();
    }

    public unsafe bool TryCreateValue(RegistryHive hive, RegistryView view, string subKey, string name, RegistryValueBytes bytes, IRegistryBatch? batch = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(bytes);
        var (physical, display) = MapMutable(hive, view, subKey);
        var split = physical.LastIndexOf('\\');
        using var parent = OpenExisting(hive, split < 0 ? "" : physical[..split], Native.KeyQueryValue, display);
        using var own = batch is null ? new ValueBatch() : null;
        var transaction = own ?? (ValueBatch)batch!;

        // Open just one segment, relative to the verified parent. Closing without committing discards a pending write.
        var error = Advapi32.RegOpenKeyTransacted(parent.Handle, physical[(split + 1)..], Native.RegOptionOpenLink,
            Native.KeyQueryValue | Native.KeySetValue | Native.KeyWow64_64Key, out var key, transaction.Handle, 0);
        using (key)
        {
            if (error != Win32Error.Success)
            {
                throw NativeErrorMapper.Win32Exception(error, display);
            }

            if (RegistryHandles.ReadLinkTarget(key, display) is not null)
            {
                throw NativeErrorMapper.Create(IoErrorKind.LinkInPath, display);
            }

            if (RegistryHandles.QueryValue(key, name, out _, display) is not null)
            {
                return false;
            }

            fixed (byte* p = bytes.Data.AsSpan())
            {
                error = Advapi32.RegSetValueEx(key, name, 0, bytes.TypeCode, p, (uint)bytes.Data.Length);
            }

            if (error != Win32Error.Success)
            {
                throw NativeErrorMapper.Win32Exception(error, display);
            }

            // The pending write now excludes competing writes. Verify the committed version is still absent too.
            if (GetValueBytes(hive, view, subKey, name) is not null)
            {
                throw NativeErrorMapper.Create(IoErrorKind.AlreadyExists, display);
            }

            own?.Commit();
            return true;
        }
    }

    public void CreateKey(RegistryHive hive, RegistryView view, string subKey)
    {
        var (physical, display) = MapMutable(hive, view, subKey);
        using var key = _walker.Open(hive, physical, RegistryOpenMode.Create, 0, display, out _) ?? throw Denied(display);
    }

    public void SetValue(RegistryHive hive, RegistryView view, string subKey, string valueName, RegistryValue value)
    {
        ArgumentNullException.ThrowIfNull(valueName);
        ArgumentNullException.ThrowIfNull(value);
        var (physical, display) = MapMutable(hive, view, subKey);
        using var key = OpenExisting(hive, physical, Native.KeySetValue, display);
        var (type, data) = RegistryValueCodec.Encode(value);
        int error;
        unsafe
        {
            fixed (byte* p = data)
            {
                error = Advapi32.RegSetValueEx(key.Handle, valueName, 0, type, p, (uint)data.Length);
            }
        }

        if (error != Win32Error.Success)
        {
            throw NativeErrorMapper.Win32Exception(error, display);
        }
    }

    public void DeleteValue(RegistryHive hive, RegistryView view, string subKey, string valueName)
    {
        ArgumentNullException.ThrowIfNull(valueName);
        var (physical, display) = MapMutable(hive, view, subKey);
        using var key = OpenExisting(hive, physical, Native.KeySetValue, display);
        var error = Advapi32.RegDeleteValue(key.Handle, valueName);
        if (error != Win32Error.Success)
        {
            throw NativeErrorMapper.Win32Exception(error, display, error == Win32Error.FileNotFound ? $"Value '{valueName}' does not exist." : null);
        }
    }

    public void DeleteKeyTree(RegistryHive hive, RegistryView view, string subKey)
    {
        var (physical, display) = MapMutable(hive, view, subKey);
        using var key = _walker.Open(hive, physical, RegistryOpenMode.Describe, RegistryTreeDeleter.Access, display, out var denied)
            ?? throw (denied ? Denied(display) : NativeErrorMapper.Create(IoErrorKind.NotFound, display));
        switch (key.LastLink)
        {
            case RegistryLinkKind.System:
                throw NativeErrorMapper.Create(IoErrorKind.WrongEntryType, display, "A system link (part of the Windows layout) cannot be deleted.");
            case RegistryLinkKind.Foreign:
                // Only the link itself; its target is untouched.
                RegistryHandles.DeleteByHandle(key.Handle, display);
                return;
            default:
                RegistryTreeDeleter.DeleteTree(key.Handle, display);
                return;
        }
    }

    private OpenedKey OpenExisting(RegistryHive hive, string physical, int access, string display) =>
        _walker.Open(hive, physical, RegistryOpenMode.Content, access, display, out var denied)
        ?? throw (denied ? Denied(display) : NativeErrorMapper.Create(IoErrorKind.NotFound, display));

    private static (string Physical, string Display) Map(RegistryHive hive, RegistryView view, string subKey)
    {
        var physical = RegistryViewMapping.ToPhysical(hive, view, subKey);
        var name = $"{(hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU")}[{(view == RegistryView.Registry64 ? "64" : "32")}]";
        return (physical, subKey.Length == 0 ? name : $@"{name}\{subKey}");
    }

    private static (string Physical, string Display) MapMutable(RegistryHive hive, RegistryView view, string subKey)
    {
        var mapped = Map(hive, view, subKey);
        return subKey.Length == 0
            ? throw new ArgumentException("Mutating operations require a non-empty subKey (the hive root cannot be changed).", nameof(subKey))
            : mapped;
    }

    private static List<string> Sorted(List<string> names)
    {
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    private static SystemIoException Denied(string display) => NativeErrorMapper.Create(IoErrorKind.AccessDenied, display);
}
