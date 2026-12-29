using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// F-036: handlers of the target in Software\Classes of HKCU and HKLM (the native container and Classes\WOW6432Node, never mixed).
/// (1) A ProgID / URL scheme tree: a unique name (F-010) and a DIRECT open command of an own exe (FR-1); (2) the reset of a file
/// extension whose default value is such a ProgID — the value only, the extension key stays (FR-3); (3) only the value of an own
/// command of a hijacked verb of another ProgID or of SystemFileAssociations — never the verb, the handler or their parents (FR-2).
/// Only PROPOSES; read-only. A ProgID or an extension that exists in the OTHER scope too is ambiguous (the merged HKCR view) and is
/// skipped. Explorer\FileExts (UserChoice is protected by Windows), OpenWith\FileExts and an empty ProgID are never offered; a
/// registry link or an incomplete reading rejects the object. Stateless.
/// </summary>
public sealed class AssociationLeftoverProvider(
    IRegistry registry,
    IFileSystem files,
    PathNormalizer normalizer,
    ILogger<AssociationLeftoverProvider> log) : IFindingProvider
{
    private const string Area = "associations";
    private const RegistryView View = RegistryView.Registry64;
    private static readonly RegistryHive[] Hives = [RegistryHive.CurrentUser, RegistryHive.LocalMachine];

    public string Id => "associations";

    public IReadOnlyList<FindingGroup> Groups { get; } = [FindingGroup.Associations];

    public Task<IReadOnlyList<Candidate>> ScanAsync(ScanContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.Run(() => Scan(context, ct), ct);
    }

    private IReadOnlyList<Candidate> Scan(ScanContext context, CancellationToken ct)
    {
        if (context.Index is not { } index)
        {
            log.LogInformation("Leftovers (associations): no foreign-install index; nothing is proposed.");
            return [];
        }

        var result = new List<Candidate>();
        var trees = new Dictionary<string, List<Handler>>(StringComparer.OrdinalIgnoreCase);
        foreach (var hive in Hives)
        {
            foreach (var container in AssociationLocations.Containers(hive))
            {
                ct.ThrowIfCancellationRequested();
                if (!Container(hive, container))
                {
                    continue;
                }

                var names = Names(hive, container);
                var own = ScanProgIds(context, index, hive, container, names, result, ct);
                ScanExtensions(context, index, hive, container, names, own, result, ct);
                ScanSystemAssociations(context, index, hive, container, names, result, ct);
                foreach (var (name, handlers) in own)
                {
                    trees.TryAdd(name, handlers);
                }
            }
        }

        ScanOpenWithLists(trees, result, ct);
        ScanRemovedProgIds(context, index, result, ct);
        return result;
    }

    // ---- (5) the program's own entries of the "open with" lists (P-93, S-08) ----

    /// <summary>Only the value named by a ProgID proven own above, never the list or the extension key. Without it the entry stays in
    /// the list and keeps the whole ProgID (FR-4).</summary>
    private void ScanOpenWithLists(Dictionary<string, List<Handler>> trees, List<Candidate> result, CancellationToken ct)
    {
        if (trees.Count == 0)
        {
            return;
        }

        foreach (var hive in Hives)
        {
            try
            {
                foreach (var list in AssociationLocations.OpenWithLists(registry, hive))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!IsRealKey(hive, list, out var key) || key is null || !AssociationLocations.IsOpenWithList(key))
                    {
                        continue;
                    }

                    foreach (var value in ValueNames(hive, list))
                    {
                        if (!trees.TryGetValue(value, out var handlers))
                        {
                            continue;
                        }

                        foreach (var handler in handlers)
                        {
                            var evidence = handler.Evidence(value, coversContents: false, withProgId: true);
                            result.Add(new Candidate(new RegistryValueTarget(key, value), FindingGroup.Associations, [evidence], handler.References));
                        }
                    }
                }
            }
            catch (SystemIoException e)
            {
                log.LogInformation(e, "Leftovers (associations): the \"open with\" lists of {Hive} cannot be read ({Kind}).", hive, e.Kind);
            }
        }
    }

    /// <summary>One unreadable list hides only itself: the others are still searched.</summary>
    private IReadOnlyList<string> ValueNames(RegistryHive hive, string list)
    {
        try
        {
            return registry.GetValueNames(hive, View, list);
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (associations): {Key} cannot be read ({Kind}); skipped.", list, e.Kind);
            return [];
        }
    }

    // ---- (4) an extension left pointing at a ProgID that the native uninstaller removed (FR-3a) ----

    /// <summary>Only the chains captured before the uninstall, each checked again: the name is the program's (FR-1), no ProgID of that
    /// name anywhere, the default value unchanged, no handler in the other scope, and the exe still binds to the target.</summary>
    private void ScanRemovedProgIds(ScanContext context, ForeignInstallIndex index, List<Candidate> result, CancellationToken ct)
    {
        foreach (var target in context.ScannedTargets)
        {
            foreach (var chain in target.Anchors.Extra.Select(AssociationChain.TryParse).OfType<AssociationChain>())
            {
                ct.ThrowIfCancellationRequested();
                var container = AssociationLocations.Containers(chain.Hive)[chain.Container];
                var extensionKey = $@"{container}\{chain.Extension}";
                if (!Container(chain.Hive, container) || !AssociationLocations.TreeName(index, target, chain.ProgId)
                    || !IsRealKey(chain.Hive, extensionKey, out var extension) || extension is null
                    || !chain.ProgId.Equals(DefaultText(chain.Hive, extensionKey), StringComparison.OrdinalIgnoreCase)
                    || ExtensionInOtherScope(chain.Hive, container, chain.Extension)
                    || normalizer.Normalize(chain.Exe, PathInputKind.Literal) is not { IsSuccess: true } exe
                    || !ShortcutBinding.Binds(index, target, exe.Value))
                {
                    continue;
                }

                try
                {
                    if (!AssociationLocations.ProgIdGone(registry, chain.ProgId))
                    {
                        continue;
                    }
                }
                catch (SystemIoException e)
                {
                    log.LogInformation(e, "Leftovers (associations): ProgID '{Name}' cannot be examined ({Kind}); skipped.", chain.ProgId, e.Kind);
                    continue;
                }

                var root = index.GetTargetExecutables(target).Contains(exe.Value)
                    ? null
                    : index.GetTargetRoots(target).First(r => r.Trust == RootTrust.Full && exe.Value.IsDescendantOf(r.Root.Path)).Root.Path;
                var proof = new Handler(extension, target, exe.Value, root, [exe.Value], chain.ProgId)
                    .Evidence(chain.ProgId, coversContents: false, withProgId: true, removedProgId: true);
                result.Add(new Candidate(new AssociationResetTarget(extension, chain.ProgId), FindingGroup.Associations, [proof], [exe.Value]));
            }
        }
    }

    // ---- (1) ProgID / scheme trees (FR-1) ----

    private Dictionary<string, List<Handler>> ScanProgIds(ScanContext context, ForeignInstallIndex index, RegistryHive hive, string container,
        IReadOnlyList<string> names, List<Candidate> result, CancellationToken ct)
    {
        var own = new Dictionary<string, List<Handler>>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            if (!AssociationLocations.IsProgIdName(name))
            {
                continue;
            }

            var targets = context.ScannedTargets.Where(t => AssociationLocations.TreeName(index, t, name)).ToList();
            if (targets.Count == 0 || ReadHandlers(index, hive, $@"{container}\{name}", targets, name) is not { Count: > 0 } handlers)
            {
                continue;
            }

            if (ExistsInOtherScope(hive, container, name))
            {
                log.LogInformation("Leftovers (associations): ProgID '{Name}' exists in the other scope too; the merged view is ambiguous, skipped.", name);
                continue;
            }

            // FR-2: every verb of the ProgID must be the program's own; one foreign or unknown handler — no tree.
            handlers = [.. handlers.Select(h => OwnVerbs(index, hive, $@"{container}\{name}", h)).OfType<Handler>()];
            if (handlers.Count == 0)
            {
                continue;
            }

            own[name] = handlers;
            foreach (var handler in handlers)
            {
                var evidence = handler.Evidence(name, coversContents: true, withProgId: false);
                result.Add(new Candidate(new RegistryKeyTarget(handler.Key), FindingGroup.Associations, [evidence], handler.References));
            }
        }

        ScanAliases(index, hive, container, names, own, result, ct);
        return own;
    }

    /// <summary>BUG-036-05: a URL scheme that only points (CurVer) at an own ProgID found just above, in the same container. The
    /// evidence carries that ProgID; the re-check before the removal requires the same pair.</summary>
    private void ScanAliases(ForeignInstallIndex index, RegistryHive hive, string container, IReadOnlyList<string> names,
        Dictionary<string, List<Handler>> own, List<Candidate> result, CancellationToken ct)
    {
        var targets = own.Values.SelectMany(h => h).Select(h => h.Target).Distinct().ToList();
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            var key = $@"{container}\{name}";

            // The name first: the registry is read only for the few keys named after a program that has an own ProgID.
            if (!AssociationLocations.IsProgIdName(name) || own.ContainsKey(name)
                || !targets.Any(t => AssociationLocations.TreeName(index, t, name))
                || !IsRealKey(hive, key, out var path) || path is null)
            {
                continue;
            }

            try
            {
                if (AssociationLocations.AliasedProgId(registry, hive, key) is not { } current
                    || !own.TryGetValue(current, out var handlers) || ExistsInOtherScope(hive, container, name))
                {
                    continue;
                }

                foreach (var handler in handlers.Where(h => AssociationLocations.TreeName(index, h.Target, name)
                    && AssociationLocations.OwnContent(registry, normalizer, index, h.Target, hive, key)))
                {
                    var evidence = (handler with { Key = path }).Evidence(current, coversContents: true, withProgId: true);
                    result.Add(new Candidate(new RegistryKeyTarget(path), FindingGroup.Associations, [evidence], handler.References));
                }
            }
            catch (SystemIoException e)
            {
                log.LogInformation(e, "Leftovers (associations): the scheme {Key} cannot be read ({Kind}); skipped.", key, e.Kind);
            }
        }
    }

    // ---- (2) the reset of an extension (FR-3) and (3) a hijacked verb of another ProgID (FR-2) ----

    private void ScanExtensions(ScanContext context, ForeignInstallIndex index, RegistryHive hive, string container, IReadOnlyList<string> names,
        Dictionary<string, List<Handler>> own, List<Candidate> result, CancellationToken ct)
    {
        var hijacked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            if (name.Length == 0 || name[0] != '.' || !IsRealKey(hive, $@"{container}\{name}", out var extension) || extension is null)
            {
                continue;
            }

            var progId = DefaultText(hive, $@"{container}\{name}");
            if (progId is null || !AssociationLocations.IsProgIdName(progId))
            {
                continue; // no handler, an empty ProgID or not a name: no reset is defined (FR-3)
            }

            if (own.TryGetValue(progId, out var handlers))
            {
                if (ExtensionInOtherScope(hive, container, name))
                {
                    log.LogInformation("Leftovers (associations): extension '{Name}' has a handler in the other scope too; ambiguous, skipped.", name);
                    continue;
                }

                foreach (var handler in handlers)
                {
                    var evidence = handler.Evidence(progId, coversContents: false, withProgId: true);
                    result.Add(new Candidate(new AssociationResetTarget(extension, progId), FindingGroup.Associations, [evidence], handler.References));
                }

                continue;
            }

            // The extension points to a ProgID that is not an own tree: its open command may still be the program's (a hijacked verb).
            if (hijacked.Add(progId) && !ExistsInOtherScope(hive, container, progId))
            {
                ScanCommand(context, index, hive, $@"{container}\{progId}\shell\open\command", result);
            }
        }
    }

    private void ScanSystemAssociations(ScanContext context, ForeignInstallIndex index, RegistryHive hive, string container,
        IReadOnlyList<string> names, List<Candidate> result, CancellationToken ct)
    {
        if (!names.Contains("SystemFileAssociations", StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var root = $@"{container}\SystemFileAssociations";
        foreach (var x in Names(hive, root))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var verb in Names(hive, $@"{root}\{x}\shell"))
            {
                ScanCommand(context, index, hive, $@"{root}\{x}\shell\{verb}\command", result);
            }
        }
    }

    /// <summary>FR-2: only the default value of a command — never its verb or handler — when it is a direct command of an own exe.</summary>
    private void ScanCommand(ScanContext context, ForeignInstallIndex index, RegistryHive hive, string commandKey, List<Candidate> result)
    {
        if (!IsRealKey(hive, commandKey, out var key) || key is null || AssociationLocations.RoleOf(key) != ClassesRole.Command)
        {
            return;
        }

        foreach (var handler in ReadHandlers(index, hive, commandKey, [.. context.ScannedTargets], null, command: true))
        {
            var evidence = handler.Evidence(null, coversContents: false, withProgId: false);
            result.Add(new Candidate(new RegistryValueTarget(key, string.Empty), FindingGroup.Associations, [evidence], handler.References));
        }
    }

    // ---- reading ----

    private Handler? OwnVerbs(ForeignInstallIndex index, RegistryHive hive, string progIdKey, Handler handler)
    {
        try
        {
            return AssociationLocations.OwnContent(registry, normalizer, index, handler.Target, hive, progIdKey)
                && AssociationLocations.OwnVerbPaths(registry, files, normalizer, index, handler.Target, hive, progIdKey) is { } paths
                ? handler with { References = [.. handler.References, .. paths] }
                : null;
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (associations): the verbs of {Key} cannot be read ({Kind}); no tree.", progIdKey, e.Kind);
            return null;
        }
    }

    /// <summary>The own handlers of a key: the direct open command (default value of <c>shell\open\command</c>, or of the key itself for a
    /// <paramref name="command"/> key) that binds to a target (own exe or strictly inside its Full root) — FR-1. Nothing on any doubt.</summary>
    private List<Handler> ReadHandlers(ForeignInstallIndex index, RegistryHive hive, string key, List<RemovalTarget> targets,
        string? progId, bool command = false)
    {
        var commandKey = command ? key : $@"{key}\shell\open\command";
        if (!IsRealKey(hive, key, out var progIdKey) || progIdKey is null || (!command && !IsRealKey(hive, commandKey, out _)))
        {
            return [];
        }

        RegistryValue? raw;
        try
        {
            raw = registry.GetValue(hive, View, commandKey, string.Empty);
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (associations): the command of {Key} cannot be read ({Kind}); skipped.", commandKey, e.Kind);
            return [];
        }

        if (StartupLocations.ParseCommand(raw, normalizer, files)?.Exe is not { } exe)
        {
            return [];
        }

        var references = (IEnumerable<NormalizedPath>)[exe, .. StartupLocations.ArgumentPathsOf(raw, normalizer, files)];
        var handlers = new List<Handler>();
        foreach (var target in targets.Where(t => ShortcutBinding.Binds(index, t, exe)))
        {
            var isOwn = index.GetTargetExecutables(target).Contains(exe);
            var root = isOwn ? null : index.GetTargetRoots(target).First(r => r.Trust == RootTrust.Full && exe.IsDescendantOf(r.Root.Path)).Root.Path;
            handlers.Add(new Handler(progIdKey, target, exe, root, [.. references], progId));
        }

        // S-13 / FR-5 of F-035: the bound path is no link (nor behind one) and no directory; checked only for a path that binds.
        return handlers.Count > 0 && ScanChecks.LinkFree(files, exe, log, Area) && ScanChecks.TargetUsable(files, exe, log, Area) ? handlers : [];
    }

    private bool Container(RegistryHive hive, string container)
    {
        try
        {
            // Classes of HKCU is a System link of the Windows layout: transparent, the subkeys are real. A foreign link is not entered.
            var info = registry.GetKeyInfo(hive, View, container);
            return info is not null && info.Link is RegistryLinkKind.None or RegistryLinkKind.System;
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (associations): {Container} cannot be inspected ({Kind}); skipped.", container, e.Kind);
            return false;
        }
    }

    /// <summary>A real (no link, readable) key; its normalized path for the target.</summary>
    private bool IsRealKey(RegistryHive hive, string subKey, out RegistryPath? path)
    {
        path = null;
        try
        {
            var info = registry.GetKeyInfo(hive, View, subKey);
            if (info is null || info.IsLink)
            {
                return false;
            }
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (associations): link state of {Key} is unknown ({Kind}); skipped.", subKey, e.Kind);
            return false;
        }

        var normalized = normalizer.NormalizeRegistryKey(hive, View, subKey, PathInputKind.Literal);
        path = normalized.IsSuccess ? normalized.Value : null;
        return path is not null;
    }

    private IReadOnlyList<string> Names(RegistryHive hive, string subKey)
    {
        try
        {
            return registry.GetSubKeyNames(hive, View, subKey);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return [];
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (associations): {Key} cannot be listed ({Kind}); skipped.", subKey, e.Kind);
            return [];
        }
    }

    /// <summary>The default value as text; null for no value, a non-string value or a failed read (the object is then not offered).</summary>
    private string? DefaultText(RegistryHive hive, string subKey)
    {
        try
        {
            return registry.GetValue(hive, View, subKey, string.Empty) is RegistryStringValue { Value: { } text } && text.Trim().Length > 0 ? text.Trim() : null;
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (associations): the default value of {Key} cannot be read ({Kind}); skipped.", subKey, e.Kind);
            return null;
        }
    }

    // ---- the other scope (the merged HKCR view) ----

    private static RegistryHive Other(RegistryHive hive) => hive == RegistryHive.CurrentUser ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;

    private static string InOther(RegistryHive hive, string container) =>
        AssociationLocations.Containers(Other(hive))[container.EndsWith("WOW6432Node", StringComparison.OrdinalIgnoreCase) ? 1 : 0];

    /// <summary>The same ProgID in the other scope: incomplete reading counts as "yes" (fail closed).</summary>
    private bool ExistsInOtherScope(RegistryHive hive, string container, string name)
    {
        try
        {
            return registry.GetKeyInfo(Other(hive), View, $@"{InOther(hive, container)}\{name}") is not null;
        }
        catch (SystemIoException)
        {
            return true;
        }
    }

    /// <summary>The same extension in the other scope with a default value (a handler of its own): the merged view is ambiguous.</summary>
    private bool ExtensionInOtherScope(RegistryHive hive, string container, string name)
    {
        try
        {
            return registry.GetValue(Other(hive), View, $@"{InOther(hive, container)}\{name}", string.Empty) is not null;
        }
        catch (SystemIoException)
        {
            return true;
        }
    }

    /// <summary>One own handler: the key it lives in, the target, the exe of the open command and — when the exe is not own — the Full root.</summary>
    private sealed record Handler(RegistryPath Key, RemovalTarget Target, NormalizedPath Exe, NormalizedPath? Root,
        IReadOnlyList<NormalizedPath> References, string? ProgId)
    {
        public Evidence Evidence(string? progId, bool coversContents, bool withProgId, bool removedProgId = false)
        {
            var data = new List<KeyValuePair<string, string>>
            {
                Root is null ? new(EvidenceDataKeys.Exe, Exe.Value) : new(EvidenceDataKeys.Root, Root.Value),
                new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand),
            };
            if (Root is not null)
            {
                data.Add(new(EvidenceDataKeys.ReferencedPaths, Exe.Value));
            }

            if (withProgId && progId is not null)
            {
                data.Add(new(EvidenceDataKeys.ProgId, progId));
            }

            if (removedProgId)
            {
                data.Add(new(EvidenceDataKeys.RemovedProgId, "1"));
            }

            return new Evidence(EvidenceKind.AssociationHandler, Confidence.High, Target.Program, Key.ToString(), data, coversContents);
        }
    }
}
