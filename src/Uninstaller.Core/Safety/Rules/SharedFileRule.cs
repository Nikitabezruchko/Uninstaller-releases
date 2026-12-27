using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Safety.Rules;

/// <summary>
/// S-09 (F-029 FR-7): a file is rejected when its SharedDLLs counter (64- or 32-bit view) is above 1 or not a number, or when it is
/// the key path of a Windows Installer component with a client product outside the removal targets. Registered through DI, so it
/// runs in Evaluate AND Recheck (S-14); Recheck reads the counters afresh (AC-15). Files only; other targets are not its business.
/// Read-only.
/// </summary>
public sealed class SharedFileRule(IRegistry registry, PathNormalizer normalizer, ILogger<SharedFileRule> log) : ISafetyRule
{
    public SafetyRuleId Id => SafetyRuleId.S09;

    public SafetyVerdict? Check(SafetyCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (check.Target is not FileSystemTarget { IsDirectory: false } target)
        {
            return null;
        }

        var data = check.Context.GetSharedFileData(() => SharedFileData.Build(registry, normalizer, log));
        var path = target.Path;
        data.SharedDlls.TryGetValue(path, out var entries);
        if (check.IsRecheck)
        {
            // The counter may have grown since the scan: read it now under the path itself and every name of the snapshot.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path.Value };
            foreach (var entry in entries ?? [])
            {
                names.Add(entry.ValueName);
            }

            foreach (var view in (ReadOnlySpan<RegistryView>)[RegistryView.Registry64, RegistryView.Registry32])
            {
                foreach (var name in names)
                {
                    if (registry.GetValue(RegistryHive.LocalMachine, view, SharedFileData.SharedDllsKey, name) is { } value && IsShared(value))
                    {
                        return SafetyVerdict.Reject(SafetyRuleId.S09, SafetyReason.SharedDll, name);
                    }
                }
            }
        }
        else if (entries?.FirstOrDefault(e => e.Value is not null && IsShared(e.Value)) is { } shared)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S09, SafetyReason.SharedDll, shared.ValueName);
        }

        if (!data.MsiClients.TryGetValue(path, out var clients))
        {
            return null;
        }

        var own = new HashSet<string>(
            check.Context.Targets?.All.SelectMany(t => t.Anchors.ProductCodes) ?? [],
            StringComparer.OrdinalIgnoreCase);
        var foreign = clients.Where(c => !own.Contains(c)).Order(StringComparer.Ordinal).ToList();
        if (foreign.Count == 0)
        {
            return null;
        }

        var programs = check.Context.Index?.Foreign
            .Where(p => p.ProductCodes.Any(code => foreign.Contains(code, StringComparer.OrdinalIgnoreCase)))
            .Select(p => p.Id)
            .ToImmutableArray() ?? [];
        return SafetyVerdict.Reject(SafetyRuleId.S09, SafetyReason.SharedMsiComponent, string.Join(",", foreign)) with { Programs = programs };
    }

    /// <summary>AC-17: a DWORD/QWORD above 1 — shared; any other type or a string — conservatively shared.</summary>
    private static bool IsShared(RegistryValue value) => value switch
    {
        RegistryDWordValue dword => dword.Value > 1,
        RegistryQWordValue qword => qword.Value > 1,
        _ => true,
    };
}
