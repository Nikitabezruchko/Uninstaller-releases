namespace Uninstaller.Testing.Scenarios;

/// <summary>Worlds shared by several F-087 scenarios. Extend with new builders; do not change what an existing one builds.</summary>
public static class ScenarioWorlds
{
    public const string Discord = ScenarioWorld.Local + @"\Discord";
    public const string DiscordData = ScenarioWorld.Roaming + @"\discord";
    public const string Steam = @"C:\Program Files (x86)\Steam";
    public const string SomeGame = Steam + @"\steamapps\common\Some Game";

    /// <summary>Discord next to Steam with the game "Some Game" (both of which carry Discord libraries).</summary>
    public static ScenarioWorld DiscordAndSteam(string steamLocation = Steam) => new ScenarioWorld()
        .Program("Discord", "Discord", Discord, $"\"{Discord}\\Update.exe\" --uninstall", "Discord Inc.")
        .Program("Steam", "Steam", steamLocation, $"\"{Steam}\\uninstall.exe\"", "Valve Corporation")
        .Program("Steam App 100", "Some Game", SomeGame, $"\"{Steam}\\steam.exe\" steam://uninstall/100", "Some Studio")
        .File(
            Discord + @"\Update.exe",
            Discord + @"\app-1.0\Discord.exe",
            DiscordData + @"\settings.json",
            Steam + @"\steam.exe",
            Steam + @"\uninstall.exe",
            Steam + @"\config\config.vdf",
            Steam + @"\bin\discord_game_sdk.dll",
            SomeGame + @"\game.exe",
            SomeGame + @"\discord-rpc.dll")
        .UserKey(@"Software\Discord");
}
