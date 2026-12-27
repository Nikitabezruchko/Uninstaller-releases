using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Quarantine;

internal static class RegistryRestore
{
    private const RegistryView Physical = RegistryView.Registry64;

    public static RestoreOutcome Execute(RestoreAction action)
    {
        var item = action.Item;
        var store = action.Store ?? throw new ArgumentException("A restore action is created by RestoreExecutor only.", nameof(action));
        if (RegistryItemData.TryDecode(item.Data) is { Hive: RegistryHive.CurrentUser } user &&
            !string.Equals(user.Sid, store.Environment.CurrentUserSid, StringComparison.OrdinalIgnoreCase))
        {
            return new(RestoreStatus.Rejected, "DifferentUser");
        }

        if (new RegistryBackupReader(store.Environment).Parse(item) is not { } info ||
            !RegistryViewMapping.ToPhysical(info.Hive, info.View, info.PhysicalSubKey)
                .Equals(info.PhysicalSubKey, StringComparison.OrdinalIgnoreCase))
        {
            return new(RestoreStatus.Corrupt, "InvalidMetadata");
        }

        RegistrySnapshot? copy;
        try
        {
            var slot = QuarantineLayout.Join(QuarantineLayout.RecordFolderOf(item.ManifestPath), item.Slot!);
            if (store.Files.GetQuarantineSource(slot) is null)
            {
                return new(RestoreStatus.Missing, "MissingSlot");
            }

            copy = RegistryBackupReader.ReadCopy(item, info, store.Files);
        }
        catch (SystemIoException e) when (e.Kind is IoErrorKind.LinkInPath or IoErrorKind.WrongEntryType)
        {
            return new(RestoreStatus.Corrupt, "UnsafeSlot");
        }

        if (copy is null)
        {
            return new(RestoreStatus.Corrupt, "InvalidExport");
        }

        foreach (var key in copy.Keys)
        {
            var name = copy.SubKeyOf(key);
            var view = key.RelativePath.Length == 0 ? info.View : Physical;
            var path = new RegistryPath(info.Hive, name, view, name);
            FindingTarget target = item.ValueName is null ? new RegistryKeyTarget(path) : new RegistryValueTarget(path, item.ValueName);
            if (AssociationLocations.IsResetItem(item))
            {
                // F-036 FR-6: the default value of an extension key is judged as what it is — a reset of its handler (S-16) — and only
                // while that handler is still the original, own one.
                var (resetTarget, rejection) = ResetTarget(copy, path);
                if (rejection is not null)
                {
                    return rejection;
                }

                target = resetTarget!;
            }

            var verdict = store.Guard.Recheck(target, action.Context);
            if (!verdict.IsAllowed || verdict.TargetLink != TargetLinkKind.None)
            {
                return new(RestoreStatus.Rejected, verdict.Reason.ToString(), Rule: verdict.Rule ?? SafetyRuleId.S04);
            }

            if (target is AssociationResetTarget reset && ProgIdUnsafe(store, action, reset) is { } unsafeProgId)
            {
                return unsafeProgId;
            }
        }

        return Write(store, item, copy);
    }

    /// <summary>The copy of a reset holds exactly the default value of the extension key as a non-empty REG_SZ ProgID name.</summary>
    private static (AssociationResetTarget? Target, RestoreOutcome? Rejection) ResetTarget(RegistrySnapshot copy, RegistryPath path)
    {
        var bytes = copy.Keys is [{ Values: [{ Name.Length: 0 } only] }] ? only.Value : null;
        var progId = bytes is null ? null : RegistryValueCodec.Decode(bytes.TypeCode, bytes.Data.AsSpan()) is RegistryStringValue { Value: { } text } ? text.Trim() : null;
        return AssociationLocations.IsProgIdName(progId)
            ? (new AssociationResetTarget(path, progId!), null)
            : (null, new RestoreOutcome(RestoreStatus.Rejected, SafetyReason.InvalidAssociationReset.ToString(), Rule: SafetyRuleId.S04));
    }

    /// <summary>
    /// FR-6: the handler must still be there and be the one that was reset — the ProgID key exists in the same container (a real key),
    /// its open command is a direct command of ONE exe that is the ORIGINAL owner's (its exe or Full root, saved with the item at
    /// the reset) and that no foreign program owns, and the other scope has no ProgID of that name. Without the program list, or on
    /// any doubt, nothing is written.
    /// </summary>
    private static RestoreOutcome? ProgIdUnsafe(QuarantineStore store, RestoreAction action, AssociationResetTarget reset)
    {
        if (action.Context.Index is not { } index || reset.ExtensionKey.Parent is not { } container)
        {
            return new(RestoreStatus.Rejected, "ProgramListUnavailable", Rule: SafetyRuleId.S05);
        }

        try
        {
            var hive = reset.ExtensionKey.Hive;
            var other = hive == RegistryHive.CurrentUser ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
            var otherContainer = AssociationLocations.Containers(other)[container.Segments.Count > 2 ? 1 : 0];
            var progKey = $@"{container.PhysicalSubKey}\{reset.ProgId}";

            // FR-6 for FR-3a: the ProgID was already gone at the reset. While it is still gone everywhere and the other scope has no
            // handler of its own, putting the old value back gives nobody anything. A ProgID that came back is checked in full below.
            if (action.Item.Data.ContainsKey(AssociationLocations.RemovedProgIdKey)
                && AssociationLocations.ProgIdGone(store.Registry, reset.ProgId))
            {
                return store.Registry.GetValue(other, Physical, $@"{otherContainer}\{reset.ExtensionKey.Name}", string.Empty) is null
                    ? null
                    : new(RestoreStatus.Rejected, "ProgIdChanged", Rule: SafetyRuleId.S04);
            }

            if (store.Registry.GetKeyInfo(hive, Physical, progKey) is not { IsLink: false })
            {
                return new(RestoreStatus.Rejected, "ProgIdMissing", Rule: SafetyRuleId.S04);
            }

            if (store.Registry.GetKeyInfo(other, Physical, $@"{otherContainer}\{reset.ProgId}") is not null
                || store.Registry.GetKeyInfo(hive, Physical, $@"{progKey}\shell\open\command") is not { IsLink: false })
            {
                return new(RestoreStatus.Rejected, "ProgIdChanged", Rule: SafetyRuleId.S04);
            }

            var normalizer = new PathNormalizer(store.Environment, store.Files);
            var raw = store.Registry.GetValue(hive, Physical, $@"{progKey}\shell\open\command", string.Empty);
            // No owner at all (the program is usually gone from the catalog) or only the record's own program (Target set); never a foreign one.
            // R1-4: the ORIGINAL owner, saved with the item at the reset, must still be the one the command runs (its exe or Full root).
            var data = action.Item.Data;
            var found = StartupLocations.ParseCommand(raw, normalizer, store.Files)?.Exe;
            var confirmed = found is { } command
                && (data.TryGetValue(AssociationLocations.OwnerExeKey, out var ownerExe)
                    ? command.Value.Equals(ownerExe, StringComparison.OrdinalIgnoreCase)
                    : data.TryGetValue(AssociationLocations.OwnerRootKey, out var ownerRoot)
                        && normalizer.Normalize(ownerRoot, PathInputKind.Literal) is { IsSuccess: true } rootPath && command.IsDescendantOf(rootPath.Value));
            return confirmed && index.GetOwners(found!).Programs.All(p => p.Target is not null)
                ? null
                : new(RestoreStatus.Rejected, "ProgIdChanged", Rule: SafetyRuleId.S05);
        }
        catch (SystemIoException)
        {
            return new(RestoreStatus.Rejected, "CheckFailed", Rule: SafetyRuleId.S04);
        }
    }

    private static RestoreOutcome Write(QuarantineStore store, QuarantineItem item, RegistrySnapshot copy)
    {
        var registry = store.Registry;
        var partial = item.State == QuarantineItemState.PartiallyDeleted;
        var differences = new List<string>();
        var written = false;
        IRegistryBatch? batch = null;
        var pending = new List<string>();
        var keyIndex = 0;
        var valueIndex = -1;
        try
        {
            for (; keyIndex < copy.Keys.Count; keyIndex++)
            {
                var key = copy.Keys[keyIndex];
                var path = copy.SubKeyOf(key);
                valueIndex = -1;
                if (registry.TryCreateKey(copy.Hive, Physical, path))
                {
                    written = true;
                }
                else if (item.ValueName is null && !partial)
                {
                    return Failure("KeyExists");
                }

                for (valueIndex = 0; valueIndex < key.Values.Count; valueIndex++)
                {
                    var value = key.Values[valueIndex];
                    batch ??= registry.BeginValueBatch(copy.Hive, Physical);
                    if (registry.TryCreateValue(copy.Hive, Physical, path, value.Name, value.Value, batch))
                    {
                        if (batch is null)
                        {
                            written = true;
                        }
                        else
                        {
                            pending.Add(path + "\\" + value.Name);
                            if (pending.Count >= 512)
                            {
                                Commit();
                            }
                        }
                    }
                    else if (!partial)
                    {
                        return Failure("ValueExists");
                    }
                    else if (registry.GetValueBytes(copy.Hive, Physical, path, value.Name) != value.Value)
                    {
                        differences.Add(path + "\\" + value.Name);
                    }
                }
            }

            Commit();
            return new(RestoreStatus.Restored, ActualPath: item.Source, Details: differences);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.AlreadyExists)
        {
            // A value appeared between the check and the pending write (review P-18 R1-4): the uncommitted batch is discarded on
            // disposal, so nothing is overwritten; a conflict when nothing was written, else partial.
            return Failure("ValueExists");
        }
        catch (SystemIoException e)
        {
            return Failure(e.Kind.ToString(), e);
        }

        finally
        {
            batch?.Dispose();
        }

        void Commit()
        {
            if (batch is not null)
            {
                batch.Commit();
                batch.Dispose();
                batch = null;
                written |= pending.Count != 0;
                pending.Clear();
            }
        }

        RestoreOutcome Failure(string reason, Exception? error = null)
        {
            if (!written)
            {
                return new(error is null ? RestoreStatus.Conflict : RestoreStatus.Failed, reason);
            }

            var remaining = new List<string>(pending);
            if (valueIndex >= 0 && keyIndex < copy.Keys.Count)
            {
                var key = copy.Keys[keyIndex];
                remaining.AddRange(key.Values.Skip(valueIndex).Select(v => copy.SubKeyOf(key) + "\\" + v.Name));
            }

            remaining.AddRange(copy.Keys.Skip(keyIndex + (valueIndex >= 0 ? 1 : 0)).Select(copy.SubKeyOf));
            store.Logger.LogError(error, "Partial registry restore: {Reason}, remaining: {Remaining}", reason, string.Join(", ", remaining));
            return new(RestoreStatus.Partial, reason, Details: remaining);
        }
    }
}
