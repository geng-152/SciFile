using SciFile.App.Dialogs;
using SciFile.Core.Domain;
using SciFile.Core.Services;

namespace SciFile.App.Presentation;

internal static class RelationRowText
{
    public static string Explain(UnifiedRelationKind kind, string current, int count, string? first)
    {
        string other = count switch { 0 => "你选的记录", 1 => $"「{first}」", _ => $"已选的 {count} 条记录" };
        return kind switch
        {
            UnifiedRelationKind.Upstream => $"「{current}」来自{other}。",
            UnifiedRelationKind.Downstream => $"{other}来自「{current}」。",
            _ => "从任意一条记录都能找到另一条，不区分来源和产出。"
        };
    }

    public static HashSet<string> RepeatedNames(IEnumerable<object> group) => group
        .Select(row => Describe(row).Name)
        .OfType<string>()
        .GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
        .Where(matches => matches.Count() > 1)
        .Select(matches => matches.Key)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static string Detail(object row, IReadOnlySet<string> repeatedNames, string? projectRoot)
    {
        var item = Describe(row);
        if (item.Name is null || !repeatedNames.Contains(item.Name))
        {
            return string.Empty;
        }

        string path = ProjectPathDisplay.Format(item.Path, projectRoot);
        return string.IsNullOrWhiteSpace(path) ? $"记录 {item.Id}" : path;
    }

    public static string Hint(object row, string? projectRoot)
    {
        var item = Describe(row);
        return string.Join('\n', new[] { ProjectPathDisplay.Format(item.Path, projectRoot), item.Note }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    private static (long Id, string? Name, string? Path, string? Note) Describe(object row) => row switch
    {
        DerivationEdgeView edge => (edge.PeerObjectId, edge.PeerName, edge.PeerSubText, null),
        FileLinkView link => (link.PeerObjectId, link.PeerName, link.PeerDisplayPath, link.Note),
        ReverseReferenceView reference => (reference.SourceObjectId, reference.SourceName, reference.SourceSubText, reference.FieldName),
        _ => default
    };
}
