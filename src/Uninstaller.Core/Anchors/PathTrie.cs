using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Anchors;

/// <summary>
/// Prefix tree of normalized roots (F-027 FR-12, NFR-2): node = segment (the first level is <see cref="NormalizedPath.RootValue"/>),
/// ordinal ignore case. A node keeps the programs with a root exactly there and the precomputed programs with roots strictly
/// below. Queries are O(path depth). Immutable after <see cref="Build"/>; thread-safe for reads.
/// </summary>
internal sealed class PathTrie
{
    private readonly Dictionary<string, Node> _volumes = new(StringComparer.OrdinalIgnoreCase);

    private PathTrie()
    {
    }

    public static PathTrie Build(IEnumerable<IndexedProgram> programs)
    {
        var trie = new PathTrie();
        foreach (var program in programs)
        {
            foreach (var root in program.Roots)
            {
                trie.Add(root, program);
            }
        }

        return trie;
    }

    /// <summary>The deepest node with programs on the path (the path itself included).</summary>
    public PathOwners GetOwners(NormalizedPath path)
    {
        if (!_volumes.TryGetValue(path.RootValue, out var node))
        {
            return new PathOwners(null, []);
        }

        var deepest = node.Here.Count > 0 ? node : null;
        foreach (var segment in path.Segments)
        {
            if (!node.Children.TryGetValue(segment, out var child))
            {
                break;
            }

            node = child;
            if (node.Here.Count > 0)
            {
                deepest = node;
            }
        }

        return deepest is null ? new PathOwners(null, []) : new PathOwners(deepest.Path, deepest.Here);
    }

    /// <summary>Programs with a root strictly below the folder.</summary>
    public IReadOnlyList<IndexedProgram> GetBelow(NormalizedPath folder) => Find(folder)?.Below ?? [];

    private Node? Find(NormalizedPath path)
    {
        if (!_volumes.TryGetValue(path.RootValue, out var node))
        {
            return null;
        }

        foreach (var segment in path.Segments)
        {
            if (!node.Children.TryGetValue(segment, out node))
            {
                return null;
            }
        }

        return node;
    }

    private void Add(NormalizedPath root, IndexedProgram program)
    {
        if (!_volumes.TryGetValue(root.RootValue, out var node))
        {
            _volumes[root.RootValue] = node = new Node(root.Root);
        }

        for (var i = 0; i < root.Segments.Count; i++)
        {
            AddOnce(node.Below, program);
            var segment = root.Segments[i];
            if (!node.Children.TryGetValue(segment, out var child))
            {
                node.Children[segment] = child = new Node(root.Prefix(i + 1));
            }

            node = child;
        }

        AddOnce(node.Here, program);
    }

    /// <summary>All roots of one program are added one after another (<see cref="Build"/>), so "already added" = "the last one".</summary>
    private static void AddOnce(List<IndexedProgram> list, IndexedProgram program)
    {
        if (list.Count == 0 || !ReferenceEquals(list[^1], program))
        {
            list.Add(program);
        }
    }

    private sealed class Node(NormalizedPath path)
    {
        public NormalizedPath Path { get; } = path;

        public Dictionary<string, Node> Children { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<IndexedProgram> Here { get; } = [];

        public List<IndexedProgram> Below { get; } = [];
    }
}
