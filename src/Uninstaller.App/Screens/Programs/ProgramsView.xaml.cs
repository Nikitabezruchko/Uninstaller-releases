using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Uninstaller.App.Controls;

namespace Uninstaller.App.Screens.Programs;

/// <summary>
/// The programs area. All logic is in <see cref="ProgramsScreenViewModel"/>; this file only does what needs the visual tree:
/// focus (Ctrl+F, Esc, Down) and keeping the first visible row in place when the list changes (F-022 FR-10, F-024 FR-6, FR-14).
/// </summary>
public partial class ProgramsView : UserControl
{
    private ProgramsScreenViewModel? _model;
    private Window? _window;
    private ProgramRowViewModel? _anchor;
    private double _anchorOffset;

    public ProgramsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>Ctrl+F: focus the search field and select its text.</summary>
    public void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _window = Window.GetWindow(this);
        if (_window is not null)
        {
            _window.PreviewKeyDown += OnWindowPreviewKeyDown;
        }

        PlayDepartures(); // the view is created anew when the removal screen closes
    }

    // One removed program folds away; several (a batch) just make the list come in again.
    private void PlayDepartures() => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
    {
        if (_model?.TakeDepartures() is not { Count: > 0 } departed)
        {
            return;
        }

        if (departed.Count == 1)
        {
            ListMotion.Collapse(List, departed[0].Index, departed[0].Row, (DataTemplate)FindResource("Programs.Row"), Departed);
        }
        else
        {
            ListMotion.Stagger(List);
        }
    });

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_window is not null)
        {
            _window.PreviewKeyDown -= OnWindowPreviewKeyDown;
            _window = null;
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            FocusSearch();
            e.Handled = true;
        }
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control && _model is { IsMultiSelect: true }
            && Keyboard.FocusedElement is not TextBox)
        {
            _model.SelectAllVisibleCommand.Execute(null); // F-076 FR-1: the visible rows only
            e.Handled = true;
        }
    }

    /// <summary>F-076 FR-1: Ctrl+click / Shift+click on a row turns the check mode on; the view only finds the row.</summary>
    private void OnListPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        var ctrl = modifiers.HasFlag(ModifierKeys.Control);
        var shift = modifiers.HasFlag(ModifierKeys.Shift);
        if ((!ctrl && !shift) || _model is null || e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        if (ItemsControl.ContainerFromElement(List, source) is ListBoxItem { DataContext: ProgramRowViewModel row })
        {
            _model.ModifierClick(row, ctrl, shift);
            e.Handled = true;
        }
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                if (SearchBox.Text.Length > 0)
                {
                    _model?.ClearSearchCommand.Execute(null); // the first Esc clears, the next one leaves the field
                }
                else
                {
                    Keyboard.ClearFocus();
                    List.Focus();
                }

                e.Handled = true;
                break;
            case Key.Down when _model is { Rows.Count: > 0 }:
                FocusFirstRow();
                e.Handled = true;
                break;
        }
    }

    private void FocusFirstRow()
    {
        if (_model is null || _model.Rows.Count == 0)
        {
            return;
        }

        List.SelectedItem ??= _model.Rows[0];
        List.UpdateLayout();
        (List.ItemContainerGenerator.ContainerFromItem(List.SelectedItem) as ListBoxItem)?.Focus();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_model is not null)
        {
            _model.ListApplying -= OnListApplying;
            _model.ListApplied -= OnListApplied;
            _model.RevealSelectionRequested -= OnRevealSelection;
            _model.PropertyChanged -= OnModelChanged;
        }

        _model = e.NewValue as ProgramsScreenViewModel;
        if (_model is not null)
        {
            _model.ListApplying += OnListApplying;
            _model.ListApplied += OnListApplied;
            _model.RevealSelectionRequested += OnRevealSelection;
            _model.PropertyChanged += OnModelChanged;
        }
    }

    // Another category: its rows come in one after another.
    private void OnModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProgramsScreenViewModel.Title))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ListMotion.Stagger(List));
        }
    }

    private void OnListApplying(object? sender, EventArgs e)
    {
        _anchor = null;
        var stride = Stride();
        if (_model is null || stride <= 0 || FindScrollViewer() is not { VerticalOffset: > 0 } scroll)
        {
            return;
        }

        var index = (int)(scroll.VerticalOffset / stride);
        if (index < _model.Rows.Count)
        {
            _anchor = _model.Rows[index];
            _anchorOffset = scroll.VerticalOffset - (index * stride);
        }
    }

    private void OnListApplied(object? sender, EventArgs e)
    {
        var anchor = _anchor;
        _anchor = null;
        PlayDepartures();
        if (anchor is null || _model is null)
        {
            return;
        }

        var index = _model.Rows.IndexOf(anchor);
        var offset = _anchorOffset;
        if (index >= 0)
        {
            // After layout: the extent of the new content is known only then.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                var stride = Stride();
                if (stride > 0 && FindScrollViewer() is { } scroll)
                {
                    scroll.ScrollToVerticalOffset((index * stride) + offset);
                }
            });
        }
    }

    private void OnRevealSelection(object? sender, EventArgs e)
    {
        if (_model?.SelectedRow is { } row)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => List.ScrollIntoView(row));
        }
    }

    private ScrollViewer? FindScrollViewer() => Descendant<ScrollViewer>(List);

    /// <summary>Height of a row plus the gap between rows, measured on a realized row (rows are of one height).</summary>
    private double Stride() => Descendant<ListBoxItem>(List) is { ActualHeight: > 0 } item ? item.ActualHeight + item.Margin.Top + item.Margin.Bottom : 0;

    private static T? Descendant<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }

            if (Descendant<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}
