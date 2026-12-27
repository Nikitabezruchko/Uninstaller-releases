using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>Controllable read-only <see cref="IMsiInstaller"/>: scripted answers, an exception, a gate, and a journal of calls.</summary>
public sealed class FakeMsiInstaller : IMsiInstaller
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Code, MsiContext Context), MsiProductInfo> _products = [];
    private readonly List<(string Code, MsiContext Context)> _queries = [];
    private readonly List<string> _calls = [];
    private ManualResetEventSlim? _hold;

    /// <summary>Thrown by every query while set.</summary>
    public Exception? Failure { get; set; }

    /// <summary>Names of the interface methods called, in order. Only reads exist, so this lists "GetProductInfo" only.</summary>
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

    public IReadOnlyList<(string Code, MsiContext Context)> Queries
    {
        get
        {
            lock (_gate)
            {
                return [.. _queries];
            }
        }
    }

    public FakeMsiInstaller Add(string productCode, MsiContext context, MsiProductInfo info)
    {
        lock (_gate)
        {
            _products[(productCode.ToUpperInvariant(), context)] = info;
        }

        return this;
    }

    /// <summary>The product is no longer known in any context.</summary>
    public void Remove(string productCode)
    {
        lock (_gate)
        {
            _products.Remove((productCode.ToUpperInvariant(), MsiContext.Machine));
            _products.Remove((productCode.ToUpperInvariant(), MsiContext.CurrentUser));
        }
    }

    public void Hold()
    {
        lock (_gate)
        {
            _hold = new ManualResetEventSlim(false);
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            _hold?.Set();
        }
    }

    /// <summary>The product is installed for another user only.</summary>
    public bool OtherUser { get; set; }

    public bool GetIsKnownToAnyUser(string productCode)
    {
        if (Failure is { } failure)
        {
            throw failure;
        }

        lock (_gate)
        {
            return OtherUser || _products.Keys.Any(k => k.Code == productCode.ToUpperInvariant());
        }
    }

    public MsiProductInfo? GetProductInfo(string productCode, MsiContext context)
    {
        ManualResetEventSlim? hold;
        lock (_gate)
        {
            _calls.Add(nameof(GetProductInfo));
            _queries.Add((productCode, context));
            hold = _hold;
        }

        hold?.Wait();
        if (Failure is { } failure)
        {
            throw failure;
        }

        lock (_gate)
        {
            return _products.GetValueOrDefault((productCode.ToUpperInvariant(), context));
        }
    }
}
