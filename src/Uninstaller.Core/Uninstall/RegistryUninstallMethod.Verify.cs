using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;

namespace Uninstaller.Core.Uninstall;

public interface IInstallerInspector
{
    Task<InstallerInfo> InspectAsync(InstalledProgram program, CancellationToken ct);
}

public sealed partial class RegistryUninstallMethod : IInstallerInspector
{
    private sealed record Plan(ResolvedUninstallCommand Normal, ResolvedUninstallCommand? Quiet, InstallerInfo Info,
        FileObjectIdentity File, string? Digest, ResolvedUninstallCommand? Registered, InstallerMarkers Markers);

    public Task<InstallerInfo> InspectAsync(InstalledProgram program, CancellationToken ct) => Task.Run(() =>
    {
        program = Own(program);
        if (IsMsi(program))
        {
            // F-045: the family is shown from InstallerType; msiexec /qn is offered for every fully verified product.
            var quiet = MsiExec().Executable is not null && MsiTargetOf(program) is { } target
                && VerifyMsi(program, ResolveContext(program, target), ct) == MsiVerification.Verified;
            return new InstallerInfo(InstallerFamily.Unknown, quiet);
        }

        if (Origin(program) is { } origin && Verify(program, origin, forLaunch: false, ct) is { } plan)
        {
            return plan.Info;
        }

        return new InstallerInfo(InstallerFamily.Unknown, false);
    }, ct);

    private Plan? Verify(InstalledProgram program, UninstallKeyOrigin origin, bool forLaunch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (_parser.Parse(program, out var normal) is not null || normal is null) return null;
            var identity = files.GetQuarantineSourceIdentity(normal.Executable);
            if (identity is null) return null;

            // Limit the inspector probe. During launch hash the whole file even when its ID stays unchanged.
            const int limit = 1024 * 1024;
            using var header = new MemoryStream();
            using var hash = forLaunch ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            files.ReadChunks(normal.Executable, chunk =>
            {
                ct.ThrowIfCancellationRequested();
                hash?.AppendData(chunk.Span);
                header.Write(chunk.Span[..Math.Min(chunk.Length, limit - (int)header.Length)]);
                return forLaunch || header.Length < limit;
            });

            var path = UninstallKeyPaths.For(origin.Hive) + @"\" + origin.KeyName;
            RegistryValue? Read(string name) => registry.GetValue(origin.Hive, origin.View, path, name);
            var owner = program.Registrations.First(x => x.UninstallString is not null);
            if (!Matches(owner, Read)) return null;

            var markers = new InstallerMarkers(Read("Inno Setup: Setup Version"), Read("BundleCachePath"), Read("BundleVersion"));
            var cachePath = UninstallValueParser.ReadText(markers.BundleCachePath, stripQuotes: true);
            var cacheMatches = cachePath is not null && _parser.IsSameExecutable(cachePath.Value.Value, normal);
            var family = SilentUninstall.Identify(header.GetBuffer().AsSpan(0, (int)header.Length), markers, cacheMatches, out var conflict);
            ResolvedUninstallCommand? ready = null;
            if (owner.QuietUninstallString is not null && owner.QuietUninstallString == program.Data.QuietUninstallString)
            {
                _parser.Parse(program with { Data = program.Data with { UninstallString = owner.QuietUninstallString } }, out ready);
            }

            var quiet = conflict ? null : SilentUninstall.Select(family, normal, ready);
            if (files.GetQuarantineSourceIdentity(normal.Executable) != identity) return null;
            return new(normal, quiet, new(family, quiet is not null), identity,
                hash is null ? null : Convert.ToHexString(hash.GetHashAndReset()), ready, markers);
        }
        catch (SystemIoException ex)
        {
            log.LogWarning(ex, "Cannot verify uninstall command for {Key}", origin.PhysicalPath);
            return null;
        }
    }

    internal static bool Matches(ProgramData owner, Func<string, RegistryValue?> read) =>
        owner.DisplayName == UninstallValueParser.ReadString(read("DisplayName"))
        && owner.Publisher == UninstallValueParser.ReadString(read("Publisher"))
        && owner.Version == UninstallValueParser.Version(UninstallValueParser.ReadString(read("DisplayVersion")),
            UninstallValueParser.ReadNumber(read("VersionMajor")), UninstallValueParser.ReadNumber(read("VersionMinor")))
        && owner.InstallLocation == UninstallValueParser.ReadText(read("InstallLocation"), stripQuotes: true)
        && owner.SystemComponent == UninstallValueParser.ReadNonZeroFlag(read("SystemComponent"))
        && owner.ReleaseType == UninstallValueParser.ReadString(read("ReleaseType"))
        && owner.ModifyPath == UninstallValueParser.ReadText(read("ModifyPath"))
        && owner.WindowsInstaller == UninstallValueParser.ReadFlag(read("WindowsInstaller"))
        && owner.UninstallString == UninstallValueParser.ReadText(read("UninstallString"))
        && owner.QuietUninstallString == UninstallValueParser.ReadText(read("QuietUninstallString"));
}
