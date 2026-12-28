using System.Text.Json;
using System.Text.RegularExpressions;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Reports;

/// <summary>The receiver's address comes from the build only (Directory.Build.props, FeedbackUrl).</summary>
public sealed record ReportConfig(Uri? Url, string AppVersion)
{
    public bool IsActive => Url is { IsAbsoluteUri: true } url && url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0 && url.Host.Length > 0;

    public static ReportConfig Create(string? url, string? informationalVersion) => new(
        Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed : null,
        (informationalVersion ?? string.Empty).Split('+')[0]);
}

public enum SendStatus
{
    Sent,
    NoConnection,
    TooMany,
    Refused,

    /// <summary>The build has no address: only saving to a file.</summary>
    Unavailable,
}

/// <param name="Number">"R-..." when sent.</param>
public sealed record SendResult(SendStatus Status, string? Number = null);

/// <summary>F-094 FR-5: one POST; anything but a success with a report number is a failure.</summary>
public sealed partial class ReportSender(IReportTransport transport, ReportConfig config)
{
    private const int HeaderDescriptionLength = 300;

    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    public bool IsAvailable => config.IsActive;

    /// <param name="maskedDescription">Already masked: it also goes into a header.</param>
    public async Task<SendResult> SendAsync(ReportPackage package, string maskedDescription, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(maskedDescription);
        if (!config.IsActive)
        {
            return new SendResult(SendStatus.Unavailable);
        }

        var head = maskedDescription.Length <= HeaderDescriptionLength ? maskedDescription
            : maskedDescription[..(char.IsHighSurrogate(maskedDescription[HeaderDescriptionLength - 1]) ? HeaderDescriptionLength - 1 : HeaderDescriptionLength)];
        var headers = new Dictionary<string, string>
        {
            ["X-Report-Version"] = config.AppVersion,
            ["X-Report-Description"] = Uri.EscapeDataString(head), // headers are ASCII
        };

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);
        ReportResponse? response;
        try
        {
            response = await transport.PostAsync(config.Url!, package.Zip, headers, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            response = null;
        }

        return response switch
        {
            null => new SendResult(SendStatus.NoConnection),
            { Status: 429 } => new SendResult(SendStatus.TooMany),
            { Status: 200 or 201 } when Number(response.Body) is { } number => new SendResult(SendStatus.Sent, number),
            _ => new SendResult(SendStatus.Refused),
        };
    }

    private static string? Number(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                && NumberPattern().IsMatch(id.GetString()!)
                ? id.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^R-[A-Za-z0-9-]{1,40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();
}
