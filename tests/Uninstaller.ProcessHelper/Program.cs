using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

// No external targets: work only in the test directory containing the copied apphost.
var root = Environment.CurrentDirectory;
if (!File.Exists(Path.Combine(root, "sandbox.marker")))
{
    return 1;
}

if (args is ["exit", "two words"])
{
    return 42;
}

if (args is ["spawn", "5" or "60"])
{
    var copy = Directory.CreateDirectory(Path.Combine(root, "child copy"));
    foreach (var file in Directory.GetFiles(root, "Uninstaller.ProcessHelper.*"))
    {
        File.Copy(file, Path.Combine(copy.FullName, Path.GetFileName(file)));
    }

    using var child = Process.Start(new ProcessStartInfo(Path.Combine(copy.FullName, "Uninstaller.ProcessHelper.exe"))
    {
        UseShellExecute = false,
        ArgumentList = { "child", args[1] },
        WorkingDirectory = root,
    });
    return 0;
}

if (args is ["child", "5" or "60"])
{
    var duration = TimeSpan.FromSeconds(int.Parse(args[1], CultureInfo.InvariantCulture));
    var timer = Stopwatch.StartNew();
    File.WriteAllText("starting", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    File.Move("starting", "ready");
    while (timer.Elapsed < duration && !File.Exists("stop"))
    {
        await Task.Delay(25);
    }

    return 7;
}

if (args is ["window" or "windowless"])
{
    // The console window (if any) must not count. The test window is off-screen and never takes the focus.
    _ = Native.FreeConsole();
    if (args[0] == "window")
    {
        const uint noActivateToolWindow = 0x08000080;
        const uint visiblePopup = 0x90000000;
        if (Native.CreateWindowExW(noActivateToolWindow, "Static", "", visiblePopup, -30000, -30000, 50, 50, 0, 0, 0, 0) == 0)
        {
            return 3;
        }
    }

    Thread.Sleep(2500); // the window belongs to this thread: no await
    return 0;
}

return 2;

internal static class Native
{
    [DllImport("kernel32.dll")]
    internal static extern int FreeConsole();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint param);
}
