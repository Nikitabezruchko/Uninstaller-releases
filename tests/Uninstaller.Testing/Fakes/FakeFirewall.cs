using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>
/// Controllable <see cref="IFirewall"/> (S-17: nothing real is touched): scripted rules (duplicates allowed), unreadable ones, a list
/// failure, a gate. F-052: details of one rule, Remove/Add change only this memory and are recorded in <see cref="Calls"/>
/// ("Rules", "Details:name", "Remove:name", "Add:name"). Windows does not say which rule of a name a remove takes: by default ONE goes
/// (the first); <see cref="RemoveTakesAll"/> and <see cref="RemoveLast"/> are the other behaviours.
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

    /// <summary>A remove takes every rule of the name at once.</summary>
    public bool RemoveTakesAll { get; set; }

    /// <summary>A remove takes the last rule of the name, not the first.</summary>
    public bool RemoveLast { get; set; }

    /// <summary>Called before an add with the number of the add (from 1): lets a test fail or change the system in the middle.</summary>
    public Action<int>? OnAdd { get; set; }

    private int _adds;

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
                : new FirewallRuleRead(r.Definition.Name, AsRead(r.Definition), null))];
        }
    }

    /// <summary>A store that cannot be read: every rule is of unknown source.</summary>
    public bool StoresUnreadable { get; set; }

    /// <summary>Windows replaces the rules of the name by the added one instead of adding one more.</summary>
    public bool AddReplaces { get; set; }

    /// <summary>As the platform: the source is told by the exact name, so it is the same for every rule of that name.</summary>
    private FirewallRuleDefinition AsRead(FirewallRuleDefinition rule)
    {
        var sources = _rules.Where(r => r.Definition.Name == rule.Name).Select(r => r.Definition.Source).ToList();
        var source = StoresUnreadable ? FirewallRuleSource.Unknown
            : sources.Contains(FirewallRuleSource.Policy) ? FirewallRuleSource.Policy
            : sources.Contains(FirewallRuleSource.Unknown) ? FirewallRuleSource.Unknown
            : FirewallRuleSource.Local;
        return rule with { Source = source };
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
            return new FirewallRuleDetailsRead(same.Count,
                [.. same.Take(FirewallRuleDetailsRead.MaxRulesPerName).Select(r => new FirewallRuleDetails(AsRead(r.Definition), r.Data, r.UnreadableProperties ?? []))]);
        }
    }

    public async Task<FirewallRemoveResult> RemoveAsync(string name, int expectedCount, CancellationToken ct)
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

        if (Count(name) != expectedCount)
        {
            return FirewallRemoveResult.Ambiguous; // as the platform: nothing is removed when the number is not the expected one
        }

        if (!RemoveDoesNothing)
        {
            lock (_gate)
            {
                bool Same(Entry r) => string.Equals(r.Definition.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase);
                if (RemoveTakesAll)
                {
                    _rules.RemoveAll(Same);
                }
                else
                {
                    _rules.RemoveAt(RemoveLast ? _rules.FindLastIndex(Same) : _rules.FindIndex(Same));
                }
            }
        }

        return FirewallRemoveResult.Removed;
    }

    public async Task<FirewallAddResult> AddAsync(FirewallRuleData data, int expectedExisting, CancellationToken ct)
    {
        await Gate($"Add:{data.Name}", ct);
        OnAdd?.Invoke(++_adds);
        if (Count(data.Name) != expectedExisting)
        {
            return FirewallAddResult.AlreadyExists;
        }

        var created = AfterAdd?.Invoke(data) ?? data;
        var definition = new FirewallRuleDefinition(created.Name, created.Description, created.ApplicationName, created.ServiceName, created.Direction,
            created.Enabled, created.Allow, created.Profiles, FirewallRuleSource.Local, !string.IsNullOrEmpty(created.LocalAppPackageId));
        if (AddReplaces)
        {
            lock (_gate)
            {
                _rules.RemoveAll(r => string.Equals(r.Definition.Name.Trim(), created.Name.Trim(), StringComparison.OrdinalIgnoreCase));
            }
        }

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
