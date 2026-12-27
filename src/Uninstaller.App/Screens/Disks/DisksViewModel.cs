using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Services;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.App.Screens.Disks;

/// <summary>One drive of the side panel.</summary>
/// <param name="Percent">The used share as text.</param>
/// <param name="Free">The free space, the emphasized start of the last line.</param>
/// <param name="OfTotal">The rest of that line.</param>
/// <param name="Used">The used share, 0..1.</param>
public sealed record DiskRow(string Name, string Percent, string Free, string OfTotal, double Used);

/// <summary>The drives above "Quarantine": asked every few seconds, so freed space shows by itself after a removal.</summary>
public sealed partial class DisksViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(3);

    private readonly IDiskSpace _disks;
    private readonly IUiDispatcher _ui;
    private readonly ILocalizer _l;
    private readonly ITimer _timer;
    private IReadOnlyList<DiskSpace> _read = [];
    private int _reading;

    [ObservableProperty]
    private IReadOnlyList<DiskRow> _rows = [];

    public DisksViewModel(IDiskSpace disks, TimeProvider time, IUiDispatcher ui, ILocalizer l)
    {
        _disks = disks ?? throw new ArgumentNullException(nameof(disks));
        ArgumentNullException.ThrowIfNull(time);
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _l = l ?? throw new ArgumentNullException(nameof(l));
        _l.PropertyChanged += OnLocalizerChanged;
        _timer = time.CreateTimer(_ => Read(), null, TimeSpan.Zero, Period);
    }

    public void Dispose()
    {
        _l.PropertyChanged -= OnLocalizerChanged;
        _timer.Dispose();
    }

    // Pool thread. A slow drive must not pile up reads.
    private void Read()
    {
        if (Interlocked.Exchange(ref _reading, 1) != 0)
        {
            return;
        }

        try
        {
            var read = _disks.Read();
            if (!read.SequenceEqual(_read))
            {
                _read = read;
                _ui.Post(Show);
            }
        }
        finally
        {
            Volatile.Write(ref _reading, 0);
        }
    }

    private void Show() =>
        Rows = [.. _read.Select(Row)];

    private DiskRow Row(DiskSpace disk)
    {
        var used = (double)(disk.TotalBytes - disk.FreeBytes) / disk.TotalBytes;
        var free = RowFormatter.Bytes(disk.FreeBytes, _l);
        var total = RowFormatter.Bytes(disk.TotalBytes, _l);

        // "54.2 GB free of 232": the unit is not repeated, unless the two differ ("681 GB free of 1.8 TB").
        var unit = free[free.LastIndexOf(' ')..];
        if (total.EndsWith(unit, StringComparison.Ordinal))
        {
            total = total[..^unit.Length];
        }

        return new DiskRow(
            disk.Name,
            string.Format(_l.Culture, "{0:0}%", used * 100),
            free,
            string.Format(_l.Culture, _l["Disks.OfTotal"], total),
            used);
    }

    private void OnLocalizerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ILocalizer.Culture))
        {
            _ui.Post(Show);
        }
    }
}
