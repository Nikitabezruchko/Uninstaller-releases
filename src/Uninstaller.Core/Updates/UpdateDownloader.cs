using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Updates;

/// <summary>Damaged: the hash, the size or a redirect that is not https.</summary>
public enum UpdateDownloadStatus
{
    Ready,
    Damaged,
    Failed,
    Cancelled,
}

/// <summary>F-081 FR-5: downloads the package of a verified manifest; anything but a full match is deleted.</summary>
public sealed class UpdateDownloader(
    UpdateConfig config, UpdateFolder folder, IUpdateFiles files, IUpdateTransport transport, TimeProvider time, ILogger<UpdateDownloader> log)
{
    public Task<UpdateDownloadStatus> DownloadAsync(UpdateManifest manifest, IProgress<double>? progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return Task.Run(() => DownloadCoreAsync(manifest, progress, cancellationToken), CancellationToken.None);
    }

    private async Task<UpdateDownloadStatus> DownloadCoreAsync(UpdateManifest manifest, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (!config.IsActive || !folder.Prepare())
        {
            return UpdateDownloadStatus.Failed;
        }

        var path = folder.FileFor(manifest.Version);
        folder.Claim(path);
        folder.Delete(path);
        UpdateDownloadStatus status;
        try
        {
            status = await ReceiveAsync(manifest, path, progress, cancellationToken).ConfigureAwait(false);
            if (status == UpdateDownloadStatus.Ready)
            {
                using var pin = files.OpenPinned(path);
                if (!await UpdatePackage.MatchesAsync(pin.Content, manifest, cancellationToken).ConfigureAwait(false))
                {
                    status = UpdateDownloadStatus.Damaged;
                }
            }
        }
        catch (InsecureRedirectException e)
        {
            log.LogWarning("Update package refused: {Reason}", e.Message);
            status = UpdateDownloadStatus.Damaged;
        }
#pragma warning disable CA1031 // FR-7: network and disk errors never reach the application.
        catch (Exception e)
#pragma warning restore CA1031
        {
            status = cancellationToken.IsCancellationRequested ? UpdateDownloadStatus.Cancelled : UpdateDownloadStatus.Failed;
            log.LogInformation(e, "The update package was not downloaded ({Url}): {Status}.", UpdateHttp.ForLog(manifest.Package), status);
        }

        // The write stream and the pin are closed by now.
        if (status == UpdateDownloadStatus.Ready)
        {
            folder.Clean(keep: path);
        }
        else
        {
            folder.Delete(path);
        }

        return status;
    }

    private async Task<UpdateDownloadStatus> ReceiveAsync(
        UpdateManifest manifest, string path, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        // 10 s for the headers and 10 s for each pause of the body.
        using var timeout = new CancellationTokenSource(UpdateHttp.Timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        using var response = await UpdateHttp
            .GetAsync(transport, manifest.Package, UpdateHttp.UserAgent(config.Current), linked.Token).ConfigureAwait(false);
        if (response.Status != 200)
        {
            return UpdateDownloadStatus.Failed;
        }

        if (response.Length is { } length && length != manifest.Size)
        {
            return UpdateDownloadStatus.Damaged;
        }

        var output = files.CreateNew(path);
        await using (output.ConfigureAwait(false))
        {
            var buffer = new byte[81920];
            long total = 0;
            while (true)
            {
                timeout.CancelAfter(UpdateHttp.Timeout);
                var read = await response.Body.ReadAsync(buffer, linked.Token).AsTask().WaitAsync(linked.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > manifest.Size)
                {
                    return UpdateDownloadStatus.Damaged;
                }

                await output.WriteAsync(buffer.AsMemory(0, read), linked.Token).ConfigureAwait(false);
                progress?.Report((double)total / manifest.Size);
            }

            await output.FlushAsync(linked.Token).ConfigureAwait(false);
            return total == manifest.Size ? UpdateDownloadStatus.Ready : UpdateDownloadStatus.Damaged;
        }
    }
}
