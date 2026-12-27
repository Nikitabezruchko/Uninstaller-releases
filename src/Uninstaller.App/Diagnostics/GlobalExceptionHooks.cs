using System.Windows;

namespace Uninstaller.App.Diagnostics;

/// <summary>Connects the three sources of unhandled exceptions to the reporter (ADR-002 p.7). Thin: the logic is in ErrorReporter.</summary>
public static class GlobalExceptionHooks
{
    public static void Attach(Application application, ErrorReporter reporter)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(reporter);

        application.DispatcherUnhandledException += (_, e) =>
        {
            reporter.Report(e.Exception, ErrorOrigin.UiThread);
            e.Handled = true;
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            reporter.Report(e.Exception, ErrorOrigin.UnobservedTask);
            e.SetObserved();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception exception)
            {
                reporter.Report(exception, ErrorOrigin.OtherThread);
            }
        };
    }
}
