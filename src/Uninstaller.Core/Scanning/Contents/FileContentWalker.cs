using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning.Contents;

/// <summary>Folder contents (F-082, F-029 FR-8): EnumerateDirectory only — a reparse point is an element, never entered (S-13).</summary>
internal sealed class FileContentWalker(
    IFileSystem fileSystem,
    PathNormalizer normalizer,
    ConsolidationInput input,
    FindingLookup lookup,
    ConcurrentDictionary<Finding, Outcome> results,
    ILogger log) : ContentWalker(input, lookup, results, log)
{
    protected override bool CountsSize => true;

    protected override List<Element> List(FindingTarget container)
    {
        var folder = (FileSystemTarget)container;
        var entries = fileSystem.EnumerateDirectory(folder.Path.Value);
        var result = new List<Element>(entries.Count);
        foreach (var entry in entries)
        {
            var path = normalizer.Normalize(entry.Path, PathInputKind.Literal);
            if (!path.IsSuccess)
            {
                // No normalized target exists for it: the parent cannot be "whole" (the element is reported as inaccessible).
                Log.LogInformation("Scan: content entry '{Path}' cannot be normalized ({Reason}); its folder is not removed whole.", entry.Path, path.Reason);
                result.Add(new Element(folder, ElementKind.Inaccessible));
                continue;
            }

            var kind = entry.IsReparsePoint ? ElementKind.Link : entry.IsDirectory ? ElementKind.Container : ElementKind.File;
            result.Add(new Element(new FileSystemTarget(path.Value, entry.IsDirectory), kind, kind == ElementKind.File ? entry.Length : 0));
        }

        return result;
    }

    /// <summary>Step 2 (AC-11, AC-12): the deepest root containing the element does not belong to the owner.</summary>
    protected override ExcludedElement? OtherProgramRoot(Element element, RemovalTarget owner)
    {
        var owners = Input.Index.GetOwners(((FileSystemTarget)element.Target).Path);
        if (owners.Programs.Count == 0 || owners.Programs.Any(p => ReferenceEquals(p.Target, owner)))
        {
            return null;
        }

        return new ExcludedElement(element.Target, ExclusionReason.ProgramRoot, null, [.. owners.Programs.Select(p => p.Id)]);
    }
}
