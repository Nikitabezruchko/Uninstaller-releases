using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>Contract operations of <see cref="FakeRegistry"/>, for fault injection and call counters.</summary>
public enum FakeRegistryOperation
{
    KeyExists,
    GetSubKeyNames,
    GetValueNames,
    GetValue,
    CreateKey,
    SetValue,
    DeleteValue,
    DeleteKeyTree,
    GetKeyInfo,
    GetValueBytes,
    HasAccess,
}

/// <summary>One query call on <see cref="FakeRegistry"/> (arguments as passed; links not resolved).</summary>
public sealed record RegistryQuery(FakeRegistryOperation Operation, RegistryHive Hive, RegistryView View, string SubKey)
{
    /// <summary>"HKLM\SOFTWARE\X" — the key as passed (view not mapped).</summary>
    public string Key => SubKey.Length == 0 ? HiveName : $@"{HiveName}\{SubKey}";

    private string HiveName => Hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
}
