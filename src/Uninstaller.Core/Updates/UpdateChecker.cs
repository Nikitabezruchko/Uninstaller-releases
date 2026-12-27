using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Updates;

public enum UpdateCheckStatus
{
    Inactive,
    NotDue,
    UpToDate,
    Available,
    Rejected,
    Failed,
}

public sealed record UpdateCheckResult(UpdateCheckStatus Status, UpdateManifest? Manifest = null);

/// <summary>F-081 FR-1…FR-3, FR-7. Nothing is thrown: a failure is a status.</summary>
public sealed class UpdateChecker(
    UpdateConfig config, ISettingsStore settings, IUpdateTransport transport, TimeProvider time, ILogger<UpdateChecker> log)
{
    private static readonly TimeSpan Period = TimeSpan.FromHours(24);
    private DateTimeOffset? _lastInMemory;

    public async Task<UpdateCheckResult> CheckAsync(bool manual, CancellationToken cancellationToken = default)
    {
        if (!config.IsActive)
        {
            return new(UpdateCheckStatus.Inactive);
        }

        try
        {
            var current = settings.Current;
            var now = time.GetUtcNow();
            var last = _lastInMemory ?? current.LastUpdateCheckUtc;
            if (!manual && (!current.CheckUpdatesAutomatically || (last is { } at && at <= now && now - at < Period)))
            {
                return new(UpdateCheckStatus.NotDue);
            }

            // Written BEFORE the request, so a failed attempt counts too (FR-7).
            _lastInMemory = now;
            await RememberAsync(now, cancellationToken).ConfigureAwait(false);
            return await RequestAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // FR-7: no error of the check affects the application.
        catch (Exception e)
#pragma warning restore CA1031
        {
            log.LogInformation(e, "Update check failed ({Url}).", UpdateHttp.ForLog(config.ManifestUrl!));
            return new(UpdateCheckStatus.Failed);
        }
    }

    private async Task RememberAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var saved = await settings.UpdateAsync(s => s with { LastUpdateCheckUtc = now }, cancellationToken).ConfigureAwait(false);
        if (saved != SettingsSaveResult.Saved)
        {
            log.LogWarning("The date of the update check could not be saved: {Result}.", saved);
        }
    }

    private async Task<UpdateCheckResult> RequestAsync(CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(UpdateHttp.Timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var content = new MemoryStream();
        try
        {
            using var response = await UpdateHttp
                .GetAsync(transport, config.ManifestUrl!, UpdateHttp.UserAgent(config.Current), linked.Token).ConfigureAwait(false);
            if (response.Status != 200)
            {
                log.LogInformation("Update check: status {Status} ({Url}).", response.Status, UpdateHttp.ForLog(config.ManifestUrl!));
                return new(UpdateCheckStatus.Failed);
            }

            var buffer = new byte[4096];
            int read;
            while ((read = await response.Body.ReadAsync(buffer, linked.Token).AsTask().WaitAsync(linked.Token).ConfigureAwait(false)) > 0)
            {
                content.Write(buffer, 0, read);
                if (content.Length > UpdateManifestCodec.MaxEnvelopeBytes)
                {
                    break; // rejected by the codec
                }
            }
        }
        catch (InsecureRedirectException e)
        {
            log.LogWarning("Update manifest rejected: {Reason}", e.Message);
            return new(UpdateCheckStatus.Rejected);
        }

        if (!UpdateManifestCodec.TryRead(content.ToArray(), config.PublicKey, out var manifest, out var reason))
        {
            log.LogWarning("Update manifest rejected: {Reason} ({Url}).", reason, UpdateHttp.ForLog(config.ManifestUrl!));
            return new(UpdateCheckStatus.Rejected);
        }

        var skipped = manifest!.Version.ToString() == settings.Current.SkippedUpdateVersion;
        return manifest.Version.CompareTo(config.Current) > 0 && !skipped
            ? new(UpdateCheckStatus.Available, manifest)
            : new(UpdateCheckStatus.UpToDate);
    }
}
