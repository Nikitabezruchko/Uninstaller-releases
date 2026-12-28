using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Screens.Report;

namespace Uninstaller.App.Shell;

/// <summary>
/// The Frost main window (F-013). Code-behind is visual only: dragging, window state, hook for Snap Layouts, initial size on a small
/// screen. Everything else is in <see cref="ShellViewModel"/>.
/// </summary>
public partial class MainWindow : Window
{
    private const double DefaultWidth = 1100;
    private const double DefaultHeight = 720;

    private readonly IDialogService _dialogs;
    private readonly IWindowCloseGuard? _closeGuard;
    private readonly ReportService? _report;
    private bool _closePending;
    private bool _closeApproved;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4.5) };

    public MainWindow(ShellViewModel viewModel, IDialogService dialogs, IWindowCloseGuard? closeGuard = null, ReportService? report = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(dialogs);
        _dialogs = dialogs;
        _closeGuard = closeGuard;
        InitializeComponent();
        DataContext = viewModel;
        _report = report;
        if (report is not null)
        {
            AttachReport(report);
        }

        SourceInitialized += OnSourceInitialized;
        Closing += OnClosing;
        viewModel.Dialogs.PropertyChanged += OnDialogsChanged;
        viewModel.Notices.PropertyChanged += OnNoticesChanged;
        _toastTimer.Tick += (_, _) => viewModel.Notices.Toast = null;
        Closed += (_, _) =>
        {
            _toastTimer.Stop();
            viewModel.Notices.PropertyChanged -= OnNoticesChanged;
        };
    }

    // F-094: its own dialog layer on top. While it is open nothing below takes the keyboard or the mouse, so a question of a
    // running scenario waits unanswered; afterwards the focus goes back to it.
    private void AttachReport(ReportService report)
    {
        ReportLayer.DataContext = report.Host;
        ReportButton.Command = report.OpenCommand;
        ReportButton.Visibility = Visibility.Visible;
        ReportSlot.Visibility = Visibility.Visible;
        ReportSlot.LayoutUpdated += (_, _) => PlaceReportButton();
        report.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ReportService.IsOpen))
            {
                return;
            }

            Lower.IsEnabled = !report.IsOpen;
            if (!report.IsOpen)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Input, DialogLayer.Refocus);
            }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (report.IsOpen && (e.Key == Key.F5 || (e.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control)))
            {
                e.Handled = true;
            }
        };
    }

    private void PlaceReportButton()
    {
        if (!ReportSlot.IsVisible || !Body.IsAncestorOf(ReportSlot))
        {
            return;
        }

        var at = ReportSlot.TranslatePoint(default, Body);
        var margin = new Thickness(at.X, at.Y, 0, 0);
        if (ReportButton.Margin != margin || ReportButton.Width != ReportSlot.ActualWidth || ReportButton.Height != ReportSlot.ActualHeight)
        {
            ReportButton.Margin = margin;
            ReportButton.Width = ReportSlot.ActualWidth;
            ReportButton.Height = ReportSlot.ActualHeight;
        }
    }

    // The toast: shown with a short rise, hidden after a few seconds; the timer waits while the pointer is on it.
    private void OnNoticesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(UiNotices.Toast))
        {
            return;
        }

        _toastTimer.Stop();
        var show = ((UiNotices)sender!).Toast is not null;
        Toast.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            return;
        }

        _toastTimer.Start();
        if (SystemParameters.ClientAreaAnimation)
        {
            var rise = new TranslateTransform();
            Toast.RenderTransform = rise;
            var time = TimeSpan.FromMilliseconds(160);
            Toast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, time) { FillBehavior = FillBehavior.Stop });
            rise.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, time) { FillBehavior = FillBehavior.Stop });
        }
    }

    // F-014 FR-12: open and queued dialogs end as "cancelled" before the window goes away. F-061 FR-11: while the removal flow
    // runs, the window stays until the user has confirmed and the flow has stopped.
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closePending)
        {
            e.Cancel = true; // the question is already on screen
            return;
        }

        _report?.Close(); // a question about closing must not hide under the report
        _dialogs.CancelAll();
        if (_closeApproved || _closeGuard is not { NeedsConfirmation: true })
        {
            return;
        }

        e.Cancel = true;
        _closePending = true;
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal; // F-060 FR-5: the question is shown in a restored window (Show is not allowed while closing)
        }
        Dispatcher.BeginInvoke(ConfirmAndClose);
    }

    // async void: a dispatcher callback; the guard logs its own failures and answers "stay".
    private async void ConfirmAndClose()
    {
        var close = await _closeGuard!.ConfirmCloseAsync();
        _closePending = false;
        if (close)
        {
            _closeApproved = true;
            Close();
        }
    }

    private void OnToastEnter(object sender, MouseEventArgs e) => _toastTimer.Stop();

    private void OnToastLeave(object sender, MouseEventArgs e)
    {
        if (Toast.Visibility == Visibility.Visible)
        {
            _toastTimer.Start();
        }
    }

    private void OnDialogsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DialogHostViewModel.Current) && ((DialogHostViewModel)sender!).Current is not null)
        {
            WindowAttention.FlashIfMinimized(this);
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        FitToWorkArea();
        new WindowHook(this, MaximizeButton).Attach();
    }

    /// <summary>1100x720 or the work area if smaller (not below the minimum); a work area below the minimum — maximized.</summary>
    private void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        if (area.Width < MinWidth || area.Height < MinHeight)
        {
            WindowState = WindowState.Maximized;
            return;
        }

        Width = Math.Max(MinWidth, Math.Min(DefaultWidth, area.Width));
        Height = Math.Max(MinHeight, Math.Min(DefaultHeight, area.Height));
        Left = area.Left + ((area.Width - Width) / 2);
        Top = area.Top + ((area.Height - Height) / 2);
    }

    private void OnTitleBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            if (ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip)
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            }

            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnTitleBarMouseRightButtonUp(object sender, MouseButtonEventArgs e) =>
        SystemCommands.ShowSystemMenu(this, PointToScreen(e.GetPosition(this)));

    private void OnMinimize(object sender, ExecutedRoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void OnMaximize(object sender, ExecutedRoutedEventArgs e) => SystemCommands.MaximizeWindow(this);

    private void OnRestore(object sender, ExecutedRoutedEventArgs e) => SystemCommands.RestoreWindow(this);

    private void OnClose(object sender, ExecutedRoutedEventArgs e) => SystemCommands.CloseWindow(this);
}
