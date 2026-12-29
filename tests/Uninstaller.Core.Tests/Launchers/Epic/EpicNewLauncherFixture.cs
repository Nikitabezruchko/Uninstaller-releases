using System.Text.Json;
using Uninstaller.Core.Abstractions;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Launchers.Epic;

/// <summary>The new Epic Games Launcher (journal of installations) on the fake system; every name is invented (S-17).</summary>
internal static class EpicNewLauncherFixture
{
    public const string Local = @"C:\Users\alice\AppData\Local";
    public const string Folder = Local + @"\Epic Games\Launcher";
    public const string Exe = Folder + @"\EpicGamesLauncher.exe";
    public const string Data = Local + @"\com.epicgames.eglv2";
    public const string JournalFile = Data + @"\installations.jsonl";
    public const string Catalog = Data + @"\cache\prod\catalog-cache.json";
    public const string Summaries = Data + @"\cache\manifest-summaries";

    /// <summary>One installed game: ids are derived from the short name.</summary>
    public sealed record Game(string Name, string Dir, bool Complete = true, string? InstallationId = null)
    {
        public string Iid => InstallationId ?? "1A" + Name;

        public string Line() => JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["installationId"] = Iid,
            ["complete"] = Complete,
            ["dir"] = Dir,
            ["platform"] = "Windows",
            ["namespace"] = "ns" + Name,
            ["itemId"] = "item" + Name,
            ["artifactId"] = Name,
        });

        public string Marker => $@"{Dir}\.egstore\{Iid}.manifest";
    }

    public static void Install(FakeSystem system)
    {
        system.Environment.AddVolume(@"D:\", VolumeKind.Fixed, "NTFS");
        system.FileSystem.AddFile(Exe).AddDirectory(Data);
    }

    public static void WriteJournal(FakeSystem system, params Game[] games) => WriteLines(system, [.. games.Select(g => g.Line())]);

    public static void WriteLines(FakeSystem system, params string[] lines) =>
        WriteRaw(system, $$"""{"version":1,"writtenAt":"2026-01-01T00:00:00Z","entries":{{lines.Length}}}""" + "\n" + string.Join("\n", lines) + "\n");

    public static void WriteRaw(FakeSystem system, string text)
    {
        if (system.FileSystem.Exists(JournalFile))
        {
            system.FileSystem.RemoveByAnotherProcess(JournalFile);
        }

        system.FileSystem.AddFile(JournalFile, text);
    }

    /// <summary>The game's folder with the proof of its installation (.egstore).</summary>
    public static void AddFiles(FakeSystem system, Game game) => system.FileSystem.AddFile(game.Marker).AddFile(game.Dir + @"\play.exe");

    public static void WriteCatalog(FakeSystem system, params (string Name, string Title, string Category, string? MainItem)[] items)
    {
        var map = items.ToDictionary(
            i => "item" + i.Name,
            i => (object)new
            {
                item = new
                {
                    id = "item" + i.Name,
                    @namespace = "ns" + i.Name,
                    title = i.Title,
                    categories = new[] { new { path = i.Category }, new { path = "applications" } },
                    mainGameItem = i.MainItem is null ? null : new { id = i.MainItem },
                },
            });
        system.FileSystem.AddFile(Catalog, JsonSerializer.Serialize(new { items = map, schemaVersion = 1 }));
    }

    /// <summary>The Uninstall entry the new launcher writes for a game (current user).</summary>
    public static void AddEntry(FakeSystem system, Game game, string title, string? location = null) =>
        UninstallKeyBuilder.User(system.Registry, "EpicGames-" + game.Name)
            .Program(title, $"\"{Exe}\" \"com.epicgames.launcher://apps/ns:item:{game.Name}?action=uninstall\"")
            .Text("InstallLocation", location ?? game.Dir)
            .Number("EstimatedSize", 2048);
}
