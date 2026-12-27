using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Updates;

/// <summary>A hop of a redirect chain was not an https address.</summary>
internal sealed class InsecureRedirectException(string message) : Exception(message);

/// <summary>ADR-016 p.6: redirects are followed here (only https, at most 5); timeouts come from the injected clock.</summary>
internal static class UpdateHttp
{
    public const int MaxRedirects = 5;

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static string UserAgent(AppVersion version) => "Uninstaller/" + version;

    /// <summary>The first answer that is not a redirect. The caller checks the status and disposes it.</summary>
    public static async Task<IUpdateResponse> GetAsync(
        IUpdateTransport transport, Uri url, string userAgent, CancellationToken cancellationToken)
    {
        for (var hop = 0; ; hop++)
        {
            var response = await transport.GetAsync(url, userAgent, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (response.Status is not (301 or 302 or 303 or 307 or 308))
            {
                return response;
            }

            var location = response.Location;
            response.Dispose();
            if (hop >= MaxRedirects || location is null)
            {
                throw new HttpRequestException("Too many redirects, or a redirect without an address.");
            }

            var next = new Uri(url, location);
            if (!UpdateConfig.IsSecureUrl(next))
            {
                throw new InsecureRedirectException("A redirect to an address that is not https.");
            }

            url = next;
        }
    }

    /// <summary>The address for the log: without the query.</summary>
    public static string ForLog(Uri url) => url.GetLeftPart(UriPartial.Path);
}
