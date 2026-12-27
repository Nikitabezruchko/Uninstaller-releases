using Microsoft.Extensions.Time.Testing;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Storage;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Storage;

/// <summary>A default fake Windows world (system volume C:) with the data directory services built on it (S-17: fakes only).</summary>
internal sealed class StorageWorld
{
    public const string Root = @"C:\ProgramData\Uninstaller";
    public const string SettingsPath = Root + @"\settings.json";
    public const string JournalDirectory = Root + @"\journal";
    public const string ForeignSid = "S-1-5-21-1000-1000-1000-1001";

    /// <summary>The marker of our own data directory (ADR-005 p.7).</summary>
    public const string Marker = Root + @"\.uninstaller-data";

    public StorageWorld(DateTimeOffset? start = null)
    {
        Clock = TestClock.Create(start);
        System = FakeSystem.CreateDefault(time: Clock);
        DataDirectory = new DataDirectory(System.FileSystem, System.Environment, Clock, DataDirectoryLog);
    }

    public FakeTimeProvider Clock { get; }

    public FakeSystem System { get; }

    public FakeFileSystem Fs => System.FileSystem;

    public MutationLog Mutations => System.Mutations;

    public ListLogger<DataDirectory> DataDirectoryLog { get; } = new();

    public ListLogger<SettingsStore> SettingsLog { get; } = new();

    public ListLogger<FileJournal> JournalLog { get; } = new();

    public DataDirectory DataDirectory { get; }

    public SettingsStore CreateSettingsStore() =>
        new(System.FileSystem, System.Environment, DataDirectory, Clock, SettingsLog);

    public SeenProgramsStore CreateSeenProgramsStore() => new(System.FileSystem, DataDirectory, new ListLogger<SeenProgramsStore>());

    public FileJournal CreateJournal() => new(System.FileSystem, DataDirectory, Clock, JournalLog);

    /// <summary>The data directory as an earlier run of the app left it (protected, owner Administrators).</summary>
    public StorageWorld WithPreparedRoot()
    {
        Fs.CreateNewProtectedDirectory(Root, grantUsersRead: true);
        return this;
    }

    public StorageWorld WithSettingsFile(string json)
    {
        Fs.AddFile(SettingsPath, json);
        return this;
    }
}
