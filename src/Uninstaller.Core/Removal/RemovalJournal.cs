using System.Globalization;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;

namespace Uninstaller.Core.Removal;

internal sealed class RemovalJournal(IJournal journal, IQuarantineStore store, PermanentDeleteConsent? permanent = null)
{
    private readonly Dictionary<RemovalTarget, QuarantineSession> _sessions = [];
    private readonly HashSet<RemovalTarget> _ready = [];

    public bool Unavailable { get; private set; }

    /// <summary>P-94 ("remove again"): a session that can only quarantine - the permanent mode cannot be asked for here.</summary>
    public static QuarantineSession OpenQuarantineOnly(IQuarantineStore store, QuarantineProgram program, bool isAdditional) =>
        store.OpenSession(new QuarantineSessionInfo(program, isAdditional, QuarantineMode.Quarantine));

    public IReadOnlyDictionary<RemovalTarget, Guid> Operations => _sessions.ToDictionary(p => p.Key, p => p.Value.OperationId);

    public async Task<QuarantineSession?> StartAsync(RemovalTarget owner)
    {
        if (_sessions.TryGetValue(owner, out var existing))
        {
            // R1-4: a session whose start (and the permanent-deletion decision) was not recorded is never handed out again.
            return _ready.Contains(owner) ? existing : null;
        }

        var program = new QuarantineProgram(owner.Anchors.DisplayName, null, null, owner.Program.Value);
        var mode = permanent is null ? QuarantineMode.Quarantine : QuarantineMode.PermanentByUserChoice;
        var session = store.OpenSession(new QuarantineSessionInfo(program, owner.IsAdditional, mode));
        _sessions.Add(owner, session);
        if (!await WriteAsync(owner, JournalActionKind.RemovalStarted, JournalResult.Ok, null, []))
        {
            return null;
        }

        // F-055 FR-4: the decision itself is recorded BEFORE the first change; no record - no permanent deletion.
        if (permanent is { Assessment: var estimate }
            && !await WriteAsync(owner, JournalActionKind.PermanentDeleteChosen, JournalResult.Ok, null, new()
            {
                ["knownBytes"] = Number(estimate.KnownBytes),
                ["incomplete"] = estimate.IsIncomplete ? "true" : "false",
                ["reason"] = "quarantineOff",
            }))
        {
            return null;
        }

        _ready.Add(owner);
        return session;
    }

    public async Task FinishAsync(IEnumerable<RemovalItemResult> items, bool cancelled, string? failure)
    {
        try
        {
            await WriteFinishedAsync(items, cancelled, failure);
        }
        finally
        {
            foreach (var session in _sessions.Values)
            {
                session.End(); // F-043: the record of this removal is no longer "running"
            }
        }
    }

    private async Task WriteFinishedAsync(IEnumerable<RemovalItemResult> items, bool cancelled, string? failure)
    {
        foreach (var owner in _sessions.Keys)
        {
            var total = RemovalExecutor.Totals(items.Where(i => i.Finding.Owner == owner));
            var data = total.Counts.ToDictionary(p => p.Key.ToString(), p => Number(p.Value));
            data["movedBytes"] = Number(total.MovedBytes);
            var result = failure is not null || items.Any(i => i.Finding.Owner == owner && i.IsError) ? JournalResult.Error
                : cancelled ? JournalResult.Cancelled : JournalResult.Ok;
            await WriteAsync(owner, JournalActionKind.RemovalFinished, result, null, data);
        }
    }

    public Task<bool> ItemAsync(JournalActionKind kind, Finding finding, FindingTarget target, long size, RemovalOutcome? outcome)
    {
        var data = new Dictionary<string, string> { ["sizeBytes"] = Number(size) };
        if (outcome is not null)
        {
            data["status"] = outcome.Status.ToString();
            data["movedBytes"] = Number(outcome.MovedBytes);
            data["moved"] = Number(outcome.Moved);
            data["remaining"] = Number(outcome.Remaining);
            if (outcome.Detail is { } detail)
            {
                data["detail"] = detail; // F-050: e.g. ServiceStopped — a partial change, shown apart from the result
            }

            if (outcome.ReasonCode is { } reason)
            {
                data["reason"] = reason;
            }
        }

        var result = outcome?.Status switch
        {
            RemovalStatus.Failed => JournalResult.Error,
            RemovalStatus.NotExecuted => JournalResult.Cancelled,
            RemovalStatus.Skipped or RemovalStatus.AlreadyAbsent => JournalResult.Skipped,
            _ => JournalResult.Ok,
        };
        return WriteAsync(finding.Owner, kind, result, Describe(target), data);
    }

    private async Task<bool> WriteAsync(RemovalTarget owner, JournalActionKind kind, JournalResult result,
        JournalTarget? target, Dictionary<string, string> data)
    {
        try
        {
            var entry = new JournalEntry(kind, result)
            {
                OperationId = _sessions.GetValueOrDefault(owner)?.OperationId,
                Program = new JournalProgram(owner.Anchors.DisplayName),
                Target = target,
                Data = data,
            };
            if ((await journal.WriteAsync(entry)).Succeeded)
            {
                return true;
            }
        }
        catch (Exception)
        {
            // A thrown write is the same stop condition as a returned error.
        }

        Unavailable = true;
        return false;
    }

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string PathOf(RegistryPath key) => $@"{RegistryPath.HiveName(key.Hive)}\{key.OriginalSubKey}";

    private static JournalTarget Describe(FindingTarget target) => target switch
    {
        FileSystemTarget f => new(JournalTargetType.FileSystem, f.Path.Value),
        RegistryKeyTarget k => new(JournalTargetType.RegistryKey, PathOf(k.Key), View: k.Key.OriginalView),
        RegistryValueTarget v => new(JournalTargetType.RegistryValue, PathOf(v.Key), v.ValueName, v.Key.OriginalView),
        AssociationResetTarget a => new(JournalTargetType.AssociationReset, PathOf(a.ExtensionKey), a.ProgId, a.ExtensionKey.OriginalView),
        ServiceTarget s => new(JournalTargetType.Service, s.ServiceName),
        ScheduledTaskTarget t => new(JournalTargetType.ScheduledTask, t.TaskPath),
        FirewallRuleTarget r => new(JournalTargetType.FirewallRule, r.RuleId),
        _ => new(JournalTargetType.Unknown, target.ToString()),
    };
}
