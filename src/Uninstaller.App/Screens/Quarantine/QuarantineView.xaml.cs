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
    private IReadOnlyList<object> _shown = [];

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
        _shown = model?.Entries ?? [];
        if (model is not null)
        {
            model.PropertyChanged += OnModelChanged;
        }
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(QuarantineScreenViewModel.Entries) || _model is null)
        {
            return;
        }

        var before = _shown;
        _shown = _model.Entries;
        var rows = before.OfType<QuarantineRecordRow>().Count();
        if (rows != _shown.OfType<QuarantineRecordRow>().Count() + 1)
        {
            return;
        }

        var left = _shown.OfType<QuarantineRecordRow>().Select(Key).ToHashSet();
        for (var i = 0; i < before.Count; i++)
        {
            if (before[i] is QuarantineRecordRow row && !left.Contains(Key(row)))
            {
                var index = i;
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ListMotion.Collapse(
                    Records, index, row, (DataTemplate)FindResource(new DataTemplateKey(typeof(QuarantineRecordRow))), Departed));
                return;
            }
        }
    }

    private static (Guid, bool) Key(QuarantineRecordRow row) => (row.Record.OperationId, row.IsRestored);
}
