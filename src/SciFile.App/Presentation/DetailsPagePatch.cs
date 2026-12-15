namespace SciFile.App.Presentation;

// DataGrid cannot accept a range notification. A short branch and the displaced
// tail can be changed in place without recycling all the unaffected rows.
internal static class DetailsPagePatch
{
    public static bool TryApply<T>(IList<T> current, IReadOnlyList<T> next, int first, int removed, int inserted)
        where T : class
    {
        if (first < 0 || first > current.Count || first > next.Count) return false;
        removed = Math.Min(current.Count - first, removed);
        inserted = Math.Min(next.Count - first, inserted);
        int retained = Math.Min(current.Count - first - removed, next.Count - first - inserted);
        int trim = current.Count - first - removed - retained;
        int append = next.Count - first - inserted - retained;
        if (removed + inserted + trim + append > 32) return false;
        for (int i = 0; i < first; i++)
            if (!ReferenceEquals(current[i], next[i])) return false;
        for (int i = 0; i < retained; i++)
            if (!ReferenceEquals(current[first + removed + i], next[first + inserted + i])) return false;

        for (int i = 0; i < trim; i++) current.RemoveAt(current.Count - 1);
        for (int i = removed - 1; i >= 0; i--) current.RemoveAt(first + i);
        for (int i = 0; i < inserted; i++) current.Insert(first + i, next[first + i]);
        for (int i = next.Count - append; i < next.Count; i++) current.Add(next[i]);
        return true;
    }
}
