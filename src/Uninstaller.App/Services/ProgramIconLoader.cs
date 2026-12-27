using Microsoft.Extensions.Logging;
using Uninstaller.App.Screens.Programs;
using Uninstaller.Core.Programs.Icons;

namespace Uninstaller.App.Services;

/// <summary>
/// F-021 FR-4: loads the icon of a row when the row becomes visible and cancels the request when it goes away. One request per row at
/// a time; a new request for the same row (a recycled container, another DPI) cancels the previous one. UI thread only, except for the
/// work inside the tasks.
/// </summary>
public sealed class ProgramIconLoader(ProgramIconService service, IconImageFactory factory, IUiDispatcher ui, ILogger<ProgramIconLoader> log)
{
    private static readonly int[] PixelSizes = [36, 45, 54, 72]; // 36 px at 100 %, 125 %, 150 %, 200 %

    private readonly Dictionary<ProgramRowViewModel, (CancellationTokenSource Cancel, int PixelSize)> _requests = [];

    /// <summary>The view's loader (set once at startup); the attached property reaches it from templates.</summary>
    public static ProgramIconLoader? Current { get; set; }

    /// <summary>The icon size in pixels for a monitor scale: the nearest of 36/45/54/72 that is not smaller.</summary>
    public static int PixelSizeFor(double dpiScale) => PixelSizes.FirstOrDefault(s => s >= 36 * dpiScale - 0.01, PixelSizes[^1]);

    public void Request(ProgramRowViewModel row, double dpiScale)
    {
        ArgumentNullException.ThrowIfNull(row);
        var size = PixelSizeFor(dpiScale);
        if (row.Icon is not null && row.IconPixelSize == size)
        {
            return;
        }

        if (_requests.TryGetValue(row, out var current) && current.PixelSize == size && !current.Cancel.IsCancellationRequested)
        {
            return; // already asked (or done) at this size
        }

        Cancel(row);
        var cancel = new CancellationTokenSource();
        _requests[row] = (cancel, size);
        _ = LoadAsync(row, size, cancel);
    }

    /// <summary>The icon source of the row changed: the old request (finished or running) is dropped and a new one is made (F-021 FR-9).</summary>
    public void Refresh(ProgramRowViewModel row, double dpiScale)
    {
        Cancel(row);
        Request(row, dpiScale);
    }

    /// <summary>The row left the screen or its container is reused: a request not yet started never extracts.</summary>
    public void Cancel(ProgramRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (_requests.Remove(row, out var request))
        {
            request.Cancel.Cancel();
            request.Cancel.Dispose();
        }
    }

    private async Task LoadAsync(ProgramRowViewModel row, int size, CancellationTokenSource cancel)
    {
        var token = cancel.Token;
        try
        {
            var data = await service.GetAsync(row.Program.Data, size, token).ConfigureAwait(false);
            var image = data is null ? null : factory.Create(data, size);
            if (image is not null && !token.IsCancellationRequested)
            {
                ui.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                    {
                        row.Icon = image;
                        row.IconPixelSize = size;
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
            // the row went away: nothing to show
        }
        catch (Exception e)
        {
            log.LogDebug(e, "The icon of {Program} could not be shown.", row.Id);
        }
    }
}
