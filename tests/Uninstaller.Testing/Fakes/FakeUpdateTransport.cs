using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>In-memory <see cref="IUpdateTransport"/> (S-17: no network). Unknown addresses answer 404.</summary>
public sealed class FakeUpdateTransport : IUpdateTransport
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Func<CancellationToken, Task<IUpdateResponse>>> _routes = [];
    private readonly List<(Uri Url, string UserAgent)> _requests = [];

    public IReadOnlyList<(Uri Url, string UserAgent)> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    public void On(string url, Func<CancellationToken, Task<IUpdateResponse>> answer) => _routes[new Uri(url).AbsoluteUri] = answer;

    public void Ok(string url, byte[] body, long? length = null) =>
        On(url, _ => Task.FromResult<IUpdateResponse>(new Response(200, new MemoryStream(body), null, length)));

    public void Redirect(string url, string location, int status = 302) =>
        On(url, _ => Task.FromResult<IUpdateResponse>(new Response(status, Stream.Null, new Uri(location, UriKind.RelativeOrAbsolute), null)));

    /// <summary>200 with a body that never arrives.</summary>
    public void Stall(string url) => On(url, _ => Task.FromResult<IUpdateResponse>(new Response(200, new Silent(), null, null)));

    public Task<IUpdateResponse> GetAsync(Uri url, string userAgent, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _requests.Add((url, userAgent));
        }

        return _routes.TryGetValue(url.AbsoluteUri, out var answer)
            ? answer(cancellationToken)
            : Task.FromResult<IUpdateResponse>(new Response(404, Stream.Null, null, null));
    }

    private sealed record Response(int Status, Stream Body, Uri? Location, long? Length) : IUpdateResponse
    {
        public void Dispose()
        {
        }
    }

    private sealed class Silent : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
