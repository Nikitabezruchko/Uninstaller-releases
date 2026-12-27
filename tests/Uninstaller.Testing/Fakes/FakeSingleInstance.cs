using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>Single-instance check with a preset answer; no kernel objects (S-17).</summary>
public sealed class FakeSingleInstance(SingleInstanceState state) : ISingleInstance
{
    public int AcquireCalls { get; private set; }

    public bool IsDisposed { get; private set; }

    public event EventHandler? ActivationRequested;

    public SingleInstanceState Acquire()
    {
        AcquireCalls++;
        return state;
    }

    /// <summary>Simulates a later launch asking this instance to come to the front.</summary>
    public void RaiseActivationRequested() => ActivationRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>The answer of <see cref="TrySendOpenRequest"/>.</summary>
    public bool SendSucceeds { get; set; } = true;

    public List<string> Sent { get; } = [];

    public Action<string>? Handler { get; private set; }

    public bool TrySendOpenRequest(string path)
    {
        Sent.Add(path);
        return SendSucceeds;
    }

    public void ReceiveOpenRequests(Action<string> handler) => Handler = handler;

    public void Dispose() => IsDisposed = true;
}
