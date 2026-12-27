using System.Collections.Immutable;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Scanning;

/// <summary>
/// F-030 FR-5, F-082 FR-10: absolute paths mentioned by one registry value, normalized (S-19). REG_SZ — as text, but a string with
/// '%' is skipped (a REG_SZ is never expanded, S-19); REG_EXPAND_SZ — expanded once (an unexpanded variable is skipped);
/// REG_MULTI_SZ — every line as REG_SZ. For one string: the quoted part when it starts with a quote; otherwise the string without a
/// trailing ",N" icon index and every ".exe" prefix of a command line. Other types — nothing. Pure apart from the normalizer
/// (which may read the file system to expand 8.3 names). Thread-safe.
/// </summary>
public sealed class RegistryValuePathReader(PathNormalizer normalizer)
{
    public ImmutableArray<NormalizedPath> Read(RegistryValue? value)
    {
        var result = new List<NormalizedPath>();
        switch (value)
        {
            case RegistryStringValue text:
                ReadOne(text.Value, isExpandable: false, result);
                break;
            case RegistryExpandStringValue expandable:
                ReadOne(expandable.Value, isExpandable: true, result);
                break;
            case RegistryMultiStringValue lines:
                foreach (var line in lines.Values)
                {
                    ReadOne(line, isExpandable: false, result);
                }

                break;
        }

        return [.. result];
    }

    private void ReadOne(string raw, bool isExpandable, List<NormalizedPath> into)
    {
        var text = raw.Trim();
        if (text.Length == 0 || (!isExpandable && text.Contains('%', StringComparison.Ordinal)))
        {
            return;
        }

        if (text.StartsWith('"'))
        {
            var candidates = UninstallCommand.ExecutableCandidates(text);
            if (candidates.Count > 0)
            {
                Add(candidates[0], into);
            }

            return;
        }

        if (UninstallCommand.IconFilePath(text) is { } withoutIndex)
        {
            Add(withoutIndex, into);
        }

        foreach (var candidate in UninstallCommand.ExecutableCandidates(text))
        {
            Add(candidate, into);
        }
    }

    private void Add(string candidate, List<NormalizedPath> into)
    {
        // Only absolute paths: a drive-rooted or a UNC path (a relative one is refused by the normalizer anyway).
        var result = normalizer.Normalize(candidate, PathInputKind.Text);
        if (result.IsSuccess && !into.Contains(result.Value))
        {
            into.Add(result.Value);
        }
    }
}
