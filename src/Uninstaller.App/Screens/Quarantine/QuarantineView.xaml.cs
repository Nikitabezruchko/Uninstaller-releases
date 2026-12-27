using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Uninstaller.App.Controls;

namespace Uninstaller.App.Screens.Quarantine;

/// <summary>Visual only; the state and the commands are in the ViewModel. A record that is gone folds away from the list.</summary>
public partial class QuarantineView : UserControl
{
    private QuarantineScreenViewModel? _model;
    private IReadOnlyList<QuarantineRecordRow> _shown = [];

    public QuarantineView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => Watch(e.NewValue as QuarantineScreenViewModel);
        Unloaded += (_, _) => Watch(null); // the ViewModel outlives the view
        Loaded += (_, _) => Watch(DataContext as QuarantineScreenViewModel);
    }

    private void Watch(QuarantineScreenViewModel? model)
    {
        if (_model is not null)
        {
            _model.PropertyChanged -= OnModelChanged;
        }

        _model = model;
        _shown = model?.Rows ?? [];
        if (model is not null)
        {
            model.PropertyChanged += OnModelChanged;
        }
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(QuarantineScreenViewModel.Rows) || _model is null)
        {
            return;
        }

        var before = _shown;
        _shown = _model.Rows;
        if (before.Count != _shown.Count + 1)
        {
            return;
        }

        var left = _shown.Select(r => r.Record.OperationId).ToHashSet();
        for (var i = 0; i < before.Count; i++)
        {
            if (!left.Contains(before[i].Record.OperationId))
            {
                var (index, row) = (i, before[i]);
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
                    () => ListMotion.Collapse(Records, index, row, (DataTemplate)FindResource("Quarantine.Row"), Departed));
                return;
            }
        }
    }
}
