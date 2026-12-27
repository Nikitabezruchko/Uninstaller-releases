using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-039 FR-13 (design §3.5): the outcome of an interrupted registry item. Only reads (IRegistry queries and the slot) — never
/// writes or deletes anything (architecture test, P-13 safety О-5). The manifest is not trusted: the item must be exactly what
/// F-039 writes (kind, registry slot of the layout, part on the system volume, strict data matching Source), and an HKCU item
/// only of the current user — a foreign hive is not checked (the item stays incomplete).
/// </summary>
public sealed class RegistryReconcileRule : IQuarantineReconcileRule
{
    private const RegistryView View = RegistryView.Registry64;

    private readonly IRegistry _registry;
    private readonly RegistryBackupReader _reader;

    public RegistryReconcileRule(IRegistry registry, ISystemEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(environment);
        _registry = registry;
        _reader = new(environment);
    }

    public bool AppliesTo(QuarantineItem item) => _reader.Parse(item) is not null;

    public (QuarantineOutcome Outcome, string? ReasonCode)? Reconcile(QuarantineItem item, IFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (_reader.Parse(item) is not { } info)
        {
            return null;
        }

        var isKey = item.Kind == QuarantineItemKind.RegistryKey;
        var exists = isKey
            ? _registry.GetKeyInfo(info.Hive, View, info.PhysicalSubKey) is not null
            : _registry.GetValueBytes(info.Hive, View, info.PhysicalSubKey, item.ValueName!) is not null;
        if (exists)
        {
            // A valid copy with keys that are gone now: the tree deletion stopped midway; the copy is complete (design §6).
            return isKey && RegistryBackupReader.ReadCopy(item, info, files) is { } partial
                         && partial.Keys.Any(k => _registry.GetKeyInfo(info.Hive, View, partial.SubKeyOf(k)) is null)
                ? (QuarantineOutcome.PartiallyDeleted, QuarantineReasons.InterruptedPartiallyDeleted)
                : (QuarantineOutcome.Failed, QuarantineReasons.InterruptedNotMoved);
        }

        return RegistryBackupReader.ReadCopy(item, info, files) is not null
            ? (QuarantineOutcome.Moved, null)
            : (QuarantineOutcome.Failed, QuarantineReasons.InterruptedNotFound);
    }
}
