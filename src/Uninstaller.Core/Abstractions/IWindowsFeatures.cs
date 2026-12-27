namespace Uninstaller.Core.Abstractions;

/// <summary>One optional feature of Windows. <paramref name="Enabled"/>: null — absent or unknown.</summary>
public sealed record WindowsFeature(string Name, string? Caption, bool? Enabled);

/// <summary>Optional features of Windows, READ-ONLY. A failure is an exception.</summary>
public interface IWindowsFeatures
{
    Task<IReadOnlyList<WindowsFeature>> GetFeaturesAsync(CancellationToken ct);
}
