using System.Globalization;
using System.Text;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Batch;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Shell;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.Screens.Report;

/// <summary>
/// F-094 FR-3: what the application is doing at this moment, as text. UI thread, memory only: it reads, answers nothing and
/// changes nothing. A part that fails is left out with a note.
/// </summary>
public sealed class ReportContext(
    ShellViewModel shell, ILocalizer localizer, ISettingsStore settings, StartupInfo info,
    Func<UninstallCoordinator> uninstall, Func<BatchCoordinator> batch)
{
    public string Describe()
    {
        var text = new StringBuilder();
        Part(text, "Application", () =>
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Version: {info.AppVersion}");
            text.AppendLine(CultureInfo.InvariantCulture, $"Windows: {info.OsDescription}; elevated={info.IsElevated}");
            text.AppendLine(CultureInfo.InvariantCulture, $"Language: {localizer.Culture.Name}");
        });
        Part(text, "Settings", () =>
        {
            text.AppendLine(settings.Current.ToString());
            text.AppendLine(CultureInfo.InvariantCulture, $"Former quarantine folders: {string.Join("; ", settings.Current.PreviousQuarantineFolders)}");
        });
        Part(text, "Screen", () =>
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Screen: {shell.CurrentScreen?.GetType().Name}");
            if (shell.Dialogs.Current is { } dialog)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"Open question: {dialog.GetType().Name}: {dialog.Title} {dialog.Message}");
            }
        });
        Part(text, "Uninstall", () =>
        {
            if (uninstall() is { } coordinator && (coordinator.Flow ?? coordinator.LastFlow) is { } flow)
            {
                text.AppendLine(coordinator.Flow is null ? "(the last run, already left)" : "(running or on screen)");
                flow.Describe(text);
            }
        });
        Part(text, "Batch", () =>
        {
            if (batch() is { } coordinator && (coordinator.Flow ?? coordinator.LastFlow) is { } flow)
            {
                text.AppendLine(coordinator.Flow is null ? "(the last batch, already left)" : "(running or on screen)");
                flow.Describe(text);
            }
        });
        return text.ToString();
    }

    private static void Part(StringBuilder text, string name, Action write)
    {
        text.AppendLine(CultureInfo.InvariantCulture, $"== {name} ==");
        try
        {
            write();
        }
        catch (Exception e)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"(not collected: {e.GetType().Name}: {e.Message})");
        }
    }
}
