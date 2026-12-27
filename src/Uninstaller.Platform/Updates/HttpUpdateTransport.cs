using System.Net;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Platform.Updates;

/// <summary>ADR-016 p.6: no automatic redirects, cookies, decompression or tracing headers; the only header is User-Agent.
/// The timeouts are Core's (by the cancellation token).</summary>
public sealed class HttpUpdateTransport : IUpdateTransport, IDisposable
{
    private readonly HttpClient _client = new(CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ActivityHeadersPropagator = null,
    };

    public async Task<IUpdateResponse> GetAsync(Uri url, string userAgent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(url);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        try
        {
            return new Response(response, await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public void Dispose() => _client.Dispose();

    private sealed class Response(HttpResponseMessage message, Stream body) : IUpdateResponse
    {
        public int Status => (int)message.StatusCode;

        public Uri? Location => message.Headers.Location;

        public long? Length => message.Content.Headers.ContentLength;

        public Stream Body => body;

        public void Dispose() => message.Dispose();
    }
}
