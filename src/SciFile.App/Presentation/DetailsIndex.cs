namespace SciFile.App.Presentation;

// Each visible branch owns the contiguous rows up to the next sibling or ancestor.
internal sealed class DetailsIndex
{
    public List<DetailsEntry> Rows { get; }
    private readonly Dictionary<long, int> _records = [];
    private readonly Dictionary<DetailsBranch, int> _branches = [];

    public DetailsIndex(List<DetailsEntry> rows)
    {
        Rows = rows;
        Reindex(0);
    }

    public int Position(long id) => _records.GetValueOrDefault(id, -1);
    public int Position(DetailsBranch branch) => _branches.GetValueOrDefault(branch, -1);

    private void Reindex(int start)
    {
        for (int i = start; i < Rows.Count; i++)
            if (Rows[i].Branch is { } branch) _branches[branch] = i;
            else _records[Rows[i].Id] = i;
    }

    public void ReplaceChildren(int position, IReadOnlyList<DetailsEntry> children)
    {
        int first = position + 1, end = first;
        while (end < Rows.Count && Rows[end].Depth > Rows[position].Depth)
        {
            if (Rows[end].Branch is { } branch) _branches.Remove(branch);
            else _records.Remove(Rows[end].Id);
            end++;
        }
        Rows.RemoveRange(first, end - first);
        Rows.InsertRange(first, children);
        Reindex(first);
    }
}
