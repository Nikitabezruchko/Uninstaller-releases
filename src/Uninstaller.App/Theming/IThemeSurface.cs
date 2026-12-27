namespace Uninstaller.App.Theming;

/// <summary>Puts a theme on screen: the color dictionary and the WPF-UI theme. UI thread only.</summary>
public interface IThemeSurface
{
    void Show(bool light);
}
