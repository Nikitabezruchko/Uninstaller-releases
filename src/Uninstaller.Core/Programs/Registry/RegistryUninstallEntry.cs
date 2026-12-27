using System.Collections.Immutable;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Programs.Registry;

public sealed record RegistryUninstallEntry(UninstallKeyOrigin Origin, ProgramData Data, DateTimeOffset? KeyLastWriteUtc);

public enum ViewState
{
    Read,
    NoKey,
    Incomplete,

    /// <summary>HKCU 32-bit view: the same physical key as the 64-bit one; not read (F-016 FR-3).</summary>
    SameAsRegistry64,
}

public sealed record ViewReadStatus(RegistryHive Hive, RegistryView View, ViewState State, string? Reason, int SkippedKeys);

public sealed record RegistryUninstallResult(ImmutableArray<RegistryUninstallEntry> Entries, ImmutableArray<ViewReadStatus> Views);
