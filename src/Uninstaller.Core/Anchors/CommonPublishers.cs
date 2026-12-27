namespace Uninstaller.Core.Anchors;

/// <summary>F-010 FR-8.1: built-in common publishers (clean names, ordinal ignore case).</summary>
internal static class CommonPublishers
{
    private static readonly HashSet<string> Names = new(
        [
            "Microsoft", "Google", "Apple", "Adobe", "Intel", "NVIDIA", "AMD", "Advanced Micro Devices", "Oracle", "IBM", "Mozilla",
            "Valve", "Epic Games", "Electronic Arts", "Ubisoft", "Riot Games", "Blizzard Entertainment", "Realtek", "Logitech",
            "Corsair", "Razer", "ASUS", "ASUSTeK Computer", "Dell", "HP", "Hewlett-Packard", "Lenovo", "Samsung", "Tencent",
            "JetBrains", "Autodesk",
        ],
        StringComparer.OrdinalIgnoreCase);

    public static bool Contains(string cleanPublisher) => Names.Contains(cleanPublisher);
}
