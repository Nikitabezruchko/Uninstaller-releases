using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Msi;
using Uninstaller.Core.Programs.Registry;

namespace Uninstaller.Core.Uninstall;

/// <summary>
/// F-045: an MSI program is removed only by the system msiexec with the verified ProductCode. No command line of an Uninstall
/// entry (the product's or a wrapper's) is ever started, and a failed verification never falls back to one.
/// </summary>
public sealed partial class RegistryUninstallMethod
{
    internal sealed record MsiTarget(string Code, MsiContext Context, ImmutableArray<UninstallKeyOrigin> Keys);

    private enum MsiVerification
    {
        Verified,
        Removed,
        Failed,
    }

    private static bool IsMsi(InstalledProgram program) =>
        program.SourceId == RegistryProgramSource.SourceId && program.Data.InstallerType == InstallerType.Msi;

    /// <summary>Null — the catalog data does not name one product and the exact location of every linked key.</summary>
    internal static MsiTarget? MsiTargetOf(InstalledProgram program)
    {
        var code = program.Data.ProductCode;
        if (!Guid.TryParseExact(code, "B", out var guid) || program.LinkedKeys.IsDefaultOrEmpty || program.Registrations.IsDefault
            || program.LinkedKeys.Length != program.Registrations.Length)
        {
            return null;
        }

        var keys = ImmutableArray.CreateBuilder<UninstallKeyOrigin>(program.LinkedKeys.Length);
        for (var i = 0; i < program.LinkedKeys.Length; i++)
        {
            var data = program.Registrations[i];
            if (!string.Equals(data.ProductCode, code, StringComparison.OrdinalIgnoreCase)
                || LocateKey(data.KeyName, program.LinkedKeys[i]) is not { } origin)
            {
                return null;
            }

            keys.Add(origin);
        }

        if (ContextOf(program) is not { } context) return null;
        return new MsiTarget(guid.ToString("B").ToUpperInvariant(), context, keys.MoveToImmutable());
    }

    /// <summary>The context is the scope of the product's OWN entry (subkey = ProductCode, WindowsInstaller=1), because a
    /// wrapper in another hive may be the primary record. Without such an entry — the primary scope. Null — the product's own
    /// entries disagree.</summary>
    private static MsiContext? ContextOf(InstalledProgram program)
    {
        var scopes = program.Registrations
            .Where(x => x.WindowsInstaller && string.Equals(x.KeyName, program.Data.ProductCode, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Scope).Distinct().ToArray();
        if (scopes.Length > 1) return null;
        var scope = scopes.Length == 1 ? scopes[0] : program.Data.Scope;
        return scope == InstallScope.CurrentUser ? MsiContext.CurrentUser : MsiContext.Machine;
    }

    private UninstallerCheck MsiExec()
    {
        if (environment.GetKnownFolder(KnownFolder.Windows) is not { } windows || !Path.IsPathFullyQualified(windows))
        {
            return new(null, NativeReason.CheckError);
        }

        var path = Path.Combine(windows, "System32", "msiexec.exe");
        try
        {
            return files.GetEntry(path) is { IsDirectory: false } ? new(path, null) : new(null, NativeReason.MissingFile);
        }
        catch (SystemIoException ex)
        {
            log.LogWarning(ex, "Cannot find the system msiexec");
            return new(null, NativeReason.CheckError);
        }
    }

    private UninstallerCheck CheckMsi(MsiTarget? target) =>
        target is null ? new(null, NativeReason.UnknownRegistration) : MsiExec();

    /// <summary>F-057: a leftover entry of a product Windows Installer does not know cannot be removed by msiexec. A failed read proves nothing.</summary>
    private UninstallerCheck CheckMsiProduct(InstalledProgram program)
    {
        var target = MsiTargetOf(program);
        var check = CheckMsi(target);
        if (!check.Found || target is null) return check;
        try
        {
            // Without the entry the product is already removed: the run says so.
            return msi.GetIsKnownToAnyUser(target.Code) || !target.Keys.Any(KeyPresent) ? check : new(null, NativeReason.ProductNotRegistered);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Cannot check the MSI product {Code}", target.Code);
            return check; // the run verifies the product again and starts nothing on a doubt
        }
    }

    private bool ProductRegistered(string code, MsiContext context) => msi.GetProductInfo(code, context) is not null;

    /// <summary>
    /// BUG-045-01: a per-user product can write its own entry to HKLM (Audacity 4.0), so the hive alone does not name the context.
    /// Only this case is moved to the current user: the product's own HKLM entry, unknown per machine, known for the current user.
    /// On a failed read the target is unchanged and <see cref="VerifyMsi"/> decides.
    /// </summary>
    private MsiTarget ResolveContext(InstalledProgram program, MsiTarget target)
    {
        var ownMachineEntry = target.Keys.Select((key, i) => (key, data: program.Registrations[i])).Any(x =>
            x.key.Hive == RegistryHive.LocalMachine && x.data.WindowsInstaller
            && string.Equals(x.key.KeyName, target.Code, StringComparison.OrdinalIgnoreCase));
        if (target.Context != MsiContext.Machine || !ownMachineEntry) return target;

        try
        {
            return !ProductRegistered(target.Code, MsiContext.Machine) && ProductRegistered(target.Code, MsiContext.CurrentUser)
                ? target with { Context = MsiContext.CurrentUser }
                : target;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Cannot find the context of the MSI product {Code}", target.Code);
            return target;
        }
    }

    private static MsiContext Other(MsiContext context) =>
        context == MsiContext.Machine ? MsiContext.CurrentUser : MsiContext.Machine;

    private bool KeyPresent(UninstallKeyOrigin origin) =>
        registry.KeyExists(origin.Hive, origin.View, UninstallKeyPaths.For(origin.Hive) + @"\" + origin.KeyName);

    /// <summary>FR-2: the registration and ALL linked keys, wrappers included. Anything unclear is <see cref="MsiVerification.Failed"/>.</summary>
    private MsiVerification VerifyMsi(InstalledProgram program, MsiTarget target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var registered = ProductRegistered(target.Code, target.Context);
            var elsewhere = ProductRegistered(target.Code, Other(target.Context));
            var present = target.Keys.Count(KeyPresent);
            if (!registered && !elsewhere && present == 0) return MsiVerification.Removed;
            if (!registered || elsewhere || present != target.Keys.Length) return MsiVerification.Failed;

            for (var i = 0; i < target.Keys.Length; i++)
            {
                var origin = target.Keys[i];
                var path = UninstallKeyPaths.For(origin.Hive) + @"\" + origin.KeyName;
                if (registry.GetKeyInfo(origin.Hive, origin.View, path) is not { IsLink: false }) return MsiVerification.Failed;

                RegistryValue? Read(string name) => registry.GetValue(origin.Hive, origin.View, path, name);
                if (!Matches(program.Registrations[i], Read)) return MsiVerification.Failed;

                var current = new ProgramData
                {
                    WindowsInstaller = UninstallValueParser.ReadFlag(Read("WindowsInstaller")),
                    UninstallString = UninstallValueParser.ReadText(Read("UninstallString")),
                    ModifyPath = UninstallValueParser.ReadText(Read("ModifyPath")),
                };
                if (MsiProductCodeRecognizer.Recognize(origin.KeyName, current) != target.Code) return MsiVerification.Failed;
            }

            return MsiVerification.Verified;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Windows Installer is an external library: any failure means "unknown" (as in MsiEnricher).
            log.LogWarning(ex, "Cannot verify the MSI product {Code}", target.Code);
            return MsiVerification.Failed;
        }
    }

    /// <summary>FR-3: gone only when the registration and every linked key are proven absent.</summary>
    private bool MsiGone(MsiTarget target)
    {
        try
        {
            return !ProductRegistered(target.Code, target.Context) && !ProductRegistered(target.Code, Other(target.Context))
                && !target.Keys.Any(KeyPresent);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Cannot verify the removal of the MSI product {Code}", target.Code);
            return false;
        }
    }

    private (Launch? Launch, NativeResult? Refusal) PrepareMsi(NativeResult initial, CancellationToken ct)
    {
        var program = initial.Program;
        var target = MsiTargetOf(program);
        var check = CheckMsi(target);
        if (check.Executable is not { } executable || target is null)
        {
            return (null, initial with { Outcome = NativeOutcome.NotFound, Reason = check.Reason });
        }

        // Resolved once: a context that changes before the start fails the second verification.
        target = ResolveContext(program, target);

        NativeResult? Refuse(CancellationToken token) => VerifyMsi(program, target, token) switch
        {
            MsiVerification.Verified => null,
            MsiVerification.Removed => initial with { Outcome = NativeOutcome.AlreadyRemoved, EntryGone = true },
            _ => initial with { Outcome = NativeOutcome.StartFailed, Reason = NativeReason.VerificationFailed },
        };

        if (Refuse(ct) is { } refusal) return (null, refusal);

        var arguments = $"/x {target.Code} /norestart" + (IsSilent(program) ? " /qn" : "");
        return (new Launch(new(executable, arguments), Refuse, () => MsiGone(target)), null);
    }
}
