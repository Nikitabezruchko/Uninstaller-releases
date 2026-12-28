using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Uninstaller.App.Dialogs;

/// <summary>
/// The overlay of the dialogs inside the main window (F-014 FR-1, FR-11, FR-14). Visual only: appearance/disappearance animation,
/// keyboard focus on open and its return on close. DataContext — <see cref="DialogHostViewModel"/>.
/// </summary>
public partial class DialogHostView : UserControl
{
    private static readonly Duration ShowTime = new(TimeSpan.FromMilliseconds(150));
    private static readonly Duration HideTime = new(TimeSpan.FromMilliseconds(100));

    private DialogHostViewModel? _host;
    private readonly ScaleTransform CardScale = new(1, 1);
    private IInputElement? _focusBefore;

    public DialogHostView()
    {
        InitializeComponent();
        Card.RenderTransform = CardScale;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_host is not null)
        {
            _host.PropertyChanged -= OnHostChanged;
        }

        _host = e.NewValue as DialogHostViewModel;
        if (_host is not null)
        {
            _host.PropertyChanged += OnHostChanged;
            Apply(_host.Current);
        }
    }

    /// <summary>F-094: the focus returns to the open dialog after a layer above it has gone.</summary>
    public void Refocus()
    {
        if (_host?.Current is not null)
        {
            Card.FocusDefault();
        }
    }

    private void OnHostChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DialogHostViewModel.Current))
        {
            Apply(_host?.Current);
        }
    }

    private void Apply(DialogViewModel? dialog)
    {
        if (dialog is not null)
        {
            Open(dialog);
        }
        else
        {
            Close();
        }
    }

    private void Open(DialogViewModel dialog)
    {
        BeginAnimation(OpacityProperty, null);
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _focusBefore ??= Keyboard.FocusedElement;
        Card.DataContext = dialog;
        IsHitTestVisible = true;
        Visibility = Visibility.Visible;

        if (AnimationsEnabled)
        {
            Opacity = 0;
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, ShowTime));
            foreach (var property in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
            {
                CardScale.BeginAnimation(property, new DoubleAnimation(0.94, 1, ShowTime) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.6 } });
            }
        }
        else
        {
            Opacity = 1;
        }

        // Focus after the card is laid out.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, Card.FocusDefault);
    }

    private void Close()
    {
        var before = _focusBefore;
        _focusBefore = null;
        IsHitTestVisible = false;
        if (AnimationsEnabled)
        {
            var fade = new DoubleAnimation(Opacity, 0, HideTime);
            fade.Completed += (_, _) => Collapse();
            BeginAnimation(OpacityProperty, fade);
        }
        else
        {
            Collapse();
        }

        if (before is UIElement { IsVisible: true } element)
        {
            element.Focus();
        }
    }

    private void Collapse()
    {
        // A new dialog may have been opened while this one was fading out.
        if (_host?.Current is not null)
        {
            return;
        }

        BeginAnimation(OpacityProperty, null);
        Visibility = Visibility.Collapsed;
        Card.DataContext = null;
    }

    private static bool AnimationsEnabled => SystemParameters.ClientAreaAnimation;

    private void OnBackdropMouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;
}
