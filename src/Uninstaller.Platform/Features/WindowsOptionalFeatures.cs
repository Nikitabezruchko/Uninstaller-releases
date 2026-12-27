using System.Management;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Platform.Features;

/// <summary>F-092: Win32_OptionalFeature — names in the language of Windows and the state. Only a query; nothing is changed.</summary>
internal sealed class WindowsOptionalFeatures : IWindowsFeatures
{
    private const uint EnabledState = 1;
    private const uint DisabledState = 2;

    public Task<IReadOnlyList<WindowsFeature>> GetFeaturesAsync(CancellationToken ct) => Task.Run(() => Read(ct), ct);

    private static IReadOnlyList<WindowsFeature> Read(CancellationToken ct)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(@"root\cimv2"), new ObjectQuery("SELECT Name, Caption, InstallState FROM Win32_OptionalFeature"),
                new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(60), ReturnImmediately = true, Rewindable = false });
            using var found = searcher.Get();
            var result = new List<WindowsFeature>();
            foreach (var item in found)
            {
                ct.ThrowIfCancellationRequested();
                using (item)
                {
                    if (item["Name"] is string { Length: > 0 } name)
                    {
                        result.Add(new WindowsFeature(name, item["Caption"] as string, item["InstallState"] switch
                        {
                            EnabledState => true,
                            DisabledState => false,
                            _ => null,
                        }));
                    }
                }
            }

            return result;
        }
        catch (Exception e) when (e is ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            throw new SystemIoException(IoErrorKind.Other, "Win32_OptionalFeature", "The optional features of Windows cannot be read.", innerException: e);
        }
    }
}
