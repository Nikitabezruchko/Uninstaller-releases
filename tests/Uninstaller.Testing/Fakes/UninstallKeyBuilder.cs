using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>Builds an Uninstall subkey in a <see cref="FakeRegistry"/> (setup only; nothing is logged as a mutation).</summary>
public sealed class UninstallKeyBuilder
{
    public const string MachineRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    public const string UserRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    private readonly FakeRegistry _registry;
    private readonly RegistryHive _hive;
    private readonly RegistryView _view;

    /// <summary>Creates the key (an empty one, like "AddressBook").</summary>
    public UninstallKeyBuilder(FakeRegistry registry, RegistryHive hive, RegistryView view, string keyName)
    {
        _registry = registry;
        _hive = hive;
        _view = view;
        SubKey = $@"{(hive == RegistryHive.LocalMachine ? MachineRoot : UserRoot)}\{keyName}";
        registry.AddKey(hive, view, SubKey);
    }

    /// <summary>Key path relative to the hive, as passed to <see cref="IRegistry"/>.</summary>
    public string SubKey { get; }

    public static UninstallKeyBuilder Machine64(FakeRegistry registry, string keyName) => new(registry, RegistryHive.LocalMachine, RegistryView.Registry64, keyName);

    public static UninstallKeyBuilder Machine32(FakeRegistry registry, string keyName) => new(registry, RegistryHive.LocalMachine, RegistryView.Registry32, keyName);

    public static UninstallKeyBuilder User(FakeRegistry registry, string keyName) => new(registry, RegistryHive.CurrentUser, RegistryView.Registry64, keyName);

    public UninstallKeyBuilder Value(string name, RegistryValue value)
    {
        _registry.AddValue(_hive, _view, SubKey, name, value);
        return this;
    }

    public UninstallKeyBuilder Text(string name, string value) => Value(name, RegistryValue.String(value));

    public UninstallKeyBuilder Expand(string name, string value) => Value(name, RegistryValue.ExpandString(value));

    public UninstallKeyBuilder Number(string name, uint value) => Value(name, RegistryValue.DWord(value));

    /// <summary>DisplayName (+ UninstallString unless null): the minimum that makes the key a program.</summary>
    public UninstallKeyBuilder Program(string displayName, string? uninstallString = @"C:\Program Files\X\unins000.exe")
    {
        Text("DisplayName", displayName);
        return uninstallString is null ? this : Text("UninstallString", uninstallString);
    }

    public UninstallKeyBuilder LastWrite(DateTimeOffset utc)
    {
        _registry.SetLastWrite(_hive, _view, SubKey, utc);
        return this;
    }
}
