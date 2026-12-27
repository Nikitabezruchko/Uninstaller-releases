using System.Text;

namespace Uninstaller.App.Screens.Programs;

/// <summary>F-022 FR-4: the letter and the color slot (0..7) of the placeholder icon. Deterministic on every machine: no string.GetHashCode.</summary>
public static class PlaceholderTile
{
    public const int Palette = 8;

    public static (string Letter, int Index) For(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return (LetterOf(name), (int)(Fnv1a32(name.ToLowerInvariant()) % Palette));
    }

    public static uint Fnv1a32(string text)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            hash = (hash ^ b) * 16777619u;
        }

        return hash;
    }

    private static string LetterOf(string name)
    {
        foreach (var rune in name.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                return Rune.ToUpperInvariant(rune).ToString();
            }
        }

        return "?";
    }
}
