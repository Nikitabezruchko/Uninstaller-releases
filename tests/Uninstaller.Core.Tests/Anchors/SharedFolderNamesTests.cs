using Uninstaller.Core.Anchors;

namespace Uninstaller.Core.Tests.Anchors;

/// <summary>S-10, F-027 FR-8: which folder names mean "many programs". A program name with an extra word is never such a name.</summary>
public sealed class SharedFolderNamesTests
{
    [Theory]
    [InlineData("Games")]
    [InlineData("GAMES 2")]
    [InlineData("My Games")]
    [InlineData("New folder (2)")]
    [InlineData("portable-apps")]
    [InlineData("Мои игры")]
    [InlineData("Новая папка")]
    [InlineData("Програми")]
    [InlineData("epic  games")]
    [InlineData("SteamLibrary")]
    public void NamesOfManyPrograms(string name) => Assert.True(SharedFolderNames.Contains(name));

    [Theory]
    [InlineData("")]
    [InlineData("2024")]
    [InlineData("Zorbix")]
    [InlineData("Zorbix Games")]
    [InlineData("Game Dev Studio")]
    [InlineData("Tools4U")]
    [InlineData("Игры разума")]
    public void OtherNames(string name) => Assert.False(SharedFolderNames.Contains(name));
}
