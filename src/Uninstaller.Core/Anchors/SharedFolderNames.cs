namespace Uninstaller.Core.Anchors;

/// <summary>
/// S-10, F-027 FR-8: folder names people give to a folder with MANY programs or files ("D:\Games", "D:\Софт", "New folder (2)"). An exe
/// inside proves nothing about such a folder as a whole: its other contents may be in no catalog. Data only, never evidence: a folder
/// named after the program itself is judged by its name first. Ordinal ignore case; numbers are ignored ("Games 2").
/// </summary>
internal static class SharedFolderNames
{
    /// <summary>A folder is shared when EVERY word of its name is here.</summary>
    private static readonly HashSet<string> Words = new(
        [
            "all", "app", "application", "applications", "apps", "archive", "archives", "backup", "backups", "common", "data", "desktop",
            "disk", "distr", "documents", "download", "downloads", "emulators", "etc", "exe", "files", "folder", "game", "games", "install",
            "installed", "installs", "media", "misc", "mods", "my", "new", "old", "other", "pc", "portable", "portableapps", "prog", "progs",
            "program", "programs", "projects", "roms", "setup", "soft", "software", "steamlibrary", "stuff", "temp", "tmp", "tool", "tools",
            "util", "utilities", "utils", "various", "work", "xboxgames",

            // Russian.
            "все", "данные", "диск", "документы", "другое", "загрузки", "игра", "игры", "инструменты", "мои", "моё", "мое", "новая", "новые",
            "общая", "общее", "папка", "портативные", "приложения", "программа", "программы", "проекты", "прочее", "работа", "рабочий", "разное",
            "скачанное", "софт", "старое", "старые", "стол", "установленные", "утилиты", "файлы",

            // Ukrainian.
            "гра", "застосунки", "завантаження", "ігри", "інше", "інструменти", "мої", "нова", "нові", "програма", "програми", "проєкти",
            "різне", "робота", "спільна", "спільне", "тека", "утиліти", "файли",
        ],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Libraries of launchers named after the launcher or its company.</summary>
    private static readonly HashSet<string> Names = new(
        ["Steam Library", "Epic Games", "EpicGames", "GOG Games", "Riot Games", "EA Games", "Origin Games", "Ubisoft Games", "Amazon Games"],
        StringComparer.OrdinalIgnoreCase);

    public static bool Contains(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (Names.Contains(NameWords.CollapseWhitespace(name).ToString()))
        {
            return true;
        }

        var known = false;
        foreach (var word in new NameWords(name))
        {
            if (word.IsDigitsOnly)
            {
                continue;
            }

            if (!Words.Contains(name.Substring(word.Start, word.Length)))
            {
                return false;
            }

            known = true;
        }

        return known;
    }
}
