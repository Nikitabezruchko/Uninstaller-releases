using System.Text;
using Microsoft.Extensions.Time.Testing;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Diagnostics;

/// <summary>A log directory stub: the provider tests are about the provider, the directory has its own tests.</summary>
internal sealed class FixedLogDirectory(string? path) : ILogDirectory
{
    public bool IsFolderUnsafe => false;

    public string? Prepare() => path;
}

/// <summary>Fake world for the file log: C:\ProgramData\Uninstaller\logs exists, the clock is at 2026-12-07 10:15:30 (+02:00).</summary>
internal sealed class LogWorld
{
    public const string Logs = @"C:\ProgramData\Uninstaller\logs";
    public static readonly StartupInfo Info = new("1.2.3", "Windows 11 (build 26100)", true, true);

    public LogWorld()
    {
        Clock = TestClock.Create(new DateTimeOffset(2026, 12, 7, 8, 15, 30, TimeSpan.Zero));
        Clock.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("test+2", TimeSpan.FromHours(2), "test+2", "test+2"));
        Files = new FakeFileSystem(time: Clock);
        Files.AddDirectory(Logs);
        Provider = new FileLoggerProvider(Files, new FixedLogDirectory(Logs), Clock, Info);
    }

    public FakeTimeProvider Clock { get; }

    public FakeFileSystem Files { get; }

    public FileLoggerProvider Provider { get; }

    public static string FileOf(string yyyymmdd) => $@"{Logs}\app-{yyyymmdd}.log";

    public string[] Lines(string yyyymmdd) =>
        Encoding.UTF8.GetString(Files.ReadAllBytes(FileOf(yyyymmdd))).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    public void Flush() => Assert.True(Provider.Flush(TimeSpan.FromSeconds(10)));
}
