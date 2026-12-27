using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Platform.Interop;
using Windows.ApplicationModel;
using Windows.Management.Deployment;
using Windows.System;

namespace Uninstaller.Platform.Packages;

/// <summary>
/// Store packages of the process user through the WinRT PackageManager — reading only (F-019 NFR-3): FindPackagesForUser("")
/// is the only PackageManager call; nothing is added, removed or registered. Unreadable optional properties become null; a package whose
/// identity cannot be read becomes an entry with an error.
/// </summary>
internal sealed class WindowsPackageManager : IPackageManager
{
    private const int MaxReaders = 8;

    public Task<IReadOnlyList<PackageEntry>> GetInstalledPackagesAsync(CancellationToken ct) => Task.Run(() => Enumerate(ct), ct);

    public Task<bool> GetIsRemovalBlockedAsync(string familyName, CancellationToken ct) => Task.Run(
        () =>
        {
            int result;
            var blocked = 0;
            try
            {
                result = AppxAllUserStore.IsPackageFamilyInUninstallBlocklist(familyName, ref blocked);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                throw new SystemIoException(IoErrorKind.Other, familyName, "The removal policy cannot be queried.", innerException: e);
            }

            return result >= 0
                ? blocked != 0
                : throw new SystemIoException(IoErrorKind.Other, familyName, $"The removal policy cannot be queried (0x{result:X8}).");
        },
        ct);

    private static IReadOnlyList<PackageEntry> Enumerate(CancellationToken ct)
    {
        List<Package> packages;
        try
        {
            packages = [.. new PackageManager().FindPackagesForUser(string.Empty)];
        }
        catch (Exception e)
        {
            throw new SystemIoException(IoErrorKind.Other, "PackageManager", "The package deployment service cannot be queried.", innerException: e);
        }

        // Every property is a call of its own (the localized name alone takes milliseconds), and the list is read for the catalog and
        // before every search: several packages at once, in the order of Windows.
        return [.. packages.AsParallel().AsOrdered().WithCancellation(ct)
            .WithDegreeOfParallelism(Math.Clamp(System.Environment.ProcessorCount, 1, MaxReaders)).Select(ReadEntry)];
    }

    private static PackageEntry ReadEntry(Package package)
    {
        string? fullName = null;
        try
        {
            fullName = package.Id.FullName;
            return new PackageEntry(Read(package, fullName), fullName, null);
        }
        catch (Exception e)
        {
            return new PackageEntry(null, fullName, e.Message);
        }
    }

    private static PackageInfo Read(Package package, string fullName)
    {
        var id = package.Id;
        var v = id.Version;
        return new PackageInfo(
            fullName,
            id.Name,
            id.FamilyName,
            id.Publisher,
            new Version(v.Major, v.Minor, v.Build, v.Revision),
            Map(id.Architecture),
            package.IsFramework ? PackageKind.Framework : package.IsResourcePackage ? PackageKind.Resource : package.IsOptional ? PackageKind.Optional : PackageKind.Main,
            Map(package.SignatureKind),
            Map(package.Status),
            Optional(() => package.DisplayName),
            Optional(() => package.PublisherDisplayName),
            Optional(() => package.InstalledPath),
            Optional(() => package.Logo?.LocalPath),
            Optional(() => (DateTimeOffset?)package.InstalledDate));
    }

    private static T? Optional<T>(Func<T?> read)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return default; // unavailable packages (offline drive) cannot answer; the identity is enough
        }
    }

    private static PackageArchitecture Map(ProcessorArchitecture architecture) => architecture switch
    {
        ProcessorArchitecture.X86 => PackageArchitecture.X86,
        ProcessorArchitecture.X64 => PackageArchitecture.X64,
        ProcessorArchitecture.Arm => PackageArchitecture.Arm,
        ProcessorArchitecture.Arm64 => PackageArchitecture.Arm64,
        ProcessorArchitecture.Neutral => PackageArchitecture.Neutral,
        _ => PackageArchitecture.Unknown,
    };

    private static PackageSignature Map(PackageSignatureKind kind) => kind switch
    {
        PackageSignatureKind.None => PackageSignature.None,
        PackageSignatureKind.Developer => PackageSignature.Developer,
        PackageSignatureKind.Enterprise => PackageSignature.Enterprise,
        PackageSignatureKind.Store => PackageSignature.Store,
        PackageSignatureKind.System => PackageSignature.System,
        _ => PackageSignature.Unknown,
    };

    private static PackageHealth Map(Windows.ApplicationModel.PackageStatus status)
    {
        if (status.PackageOffline || status.DataOffline)
        {
            return PackageHealth.Unavailable;
        }

        if (status.Tampered || status.NeedsRemediation || status.DependencyIssue || status.LicenseIssue)
        {
            return PackageHealth.Corrupted;
        }

        return status.Modified ? PackageHealth.Modified : status.Servicing ? PackageHealth.Servicing : PackageHealth.Ok;
    }
}
