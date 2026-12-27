using System.Text.Json;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Storage;

namespace Uninstaller.Core.Settings;

/// <summary>The programs the application has already shown: what is missing here was installed since the last start.</summary>
public interface ISeenProgramsStore
{
    /// <summary>Null when there is no readable list yet (the first start): then nothing counts as new.</summary>
    IReadOnlyCollection<string>? Load();

    void Save(IReadOnlyCollection<string> ids);
}

/// <summary>"&lt;data folder&gt;\seen-programs.json", a JSON array of program ids. Display only: nothing here affects a removal.</summary>
public sealed class SeenProgramsStore(IFileSystem files, DataDirectory dataDirectory, ILogger<SeenProgramsStore> logger) : ISeenProgramsStore
{
    private const string FileName = "seen-programs.json";

    private string FilePath => dataDirectory.RootPath + "\\" + FileName;

    public IReadOnlyCollection<string>? Load()
    {
        try
        {
            return dataDirectory.TryPrepare() ? JsonSerializer.Deserialize<string[]>(files.ReadAllBytes(FilePath)) : null;
        }
        catch (Exception e) when (e is SystemIoException or JsonException)
        {
            logger.LogInformation(e, "Seen programs: no readable list; nothing is shown as new.");
            return null;
        }
    }

    public void Save(IReadOnlyCollection<string> ids)
    {
        try
        {
            if (dataDirectory.TryPrepare())
            {
                files.WriteAllBytesAtomic(FilePath, JsonSerializer.SerializeToUtf8Bytes(ids));
            }
        }
        catch (SystemIoException e)
        {
            logger.LogWarning(e, "Seen programs: not saved.");
        }
    }
}
