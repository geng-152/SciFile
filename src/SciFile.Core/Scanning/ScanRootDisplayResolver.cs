using System.IO;

namespace SciFile.Core.Scanning;

/// <summary>
/// 左侧栏监控根目录的展示信息：完整路径、展示名、父级提示与重名标记。
/// </summary>
public sealed record ScanRootDisplayInfo(
    string FullPath,
    string DisplayName,
    string ParentHint,
    bool IsDuplicateName);

/// <summary>
/// 纯展示层工具：把一组监控根路径转换成左侧栏逐行展示所需的名称与父级提示。
/// 只做展示层修剪（去空白、去尾部分隔符），不访问文件系统，也不调用 <see cref="Path.GetFullPath(string)"/>。
/// </summary>
public static class ScanRootDisplayResolver
{
    private static readonly char[] DirectorySeparators = ['\\', '/'];

    /// <summary>
    /// 按输入顺序解析每个监控根目录的展示信息；同名时逐级补充父级目录分段以消歧。
    /// </summary>
    public static IReadOnlyList<ScanRootDisplayInfo> Resolve(IEnumerable<string> rootPaths)
    {
        ArgumentNullException.ThrowIfNull(rootPaths);

        var entries = new List<Entry>();
        foreach (string? path in rootPaths)
        {
            entries.Add(CreateEntry(path));
        }

        var results = new ScanRootDisplayInfo[entries.Count];

        // 按展示名（忽略大小写）分组，只有组内重名时才需要父级提示。
        var groups = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < entries.Count; index++)
        {
            if (!groups.TryGetValue(entries[index].DisplayName, out List<int>? groupIndices))
            {
                groupIndices = [];
                groups.Add(entries[index].DisplayName, groupIndices);
            }

            groupIndices.Add(index);
        }

        foreach (List<int> groupIndices in groups.Values)
        {
            ResolveGroup(entries, groupIndices, results);
        }

        return results;
    }

    private static void ResolveGroup(List<Entry> entries, List<int> groupIndices, ScanRootDisplayInfo[] results)
    {
        // 同一路径重复出现时，只有第一次出现按正常规则展示，其余视为重复项。
        var firstIndexByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var distinctIndices = new List<int>();
        foreach (int index in groupIndices)
        {
            string pathKey = entries[index].FullPath;
            if (!firstIndexByPath.ContainsKey(pathKey))
            {
                firstIndexByPath.Add(pathKey, index);
                distinctIndices.Add(index);
            }
        }

        if (distinctIndices.Count == 1)
        {
            int firstIndex = firstIndexByPath[entries[distinctIndices[0]].FullPath];
            foreach (int index in groupIndices)
            {
                Entry entry = entries[index];
                results[index] = index == firstIndex
                    ? new ScanRootDisplayInfo(entry.FullPath, entry.DisplayName, string.Empty, false)
                    : new ScanRootDisplayInfo(entry.FullPath, entry.DisplayName, entry.FullParentPath, true);
            }

            return;
        }

        int maxDepth = 0;
        foreach (int index in distinctIndices)
        {
            maxDepth = Math.Max(maxDepth, entries[index].ParentSegments.Count);
        }

        // 先试 1 个父级分段，再逐步加更上层的祖先；用尽后回退到完整父路径。
        int resolvedDepth = maxDepth;
        bool resolvedUnique = false;
        for (int depth = 1; depth <= maxDepth; depth++)
        {
            if (HasUniqueHints(entries, distinctIndices, depth))
            {
                resolvedDepth = depth;
                resolvedUnique = true;
                break;
            }
        }

        if (!resolvedUnique)
        {
            // 所有分段都用尽仍无法区分：使用完整父路径，若仍不唯一才标记重名。
            resolvedDepth = maxDepth + 1;
            resolvedUnique = HasUniqueHints(entries, distinctIndices, resolvedDepth);
        }

        foreach (int index in groupIndices)
        {
            Entry entry = entries[index];
            bool isFirstOccurrence = index == firstIndexByPath[entry.FullPath];
            if (!isFirstOccurrence)
            {
                results[index] = new ScanRootDisplayInfo(
                    entry.FullPath,
                    entry.DisplayName,
                    entry.FullParentPath,
                    IsDuplicateName: true);
                continue;
            }

            results[index] = resolvedUnique
                ? new ScanRootDisplayInfo(
                    entry.FullPath,
                    entry.DisplayName,
                    HintAt(entry, resolvedDepth),
                    IsDuplicateName: false)
                : new ScanRootDisplayInfo(
                    entry.FullPath,
                    entry.DisplayName,
                    entry.FullParentPath,
                    IsDuplicateName: true);
        }
    }

    private static bool HasUniqueHints(List<Entry> entries, List<int> distinctIndices, int depth)
    {
        var seenHints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (int index in distinctIndices)
        {
            if (!seenHints.Add(HintAt(entries[index], depth)))
            {
                return false;
            }
        }

        return true;
    }

    private static string HintAt(Entry entry, int depth)
    {
        int count = entry.ParentSegments.Count;
        if (depth <= 0 || count == 0)
        {
            return depth <= 0 ? string.Empty : entry.FullParentPath;
        }

        if (depth >= count)
        {
            return depth == count
                ? string.Join('\\', entry.ParentSegments)
                : entry.FullParentPath;
        }

        // 取最近的 depth 个父级分段，按自然顺序用反斜杠连接（不含展示名）。
        var parts = new string[depth];
        int start = count - depth;
        for (int offset = 0; offset < depth; offset++)
        {
            parts[offset] = entry.ParentSegments[start + offset];
        }

        return string.Join('\\', parts);
    }

    private static Entry CreateEntry(string? rawPath)
    {
        string trimmed = (rawPath ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return new Entry(string.Empty, string.Empty, string.Empty, []);
        }

        string normalized = TrimTrailingSeparators(trimmed);

        string root = Path.GetPathRoot(normalized) ?? string.Empty;
        bool isRootOnly = root.Length > 0 && IsSamePath(normalized, root);

        if (root.Length == 0 || isRootOnly)
        {
            // 相对路径（无根）或根本身：没有可靠的父级分段，展示名回退到修剪后的字符串。
            return new Entry(normalized, normalized, string.Empty, []);
        }

        string relativePart = normalized[root.Length..];
        string[] segments = relativePart.Split(DirectorySeparators, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return new Entry(normalized, normalized, string.Empty, []);
        }

        string fileName = Path.GetFileName(normalized);
        string displayName = fileName.Length > 0 ? fileName : normalized;

        string[] parentSegments = segments.Length > 1 ? segments[..^1] : [];

        string fullParentPath;
        if (parentSegments.Length == 0)
        {
            // 直接挂在盘符/UNC 共享根下的目录，父路径就是根本身。
            fullParentPath = root;
        }
        else
        {
            string prefix = root[^1] is '\\' or '/' ? root : root + '\\';
            fullParentPath = prefix + string.Join('\\', parentSegments);
        }

        return new Entry(normalized, displayName, fullParentPath, parentSegments);
    }

    private static string TrimTrailingSeparators(string path)
    {
        string current = path;
        while (true)
        {
            string next = Path.TrimEndingDirectorySeparator(current);
            if (next.Length == current.Length)
            {
                return current;
            }

            current = next;
        }
    }

    private static bool IsSamePath(string left, string right)
    {
        string a = left.TrimEnd('\\', '/');
        string b = right.TrimEnd('\\', '/');
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record Entry(
        string FullPath,
        string DisplayName,
        string FullParentPath,
        IReadOnlyList<string> ParentSegments);
}
