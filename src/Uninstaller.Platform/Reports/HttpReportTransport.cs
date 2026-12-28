using System.Net.Http.Headers;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Updates;

namespace Uninstaller.Platform.Reports;

/// <summary>F-094 FR-5: one POST with the handler of the updates (no redirects, cookies or tracing headers; the certificate is
/// checked by the system).</summary>
public sealed class HttpReportTransport : IReportTransport, IDisposable
{
    private const int MaxBodyChars = 4096;

    private readonly HttpClient _client = new(HttpUpdateTransport.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<ReportResponse?> PostAsync(
        Uri url, ReadOnlyMemory<byte> zip, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(headers);
        if (url.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("HTTPS only.", nameof(url));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ReadOnlyMemoryContent(zip) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        request.Headers.TryAddWithoutValidation("User-Agent", "Uninstaller");
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
            var buffer = new char[MaxBodyChars];
            var length = await reader.ReadBlockAsync(buffer, cancellationToken).ConfigureAwait(false);
            return new ReportResponse((int)response.StatusCode, new string(buffer, 0, length));
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            return null;
        }
    }

    public void Dispose() => _client.Dispose();
}
