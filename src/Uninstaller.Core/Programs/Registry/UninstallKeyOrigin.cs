using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Programs.Registry;

/// <summary>Where an Uninstall entry lives: hive, view, subkey name (as stored, ordinal).</summary>
public sealed record UninstallKeyOrigin(RegistryHive Hive, RegistryView View, string KeyName)
{
    /// <summary>Physical key, e.g. "HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Foo" (<see cref="RegistryViewMapping"/>).</summary>
    public string PhysicalPath { get; } =
        (Hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU") + @"\"
        + RegistryViewMapping.ToPhysical(Hive, View, UninstallKeyPaths.For(Hive) + @"\" + KeyName);
}

internal static class UninstallKeyPaths
{
    public const string MachineRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    public const string UserRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    public static string For(RegistryHive hive) => hive == RegistryHive.LocalMachine ? MachineRoot : UserRoot;
}
