using System.IO;
using System.Windows.Input;
using SciFile.Core.Domain;

namespace SciFile.App.Presentation;

internal sealed class DetailsBranch(string key, string label, DetailsBranch? parent)
{
    public string Key { get; } = key;
    public string Label { get; } = label;
    public DetailsBranch? Parent { get; } = parent;
    public int GroupCount { get; set; }
    public Dictionary<string, DetailsBranch> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<long> Records { get; } = [];
}

internal readonly record struct DetailsEntry(DetailsBranch? Branch, long Id, int Depth);

internal sealed class DetailsTree
{
    private static readonly ObjectKind[] KindOrder =
        [ObjectKind.File, .. ObjectKindHelper.VirtualEntityKinds];
    private readonly Dictionary<ObjectKind, DetailsBranch> _groups = [];
    private readonly Dictionary<long, DetailsBranch> _parents = [];

    public DetailsTree(IEnumerable<BrowseTreeKey> keys, string? projectRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (keys.TryGetNonEnumeratedCount(out int count)) _parents.EnsureCapacity(count);
        foreach (var row in keys)
        {
            ct.ThrowIfCancellationRequested();
            if (!_groups.TryGetValue(row.Kind, out var parent))
            {
                parent = new DetailsBranch($"kind:{row.Kind}", ObjectKindHelper.ToDisplayLabel(row.Kind), null);
                _groups.Add(row.Kind, parent);
            }
            parent.GroupCount++;

            if (row.Kind == ObjectKind.File)
            {
                var directory = RelativeDirectory(row, projectRoot);
                foreach (var part in directory.SplitAny(@"\/"))
                {
                    var segment = directory[part];
                    if (segment.IsEmpty) continue;
                    var folders = parent.Folders.GetAlternateLookup<ReadOnlySpan<char>>();
                    if (!folders.TryGetValue(segment, out var folder))
                    {
                        string name = segment.ToString();
                        folder = new DetailsBranch(parent.Key + "/" + name, name, parent);
                        parent.Folders.Add(name, folder);
                    }
                    parent = folder;
                }
            }

            parent.Records.Add(row.ObjectId);
            _parents.Add(row.ObjectId, parent);
        }
    }

    public int RecordCount => _parents.Count;

    // 用全部可见行判断父子关系，避免把分页边界误当成树的边界。
    public static (int Index, bool Toggle) Navigate(IReadOnlyList<DetailsEntry> rows, int index, Key key)
    {
        if (index < 0 || index >= rows.Count) return (-1, false);
        if (key == Key.Up) return (Math.Max(0, index - 1), false);
        if (key == Key.Down) return (Math.Min(rows.Count - 1, index + 1), false);

        int depth = rows[index].Depth;
        bool expanded = index + 1 < rows.Count && rows[index + 1].Depth > depth;
        if (key == Key.Right)
            return expanded ? (index + 1, false) : (index, rows[index].Branch is not null);
        if (key == Key.Left)
        {
            if (expanded) return (index, true);
            if (depth > 0)
                for (int i = index - 1; i >= 0; i--)
                    if (rows[i].Depth < depth) return (i, false);
        }
        return (index, false);
    }

    public List<DetailsEntry> GetVisibleRows(bool autoExpand, IReadOnlySet<string> toggled,
        DetailsEntry? subtree = null, CancellationToken ct = default)
    {
        var rows = new List<DetailsEntry>();
        var pending = new Stack<DetailsEntry>();
        if (subtree is { } root) pending.Push(root);
        else foreach (ObjectKind kind in KindOrder.Reverse())
            if (_groups.TryGetValue(kind, out var group)) pending.Push(new(group, 0, 0));

        while (pending.TryPop(out var entry))
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Branch != subtree?.Branch || subtree is null) rows.Add(entry);
            if (entry.Branch is not { } branch || !IsExpanded(branch, autoExpand, toggled)) continue;

            int depth = entry.Depth + 1;
            for (int index = branch.Records.Count - 1; index >= 0; index--)
                pending.Push(new(null, branch.Records[index], depth));
            foreach (var folder in branch.Folders.Values.OrderByDescending(folder => folder.Label, StringComparer.OrdinalIgnoreCase))
                pending.Push(new(folder, 0, depth));
        }

        return rows;
    }

    public void Reveal(long id, bool autoExpand, HashSet<string> toggled)
    {
        if (!_parents.TryGetValue(id, out var parent)) return;
        for (DetailsBranch? current = parent; current is not null; current = current.Parent)
        {
            if (!IsExpanded(current, autoExpand, toggled)) Toggle(current, toggled);
        }
    }

    public static bool IsExpanded(DetailsBranch branch, bool autoExpand, IReadOnlySet<string> toggled)
        => (autoExpand || branch.Parent is null) != toggled.Contains(branch.Key);

    public static void Toggle(DetailsBranch branch, HashSet<string> toggled)
    {
        if (!toggled.Add(branch.Key)) toggled.Remove(branch.Key);
    }

    private static ReadOnlySpan<char> RelativeDirectory(BrowseTreeKey row, string? projectRoot)
    {
        string? relative = row.RelativePath;
        if (string.IsNullOrEmpty(relative) && !string.IsNullOrEmpty(projectRoot) &&
            row.DisplayPath is { Length: > 0 } path)
            relative = Path.GetRelativePath(projectRoot, path);
        if (string.IsNullOrEmpty(relative) || Path.IsPathRooted(relative)) return [];
        // Validate before creating any branches. Repeated separators and a
        // trailing slash have the same meaning as Split(RemoveEmptyEntries).
        var value = relative.AsSpan().TrimEnd(@"\/");
        int last = value.LastIndexOfAny('\\', '/');
        if (last < 0 || value[(last + 1)..] is "." or "..") return [];
        var directory = value[..last];
        if (directory.Contains('.'))
            foreach (var part in directory.SplitAny(@"\/"))
                if (directory[part] is "." or "..") return [];
        return directory;
    }
}
