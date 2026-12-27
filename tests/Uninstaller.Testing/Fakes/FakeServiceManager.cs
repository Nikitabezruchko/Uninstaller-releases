using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>
/// Controllable <see cref="IServiceManager"/> (S-17: nothing real is ever touched): scripted services, unreadable names, a list failure,
/// a gate, a journal of calls, and scripted outcomes of stop / delete / create with hooks to change the world in between.
/// </summary>
public sealed class FakeServiceManager : IServiceManager
{
    private readonly Lock _gate = new();
    private readonly List<ServiceDetails> _services = [];
    private readonly List<string> _calls = [];
    private TaskCompletionSource? _hold;

    public Exception? ListFailure { get; set; }

    /// <summary>Names whose configuration cannot be read (access denied).</summary>
    public ISet<string> Unreadable { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Dependent services per service name.</summary>
    public Dictionary<string, IReadOnlyList<string>> Dependents { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ServiceStopResult StopResult { get; set; } = ServiceStopResult.Stopped;

    public IoErrorKind? StopFails { get; set; }

    /// <summary>The delete call only marks the service (open handles): it stays, MarkedForDeletion.</summary>
    public bool DeleteOnlyMarks { get; set; }

    /// <summary>The delete call leaves the service as it was (and does not fail).</summary>
    public bool DeleteDoesNothing { get; set; }

    public IoErrorKind? DeleteFails { get; set; }

    public IoErrorKind? CreateFails { get; set; }

    public IReadOnlyList<string> CreateNotApplied { get; set; } = [];

    /// <summary>After the delete call, reading the service fails (access denied).</summary>
    public bool ReadFailsAfterDelete { get; set; }

    /// <summary>Names whose full details cannot be read (<see cref="DetailsError"/>), the plain configuration is still readable.</summary>
    public ISet<string> DetailsUnreadable { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public IoErrorKind DetailsError { get; set; } = IoErrorKind.AccessDenied;

    /// <summary>Runs inside the stop call before it answers (the copy must exist by then) — and may change the world.</summary>
    public Action<string>? OnStop { get; set; }

    /// <summary>Runs before the details are read.</summary>
    public Action<string>? OnRead { get; set; }

    /// <summary>Runs inside the delete call before it acts.</summary>
    public Action<string>? OnDelete { get; set; }

    public static ServiceDetails Details(string name, string? binaryPath, ServiceRunState state = ServiceRunState.Stopped,
        uint type = 0x10, string? account = "LocalSystem") =>
        new(name, type, 2, 1, binaryPath, null, [], account, name + " display", "Description of " + name, false, 0, [], null, null,
            "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)", state, []);

    public FakeServiceManager Add(string name, ServiceKind kind, string? binaryPath) =>
        Add(Details(name, binaryPath, type: kind switch
        {
            ServiceKind.OwnProcess => 0x10u,
            ServiceKind.SharedProcess => 0x20u,
            ServiceKind.Driver => 0x1u,
            _ => 0x4u,
        }));

    public FakeServiceManager Add(ServiceDetails details)
    {
        lock (_gate)
        {
            _services.RemoveAll(s => s.Name.Equals(details.Name, StringComparison.OrdinalIgnoreCase));
            _services.Add(details);
        }

        return this;
    }

    public FakeServiceManager Remove(string name)
    {
        lock (_gate)
        {
            _services.RemoveAll(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        return this;
    }

    /// <summary>Changes one service in place (a path change, a new state, ...).</summary>
    public FakeServiceManager Mutate(string name, Func<ServiceDetails, ServiceDetails> change)
    {
        lock (_gate)
        {
            var index = _services.FindIndex(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            _services[index] = change(_services[index]);
        }

        return this;
    }

    public ServiceDetails? Find(string name)
    {
        lock (_gate)
        {
            return _services.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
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

    public async Task<IReadOnlyList<ServiceListing>> GetServicesAsync(CancellationToken ct)
    {
        await Gate(nameof(GetServicesAsync), ct);
        if (ListFailure is { } failure)
        {
            throw failure;
        }

        lock (_gate)
        {
            return [.. _services.Select(s => new ServiceListing(s.Name, s.Kind))];
        }
    }

    public async Task<ServiceConfiguration?> GetConfigurationAsync(string name, CancellationToken ct)
    {
        await Gate($"{nameof(GetConfigurationAsync)}:{name}", ct);
        if (Unreadable.Contains(name))
        {
            throw new SystemIoException(IoErrorKind.AccessDenied, name, "The service cannot be queried.");
        }

        return Find(name) is { } found ? new ServiceConfiguration(found.Name, found.Kind, found.BinaryPath) : null;
    }

    public async Task<ServiceDetails?> GetDetailsAsync(string name, CancellationToken ct)
    {
        await Gate($"GetDetails:{name}", ct);
        OnRead?.Invoke(name);
        if (Unreadable.Contains(name) || DetailsUnreadable.Contains(name) || (ReadFailsAfterDelete && Calls.Contains($"Delete:{name}")))
        {
            throw new SystemIoException(DetailsError, name, "The service cannot be queried.");
        }

        return Find(name);
    }

    public async Task<IReadOnlyList<string>> GetDependentsAsync(string name, CancellationToken ct)
    {
        await Gate($"Dependents:{name}", ct);
        return Dependents.GetValueOrDefault(name) ?? [];
    }

    public async Task<ServiceStopResult> StopAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        await Gate($"Stop:{name}", ct);
        OnStop?.Invoke(name);
        if (StopFails is { } kind)
        {
            throw new SystemIoException(kind, name, "The service cannot be stopped.");
        }

        if (StopResult == ServiceStopResult.Stopped)
        {
            Mutate(name, d => d with { State = ServiceRunState.Stopped });
        }

        return StopResult;
    }

    public async Task<ServiceDeleteResult> DeleteAsync(string name, CancellationToken ct)
    {
        await Gate($"Delete:{name}", ct);
        OnDelete?.Invoke(name);
        if (DeleteFails is { } kind)
        {
            throw new SystemIoException(kind, name, "The service cannot be deleted.");
        }

        if (Find(name) is null)
        {
            return ServiceDeleteResult.NotFound;
        }

        if (DeleteOnlyMarks)
        {
            Mutate(name, d => d with { MarkedForDeletion = true });
        }
        else if (!DeleteDoesNothing)
        {
            Remove(name);
        }

        return ServiceDeleteResult.Deleted;
    }

    public async Task<ServiceCreateResult> CreateAsync(ServiceDetails details, CancellationToken ct)
    {
        await Gate($"Create:{details.Name}", ct);
        if (CreateFails is { } kind)
        {
            throw new SystemIoException(kind, details.Name, "The service cannot be created.");
        }

        if (Find(details.Name) is not null)
        {
            throw new SystemIoException(IoErrorKind.AlreadyExists, details.Name, "The service exists.");
        }

        Add(details with { State = ServiceRunState.Stopped });
        return new ServiceCreateResult(CreateNotApplied);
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
