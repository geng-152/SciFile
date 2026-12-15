namespace SciFile.App.Presentation;

internal readonly record struct GridRange(int Start, int End)
{
    public static GridRange ForSelection(long[] ids, IReadOnlyList<long> selected, int pageSize)
    {
        if (selected.Count == 0) return new(0, Math.Min(pageSize, ids.Length));
        var wanted = selected.ToHashSet();
        int first = -1, last = -1;
        for (int i = 0; i < ids.Length; i++)
        {
            if (!wanted.Remove(ids[i])) continue;
            if (first < 0) first = i;
            last = i;
            if (wanted.Count == 0) break;
        }
        return new(Math.Max(0, first) / pageSize * pageSize, Math.Min(ids.Length, (last / pageSize + 1) * pageSize));
    }
}
