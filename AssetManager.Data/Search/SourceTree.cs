namespace AssetManager.Data.Search;

/// <summary>A source in tree order: its depth below the top level and the names of its ancestors, outermost first.</summary>
public sealed record SourceNode(SourceCount Source, int Depth, IReadOnlyList<string> Ancestors, IReadOnlyList<long> AncestorIds, bool HasChildren)
{
    /// <summary>"Outer › Middle › Name": tells sources with the same name apart (spec "Source filter shows where each source is").</summary>
    public string PathLabel => Ancestors.Count == 0 ? Source.Name : string.Join(" › ", Ancestors.Append(Source.Name));
}

/// <summary>
/// Orders sources as a tree that follows nesting (spec "Sources as a tree"): each source is followed by its nested sources,
/// siblings by name. A source whose parent is missing (deleted) is shown at the top level.
/// </summary>
public static class SourceTree
{
    public static IReadOnlyList<SourceNode> Flatten(IReadOnlyList<SourceCount> sources)
    {
        var ids = sources.Select(s => s.Id).ToHashSet();
        var children = sources.Where(s => s.ParentId is { } p && ids.Contains(p)).ToLookup(s => s.ParentId!.Value);
        var result = new List<SourceNode>(sources.Count);
        var seen = new HashSet<long>();
        void Visit(SourceCount s, int depth, List<string> ancestors, List<long> ancestorIds)
        {
            if (!seen.Add(s.Id)) return; // a cycle in bad data must not loop
            var kids = Sorted(children[s.Id]);
            result.Add(new SourceNode(s, depth, ancestors.ToArray(), ancestorIds.ToArray(), kids.Count > 0));
            ancestors.Add(s.Name);
            ancestorIds.Add(s.Id);
            foreach (var k in kids) Visit(k, depth + 1, ancestors, ancestorIds);
            ancestors.RemoveAt(ancestors.Count - 1);
            ancestorIds.RemoveAt(ancestorIds.Count - 1);
        }
        foreach (var root in Sorted(sources.Where(s => s.ParentId is not { } p || !ids.Contains(p)))) Visit(root, 0, [], []);
        // Anything left is part of a cycle; list it at the top level rather than hide it.
        foreach (var s in Sorted(sources.Where(s => !seen.Contains(s.Id)))) Visit(s, 0, [], []);
        return result;
    }

    /// <summary>The ids of a source's ancestors, nearest last (the path to expand to show it).</summary>
    public static IReadOnlyList<long> AncestorIds(IReadOnlyList<SourceCount> sources, long id)
    {
        var byId = sources.ToDictionary(s => s.Id);
        var path = new List<long>();
        for (var current = byId.GetValueOrDefault(id)?.ParentId; current is { } p && byId.ContainsKey(p) && !path.Contains(p); current = byId[p].ParentId)
            path.Insert(0, p);
        return path;
    }

    private static List<SourceCount> Sorted(IEnumerable<SourceCount> sources) =>
        sources.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Id).ToList();
}
