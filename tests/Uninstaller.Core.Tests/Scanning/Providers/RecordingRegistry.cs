using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>Test decorator: records every call (operation, hive, view, subKey); <see cref="OnCall"/> runs before each one.</summary>
internal sealed class RecordingRegistry(IRegistry inner) : IRegistry
{
    private readonly List<(string Operation, RegistryHive Hive, RegistryView View, string SubKey)> _calls = [];

    public Action<string, string>? OnCall { get; set; }

    public IReadOnlyList<(string Operation, RegistryHive Hive, RegistryView View, string SubKey)> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    public bool KeyExists(RegistryHive hive, RegistryView view, string subKey) => Record(nameof(KeyExists), hive, view, subKey, () => inner.KeyExists(hive, view, subKey));

    public RegistryKeyInfo? GetKeyInfo(RegistryHive hive, RegistryView view, string subKey) => Record(nameof(GetKeyInfo), hive, view, subKey, () => inner.GetKeyInfo(hive, view, subKey));

    public IReadOnlyList<string> GetSubKeyNames(RegistryHive hive, RegistryView view, string subKey) => Record(nameof(GetSubKeyNames), hive, view, subKey, () => inner.GetSubKeyNames(hive, view, subKey));

    public IReadOnlyList<string> GetValueNames(RegistryHive hive, RegistryView view, string subKey) => Record(nameof(GetValueNames), hive, view, subKey, () => inner.GetValueNames(hive, view, subKey));

    public RegistryValue? GetValue(RegistryHive hive, RegistryView view, string subKey, string valueName) => Record(nameof(GetValue), hive, view, subKey, () => inner.GetValue(hive, view, subKey, valueName));

    public RegistryValueBytes? GetValueBytes(RegistryHive hive, RegistryView view, string subKey, string valueName) => Record(nameof(GetValueBytes), hive, view, subKey, () => inner.GetValueBytes(hive, view, subKey, valueName));

    public bool HasAccess(RegistryHive hive, RegistryView view, string subKey, RegistryAccess access) => Record(nameof(HasAccess), hive, view, subKey, () => inner.HasAccess(hive, view, subKey, access));

    public bool TryCreateKey(RegistryHive hive, RegistryView view, string subKey) => inner.TryCreateKey(hive, view, subKey);
    public bool TryCreateValue(RegistryHive hive, RegistryView view, string subKey, string name, RegistryValueBytes bytes, IRegistryBatch? batch = null) =>
        inner.TryCreateValue(hive, view, subKey, name, bytes, batch);
    public void CreateKey(RegistryHive hive, RegistryView view, string subKey) => Record(nameof(CreateKey), hive, view, subKey, () => { inner.CreateKey(hive, view, subKey); return 0; });

    public void SetValue(RegistryHive hive, RegistryView view, string subKey, string valueName, RegistryValue value) =>
        Record(nameof(SetValue), hive, view, subKey, () => { inner.SetValue(hive, view, subKey, valueName, value); return 0; });

    public void DeleteValue(RegistryHive hive, RegistryView view, string subKey, string valueName) =>
        Record(nameof(DeleteValue), hive, view, subKey, () => { inner.DeleteValue(hive, view, subKey, valueName); return 0; });

    public void DeleteKeyTree(RegistryHive hive, RegistryView view, string subKey) =>
        Record(nameof(DeleteKeyTree), hive, view, subKey, () => { inner.DeleteKeyTree(hive, view, subKey); return 0; });

    private T Record<T>(string operation, RegistryHive hive, RegistryView view, string subKey, Func<T> call)
    {
        lock (_calls)
        {
            _calls.Add((operation, hive, view, subKey));
        }

        OnCall?.Invoke(operation, subKey);
        return call();
    }
}
