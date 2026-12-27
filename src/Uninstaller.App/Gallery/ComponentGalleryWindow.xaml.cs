using System.Windows;

namespace Uninstaller.App.Gallery;

/// <summary>Debug-only window with every Frost component, for manual visual checks (F-012 FR-13).</summary>
public partial class ComponentGalleryWindow : Window
{
    public ComponentGalleryWindow()
    {
        InitializeComponent();
        Rows.ItemsSource = Enumerable.Range(1, 500).Select(i => $"Программа / Program {i}").ToArray();
    }
}
