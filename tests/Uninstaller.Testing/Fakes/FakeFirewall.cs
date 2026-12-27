using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>
/// Controllable <see cref="IFirewall"/> (S-17: nothing real is touched): scripted rules (duplicates allowed), unreadable ones, a list
/// failure, a gate. F-052: details of one rule, Remove/Add change only this memory and are recorded in <see cref="Calls"/>
/// ("Rules", "Details:name", "Remove:name", "Add:name"). Worst case on purpose: a remove takes EVERY rule of that name, so a test proves
/// that the code never asks for a name that more than one rule carries.
/// </summary>
public sealed class FakeFirewall : IFirewall
{
    private sealed record Entry(FirewallRuleDefinition Definition, FirewallRuleData Data, bool Unreadable = false, IReadOnlyList<string>? UnreadableProperties = null);

    private readonly Lock _gate = new();
    private readonly List<Entry> _rules = [];
    private readonly List<string> _calls = [];
    private readonly Dictionary<string, int> _detailReads = new(StringComparer.OrdinalIgnoreCase);
    private TaskCompletionSource? _hold;

    public Exception? ListFailure { get; set; }

    public int Reads { get; private set; }

    /// <summary>Called before every details read (name, number of the read of this name, from 1): lets a test change the rule between two reads.</summary>
    public Action<string, int>? OnDetails { get; set; }

    /// <summary>Called right before a remove (cancel, change the rule...).</summary>
    public Action<string>? OnRemove { get; set; }

    /// <summary>A remove that fails like the system.</summary>
    public IoErrorKind? RemoveFailure { get; set; }

    /// <summary>The remove answers "done" but the rule stays.</summary>
    public bool RemoveDoesNothing { get; set; }

    /// <summary>The created rule is changed after the add (a partial restore).</summary>
    public Func<FirewallRuleData, FirewallRuleData>? AfterAdd { get; set; }

    /// <summary>A second rule of the same name appears right after the add (the read-back sees a duplicate).</summary>
    public bool DuplicateAfterAdd { get; set; }

    public FakeFirewall Add(FirewallRuleDefinition rule) => Add(rule, DataOf(rule));

    public FakeFirewall Add(FirewallRuleDefinition rule, FirewallRuleData data)
    {
        lock (_gate)
        {
            _rules.Add(new Entry(rule, data));
        }

        return this;
    }

    /// <summary>A rule as the system gives a local one.</summary>
    public FakeFirewall Add(string name, string? application, FirewallDirection direction = FirewallDirection.In, bool enabled = true, bool allow = true,
        FirewallRuleSource source = FirewallRuleSource.Local, string? service = null, int profiles = 0x7FFFFFFF) =>
        Add(new FirewallRuleDefinition(name, null, application, service, direction, enabled, allow, profiles, source));

    /// <summary>The full data of a plain rule of this definition (TCP 443, a restricted remote address).</summary>
    public static FirewallRuleData DataOf(FirewallRuleDefinition rule) =>
        new(rule.Name, rule.Description, rule.ApplicationName, rule.ServiceName, 6, "443", null, "*", "10.0.0.0/8", null, rule.Direction, [], "All",
            rule.Enabled, null, rule.Profiles, false, 0, rule.Allow, null, null, null, null, null, 0);

    /// <summary>An entry whose body cannot be read (access denied); its name is still known.</summary>
    public FakeFirewall AddUnreadable(string name)
    {
        lock (_gate)
        {
            var definition = new FirewallRuleDefinition(name, null, null, null, FirewallDirection.In, true, true, 0x7FFFFFFF, FirewallRuleSource.Local);
            _rules.Add(new Entry(definition, DataOf(definition), Unreadable: true));
        }

        return this;
    }

    /// <summary>Removes the rules of this name from the memory (a change of the system made by the test, not recorded as a call).</summary>
    public FakeFirewall Remove(string name)
    {
        lock (_gate)
        {
            _rules.RemoveAll(r => r.Definition.Name == name);
        }

        return this;
    }

    /// <summary>Changes the definition of the rule (and the same parameters in its data, as a real change would).</summary>
    public FakeFirewall Change(string name, Func<FirewallRuleDefinition, FirewallRuleDefinition> change)
    {
        lock (_gate)
        {
            var i = _rules.FindIndex(r => r.Definition.Name == name);
            var old = _rules[i];
            var definition = change(old.Definition);
            _rules[i] = old with
            {
                Definition = definition,
                Data = old.Data with
                {
                    Name = definition.Name, Description = definition.Description, ApplicationName = definition.ApplicationName,
                    ServiceName = definition.ServiceName, Direction = definition.Direction, Enabled = definition.Enabled,
                    Allow = definition.Allow, Profiles = definition.Profiles,
                },
            };
        }

        return this;
    }

    /// <summary>Changes only the data (a parameter that the definition does not carry), as the system gives it.</summary>
    public FakeFirewall ChangeData(string name, Func<FirewallRuleData, FirewallRuleData> change)
    {
        lock (_gate)
        {
            var i = _rules.FindIndex(r => r.Definition.Name == name);
            _rules[i] = _rules[i] with { Data = change(_rules[i].Data) };
        }

        return this;
    }

    /// <summary>Properties of the rule that cannot be read (the rule cannot be copied then).</summary>
    public FakeFirewall MarkUnreadableProperties(string name, params string[] properties)
    {
        lock (_gate)
        {
            var i = _rules.FindIndex(r => r.Definition.Name == name);
            _rules[i] = _rules[i] with { UnreadableProperties = properties };
        }

        return this;
    }

    public FirewallRuleData? FindData(string name)
    {
        lock (_gate)
        {
            return _rules.FirstOrDefault(r => r.Definition.Name == name)?.Data;
        }
    }

    public int Count(string name)
    {
        lock (_gate)
        {
            return _rules.Count(r => string.Equals(r.Definition.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }

    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    public void Hold()
    {
        lock (_gate)
        {
            _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            _hold?.TrySetResult();
        }
    }

    public async Task<IReadOnlyList<FirewallRuleRead>> GetRulesAsync(CancellationToken ct)
    {
        Task? hold;
        lock (_gate)
        {
            Reads++;
            _calls.Add("Rules");
            hold = _hold?.Task;
        }

        ct.ThrowIfCancellationRequested();
        if (hold is not null)
        {
            await hold.WaitAsync(ct);
        }

        if (ListFailure is { } failure)
        {
            throw failure;
        }

        lock (_gate)
        {
            return [.. _rules.Select(r => r.Unreadable
                ? new FirewallRuleRead(r.Definition.Name, null, IoErrorKind.AccessDenied)
                : new FirewallRuleRead(r.Definition.Name, r.Definition, null))];
        }
    }

    public async Task<FirewallRuleDetailsRead> GetRuleDetailsAsync(string name, CancellationToken ct)
    {
        await Gate($"Details:{name}", ct);
        int number;
        lock (_gate)
        {
            number = _detailReads[name] = _detailReads.GetValueOrDefault(name) + 1;
        }

        OnDetails?.Invoke(name, number);
        if (ListFailure is { } failure)
        {
            throw failure;
        }

        lock (_gate)
        {
            if (_rules.Any(r => string.IsNullOrWhiteSpace(r.Definition.Name)))
            {
                throw new SystemIoException(IoErrorKind.Other, name, "A rule without a readable name exists: uniqueness cannot be proved.");
            }

            if (_rules.Any(r => r.Unreadable && string.Equals(r.Definition.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                throw new SystemIoException(IoErrorKind.AccessDenied, name, "A rule cannot be read.");
            }

            var same = _rules.Where(r => string.Equals(r.Definition.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            return same.Count == 1
                ? new FirewallRuleDetailsRead(1, new FirewallRuleDetails(same[0].Definition, same[0].Data, same[0].UnreadableProperties ?? []))
                : new FirewallRuleDetailsRead(same.Count, null);
        }
    }

    public async Task<FirewallRemoveResult> RemoveAsync(string name, CancellationToken ct)
    {
        await Gate($"Remove:{name}", ct);
        OnRemove?.Invoke(name);
        if (RemoveFailure is { } kind)
        {
            throw new SystemIoException(kind, name, "The rule cannot be removed.");
        }

        if (Count(name) == 0)
        {
            return FirewallRemoveResult.NotFound;
        }

        if (Count(name) > 1)
        {
            return FirewallRemoveResult.Ambiguous; // as the platform: nothing is removed when the name is not unique
        }

        if (!RemoveDoesNothing)
        {
            lock (_gate)
            {
                _rules.RemoveAll(r => string.Equals(r.Definition.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));
            }
        }

        return FirewallRemoveResult.Removed;
    }

    public async Task<FirewallAddResult> AddAsync(FirewallRuleData data, CancellationToken ct)
    {
        await Gate($"Add:{data.Name}", ct);
        if (Count(data.Name) > 0)
        {
            return FirewallAddResult.AlreadyExists;
        }

        var created = AfterAdd?.Invoke(data) ?? data;
        var definition = new FirewallRuleDefinition(created.Name, created.Description, created.ApplicationName, created.ServiceName, created.Direction,
            created.Enabled, created.Allow, created.Profiles, FirewallRuleSource.Local, !string.IsNullOrEmpty(created.LocalAppPackageId));
        Add(definition, created);
        if (DuplicateAfterAdd)
        {
            Add(definition, created);
        }

        return FirewallAddResult.Created;
    }

    private async Task Gate(string call, CancellationToken ct)
    {
        Task? hold;
        lock (_gate)
        {
            _calls.Add(call);
            hold = _hold?.Task;
        }

        ct.ThrowIfCancellationRequested();
        if (hold is not null)
        {
            await hold.WaitAsync(ct);
        }
    }
}
