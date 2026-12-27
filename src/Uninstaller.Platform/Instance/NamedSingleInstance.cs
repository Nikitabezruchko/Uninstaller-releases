using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Instance;

/// <summary>
/// One instance per machine (F-086 FR-15..FR-17). A machine-wide mutex is the mark; a per-session event wakes the first instance
/// of the same session. Kernel objects die with the process, so a crashed first instance never leaves a stale mark (FR-17);
/// the mutex is never waited on, so AbandonedMutexException cannot happen. Creates no files and no registry entries.
/// F-078: the first instance also listens on a per-session named pipe for the path of a later one. Both ends use
/// CurrentUserOnly: for the elevated process the owner is the administrators group, so a non-elevated process cannot connect and the
/// client does not hand the path to a foreign server. A failure of the channel never changes the result of <see cref="Acquire"/>.
/// </summary>
public sealed class NamedSingleInstance : ISingleInstance
{
    private const string Guid = "6F1D2C3A-8B54-4E7A-9C21-5D0E7A3B9F14";
    private const int OpenAttempts = 5;
    private const int OpenRetryDelayMs = 100;
    private const int SendTimeoutMs = 10_000;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The machine-wide mark of a running application; the installer waits for it to disappear (F-090 FR-6).</summary>
    public const string MachineMutexName = $@"Global\Uninstaller.SingleInstance.{Guid}";

    private readonly string _mutexName;
    private readonly string _eventName;
    private readonly string _pipeName;
    private readonly Lock _requests = new();
    private readonly CancellationTokenSource _stop = new();
    private Action<string>? _handler;
    private string? _buffered;
    private NamedPipeServerStream? _server;
    private Mutex? _mutex;
    private EventWaitHandle? _activation;
    private RegisteredWaitHandle? _registration;
    private int _disposed;

    /// <param name="nameSuffix">Tests only: makes the kernel object names unique so a test never meets the real application.</param>
    public NamedSingleInstance(string? nameSuffix = null)
    {
        _mutexName = MachineMutexName + nameSuffix;
        _eventName = $@"Local\Uninstaller.Activate.{Guid}{nameSuffix}";
        using var process = Process.GetCurrentProcess();
        _pipeName = $"Uninstaller.Open.{Guid}.{process.SessionId}{nameSuffix}";
    }

    /// <summary>Why the channel of the first instance could not be opened; null when it is open. For the log of the application.</summary>
    public Exception? ChannelFailure { get; private set; }

    public event EventHandler? ActivationRequested;

    public SingleInstanceState Acquire()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        bool createdNew;
        Mutex mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: false, _mutexName, out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            // The mark exists and belongs to another user: it is not ours to open.
            return SingleInstanceState.RunningInOtherSession;
        }

        if (createdNew)
        {
            _mutex = mutex;
            _activation = new EventWaitHandle(false, EventResetMode.AutoReset, _eventName);
            _registration = ThreadPool.RegisterWaitForSingleObject(
                _activation, (_, _) => ActivationRequested?.Invoke(this, EventArgs.Empty), null, Timeout.Infinite, executeOnlyOnce: false);
            OpenChannel();
            return SingleInstanceState.First;
        }

        mutex.Dispose();
        for (var attempt = 0; attempt < OpenAttempts; attempt++)
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(_eventName, out var existing))
                {
                    using (existing)
                    {
                        User32.AllowSetForegroundWindow(User32.AllowAnyProcess);
                        existing.Set();
                    }

                    return SingleInstanceState.ActivatedExisting;
                }
            }
            catch (UnauthorizedAccessException)
            {
                return SingleInstanceState.RunningInOtherSession;
            }

            Thread.Sleep(OpenRetryDelayMs); // the first instance may be between "mutex created" and "event created"
        }

        return SingleInstanceState.RunningInOtherSession;
    }

    public bool TrySendOpenRequest(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (OpenRequestCodec.Encode(path) is not { } message)
        {
            return false;
        }

        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
            client.Connect(SendTimeoutMs);
            using var timeout = new CancellationTokenSource(SendTimeoutMs);
            client.WriteAsync(message, timeout.Token).AsTask().GetAwaiter().GetResult();

            // The process exits right after this: wait until the first instance has read the message.
            return Task.Run(client.WaitForPipeDrain).Wait(SendTimeoutMs);
        }
        catch (Exception)
        {
            // Not delivered (no server, another owner, timeout, broken pipe): the caller shows a message.
            return false;
        }
    }

    public void ReceiveOpenRequests(Action<string> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        string? pending;
        lock (_requests)
        {
            _handler = handler;
            pending = _buffered;
            _buffered = null;
        }

        if (pending is not null)
        {
            ThreadPool.QueueUserWorkItem(_ => Invoke(handler, pending));
        }
    }

    private void OpenChannel()
    {
        try
        {
            var server = new NamedPipeServerStream(_pipeName, PipeDirection.In, maxNumberOfServerInstances: 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
            _server = server;
            var ct = _stop.Token;
            _ = Task.Run(() => ListenAsync(server, ct));
        }
        catch (Exception e)
        {
            ChannelFailure = e;
        }
    }

    private async Task ListenAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ReadTimeout);
                if (await OpenRequestCodec.ReadAsync(server, timeout.Token).ConfigureAwait(false) is { } path)
                {
                    Deliver(path);
                }

                // Disconnecting before the client has closed would make its flush fail although the message was read.
                await server.ReadAsync(new byte[1], timeout.Token).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Garbage, a cut-off or slow client: drop it and keep listening.
                await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return; // closing
            }

            try
            {
                server.Disconnect();
            }
            catch (InvalidOperationException)
            {
                // nothing was connected
            }
        }
    }

    private void Deliver(string path)
    {
        Action<string>? handler;
        lock (_requests)
        {
            handler = _handler;
            if (handler is null)
            {
                _buffered = path;
            }
        }

        if (handler is not null)
        {
            Invoke(handler, path);
        }
    }

    private static void Invoke(Action<string> handler, string path)
    {
        try
        {
            handler(path);
        }
        catch (Exception)
        {
            // A failing handler must not stop the channel.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _server?.Dispose();

        _registration?.Unregister(null);
        _activation?.Dispose();
        _mutex?.Dispose();
    }
}
