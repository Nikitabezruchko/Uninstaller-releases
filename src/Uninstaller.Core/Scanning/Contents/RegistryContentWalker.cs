using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning.Contents;

/// <summary>
/// Key contents (F-082 FR-10): values and subkeys of the PHYSICAL key (explicit 64-bit view on the physical path). A registry link is
/// an excluded element and never entered (GetKeyInfo); values carry the paths they mention for S-06 (AC-15). Size unknown.
/// </summary>
internal sealed class RegistryContentWalker(
    IRegistry registry,
    PathNormalizer normalizer,
    RegistryValuePathReader values,
    ConsolidationInput input,
    FindingLookup lookup,
    ConcurrentDictionary<Finding, Outcome> results,
    ILogger log) : ContentWalker(input, lookup, results, log)
{
    protected override bool CountsSize => false;

    protected override List<Element> List(FindingTarget container)
    {
        var key = ((RegistryKeyTarget)container).Key;
        var result = new List<Element>();
        foreach (var name in registry.GetValueNames(key.Hive, RegistryView.Registry64, key.PhysicalSubKey))
        {
            var target = new RegistryValueTarget(key, name);
            try
            {
                var value = registry.GetValue(key.Hive, RegistryView.Registry64, key.PhysicalSubKey, name);
                result.Add(new Element(target, ElementKind.Value, ReferencedPaths: values.Read(value)));
            }
            catch (SystemIoException e)
            {
                Log.LogInformation(e, "Scan: value {Target} cannot be read ({Kind}); excluded.", FindingAssembler.Describe(target), e.Kind);
                result.Add(new Element(target, ElementKind.Inaccessible));
            }
        }

        foreach (var name in registry.GetSubKeyNames(key.Hive, RegistryView.Registry64, key.PhysicalSubKey))
        {
            var sub = $@"{key.PhysicalSubKey}\{name}";
            var path = normalizer.NormalizeRegistryKey(key.Hive, RegistryView.Registry64, sub, PathInputKind.Literal);
            if (!path.IsSuccess)
            {
                Log.LogInformation("Scan: subkey '{Name}' of {Key} cannot be normalized ({Reason}); its key is not removed whole.", name, key, path.Reason);
                result.Add(new Element(container, ElementKind.Inaccessible));
                continue;
            }

            var target = new RegistryKeyTarget(path.Value);
            try
            {
                var info = registry.GetKeyInfo(key.Hive, RegistryView.Registry64, sub);
                if (info is null)
                {
                    continue; // vanished meanwhile: nothing there
                }

                result.Add(new Element(target, info.IsLink ? ElementKind.RegistryLink : ElementKind.Container));
            }
            catch (SystemIoException e)
            {
                Log.LogInformation(e, "Scan: subkey {Target} cannot be inspected ({Kind}); excluded.", FindingAssembler.Describe(target), e.Kind);
                result.Add(new Element(target, ElementKind.Inaccessible));
            }
        }

        return result;
    }
}
