namespace Uninstaller.Core.Scanning;

/// <summary>F-028 as seen by the uninstall workflow (F-054): <see cref="LeftoverScanner.ScanAsync"/>.</summary>
public interface ILeftoverScanner
{
    Task<ScanResult> ScanAsync(ScanRequest request, IProgress<ScanProgress>? progress, CancellationToken ct);
}
