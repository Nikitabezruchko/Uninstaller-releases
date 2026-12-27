using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Programs.Msi;

/// <summary>
/// F-018 FR-3/FR-4/FR-6/FR-9: asks Windows Installer (read-only) about every recognized ProductCode, records the answer in
/// <see cref="ProgramData.MsiState"/> and fills ONLY empty fields (Uninstall values always win). One Submit per run.
/// The ProductCode/merge key come from the source, never from here (ADR-011 p.1).
/// </summary>
public sealed class MsiEnricher(IMsiInstaller msi, ILogger<MsiEnricher> log) : IProgramEnricher
{
    public string Id => "msi";
    public bool AffectsOwnership => true;

    public Task EnrichAsync(CatalogSnapshot current, IPatchSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(sink);
        return Task.Run(() => Run(current, sink, ct), ct);
    }

    private void Run(CatalogSnapshot current, IPatchSink sink, CancellationToken ct)
    {
        var cache = new Dictionary<(string Code, MsiContext Context), (MsiRegistration State, MsiProductInfo? Info)>();
        var patches = new List<ProgramPatch>();
        var warned = false;
        foreach (var program in current.Programs)
        {
            if (sink.Scope is { } scope && !scope.Contains(program.Id.Value))
            {
                continue;
            }

            var data = program.Data;
            if (data.InstallerType != InstallerType.Msi || data.ProductCode is not { } code)
            {
                continue;
            }

            var context = data.Scope == InstallScope.CurrentUser ? MsiContext.CurrentUser : MsiContext.Machine;
            if (!cache.TryGetValue((code, context), out var answer))
            {
                ct.ThrowIfCancellationRequested();
                answer = Query(code, context, ref warned);
                cache[(code, context)] = answer;
            }

            var (state, info) = answer;
            patches.Add(new ProgramPatch(program.Id, d => Apply(d, state, info)));
        }

        sink.Submit(patches);
    }

    private (MsiRegistration, MsiProductInfo?) Query(string code, MsiContext context, ref bool warned)
    {
        try
        {
            return msi.GetProductInfo(code, context) is { } info ? (MsiRegistration.Registered, info) : (MsiRegistration.NotRegistered, null);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // An external library: any failure means "not checked", never a failure of the list (FR-9).
            if (!warned)
            {
                warned = true;
                log.LogWarning(e, "Windows Installer query for {ProductCode} failed; MSI state stays 'not checked' (further failures are logged at debug level).", code);
            }
            else
            {
                log.LogDebug(e, "Windows Installer query for {ProductCode} failed.", code);
            }

            return (MsiRegistration.NotChecked, null);
        }
    }

    private static ProgramData Apply(ProgramData data, MsiRegistration state, MsiProductInfo? info)
    {
        data = data with { MsiState = state };
        if (state != MsiRegistration.Registered || info is null)
        {
            return data;
        }

        if (data.InstallDate is null || data.InstallDateFromKeyTime)
        {
            if (info.InstallDate is { } date)
            {
                data = data with { InstallDate = date, InstallDateFromKeyTime = false };
            }
        }

        return data with
        {
            InstallLocation = data.InstallLocation ?? (info.InstallLocation is { } location ? new RegText(location, false) : null),
            Publisher = data.Publisher ?? info.Publisher,
            Version = data.Version ?? info.Version,
        };
    }
}
