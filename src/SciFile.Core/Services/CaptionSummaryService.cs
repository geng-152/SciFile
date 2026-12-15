using System.Text;
using SciFile.Core.Domain;

namespace SciFile.Core.Services;

/// <summary>
/// 单图与单实验的测试条件摘要生成服务。
/// </summary>
public sealed class CaptionSummaryService
{
    private readonly MetadataService _metadata;
    private readonly DerivationService _derivations;

    public CaptionSummaryService(
        MetadataService metadata,
        DerivationService derivations)
    {
        _metadata = metadata;
        _derivations = derivations;
    }

    // 文件的副标题是本机路径。仅科研记录的副标题可用作编号。
    private static string SourceCode(DerivationEdgeView edge) =>
        edge.PeerKind == ObjectKind.File ? string.Empty : edge.PeerSubText;

    private static string SourceName(DerivationEdgeView edge) =>
        string.IsNullOrWhiteSpace(SourceCode(edge)) ? edge.PeerName : $"{edge.PeerName} ({SourceCode(edge)})";

    /// <summary>展开直接上游记录已录入的字段值（保留单位原文、不换算），用于结果图摘要携带实验条件。</summary>
    private async Task<List<(string SourceName, List<(string Name, string Value)> Items)>> LoadUpstreamConditionsAsync(
        ObjectLineageDto lineage,
        ObjectDetailDto current,
        IReadOnlyDictionary<long, string> choiceLabels,
        CancellationToken cancellationToken)
    {
        var groups = new List<(string SourceName, List<(string Name, string Value)> Items)>();
        if (lineage.UpstreamInputs.Count == 0)
        {
            return groups;
        }

        var ownConditions = current.FieldValues
            .Select(fv => (Name: fv.FieldName, Value: MetadataService.FormatFieldValueDisplay(fv, choiceLabels)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Value))
            .Select(x => (x.Name, x.Value))
            .ToHashSet();

        foreach (DerivationEdgeView upstream in lineage.UpstreamInputs.Where(edge => !edge.IsPeerTrashed).Take(5))
        {
            ObjectDetailDto? upstreamDetail = await _metadata
                .GetObjectDetailAsync(upstream.PeerObjectId, cancellationToken)
                .ConfigureAwait(false);
            if (upstreamDetail is null)
            {
                continue;
            }

            var items = new List<(string Name, string Value)>();
            var seen = new HashSet<(string Name, string Value)>();
            foreach (FieldValueDto fv in upstreamDetail.FieldValues)
            {
                string formatted = MetadataService.FormatFieldValueDisplay(fv, choiceLabels);
                if (string.IsNullOrWhiteSpace(formatted))
                {
                    continue;
                }

                if (ownConditions.Contains((fv.FieldName, formatted)) || !seen.Add((fv.FieldName, formatted)))
                {
                    continue;
                }

                items.Add((fv.FieldName, formatted));
                if (items.Count >= 12)
                {
                    break;
                }
            }

            if (items.Count > 0)
            {
                groups.Add((SourceName(upstream), items));
            }
        }

        return groups;
    }

    public async Task<(string PlainText, string MarkdownText)> GenerateConditionSummaryAsync(
        long objectId,
        CancellationToken cancellationToken = default)
    {
        ObjectDetailDto? detail = await _metadata.GetObjectDetailAsync(objectId, cancellationToken).ConfigureAwait(false);
        if (detail is null)
        {
            throw new InvalidOperationException("未找到指定的对象记录。");
        }

        IReadOnlyList<FieldDefinitionDto> defs = await _metadata.GetFieldDefinitionsAsync(includeDisabled: true, cancellationToken).ConfigureAwait(false);
        Dictionary<long, string> choiceLabels = defs.SelectMany(f => f.Choices).ToDictionary(c => c.Id, c => c.Label);
        ObjectLineageDto lineage = await _derivations.GetLineageAsync(objectId).ConfigureAwait(false);

        string code = detail.Kind == ObjectKind.File ? string.Empty : detail.EntityCode;
        var conditions = new List<(string Name, string Value)>();
        foreach (FieldValueDto fv in detail.FieldValues)
        {
            string formatted = MetadataService.FormatFieldValueDisplay(fv, choiceLabels);
            if (!string.IsNullOrWhiteSpace(formatted))
            {
                conditions.Add((fv.FieldName, formatted));
            }
        }

        List<(string SourceName, List<(string Name, string Value)> Items)> upstreamConditions =
            await LoadUpstreamConditionsAsync(lineage, detail, choiceLabels, cancellationToken).ConfigureAwait(false);

        string kindLabel = ObjectKindHelper.ToDisplayLabel(detail.Kind);
        var plain = new StringBuilder();
        plain.AppendLine($"[{kindLabel}] {detail.DisplayName}");
        if (!string.IsNullOrWhiteSpace(detail.Summary))
        {
            plain.AppendLine($"笔记：{detail.Summary.Trim()}");
        }
        if (conditions.Count > 0)
        {
            plain.AppendLine("测试与实验条件：");
            foreach ((string name, string val) in conditions)
            {
                plain.AppendLine($"- {name}: {val}");
            }
        }
        if (upstreamConditions.Count > 0)
        {
            plain.AppendLine("来源记录的测试条件：");
            foreach ((string sourceName, List<(string Name, string Value)> items) in upstreamConditions)
            {
                plain.AppendLine($"- {sourceName}");
                foreach ((string name, string val) in items)
                {
                    plain.AppendLine($"  {name}: {val}");
                }
            }
        }
        if (detail.Tags.Count > 0)
        {
            plain.AppendLine($"标签：{string.Join(" / ", detail.Tags.Select(t => t.HierarchyPath))}");
        }
        if (lineage.UpstreamInputs.Count > 0)
        {
            plain.AppendLine("来源：");
            foreach (DerivationEdgeView up in lineage.UpstreamInputs)
            {
                plain.AppendLine($"- {SourceName(up)}");
            }
        }
        if (!string.IsNullOrWhiteSpace(code))
        {
            plain.AppendLine($"代号：{code}");
        }

        var md = new StringBuilder();
        md.AppendLine($"### {detail.DisplayName}（{kindLabel}）");
        if (!string.IsNullOrWhiteSpace(detail.Summary))
        {
            md.AppendLine();
            md.AppendLine(detail.Summary.Trim());
        }
        if (conditions.Count > 0)
        {
            md.AppendLine();
            md.AppendLine("**关键测试条件**");
            foreach ((string name, string val) in conditions)
            {
                md.AppendLine($"- **{name}**: {val}");
            }
        }
        if (upstreamConditions.Count > 0)
        {
            md.AppendLine();
            md.AppendLine("**来源记录的测试条件**");
            foreach ((string sourceName, List<(string Name, string Value)> items) in upstreamConditions)
            {
                md.AppendLine($"- **{sourceName}**");
                foreach ((string name, string val) in items)
                {
                    md.AppendLine($"  - **{name}**: {val}");
                }
            }
        }
        if (detail.Tags.Count > 0)
        {
            md.AppendLine();
            md.AppendLine($"**标签**: {string.Join(", ", detail.Tags.Select(t => $"`{t.HierarchyPath}`"))}");
        }
        if (lineage.UpstreamInputs.Count > 0)
        {
            md.AppendLine();
            md.AppendLine("**来源**");
            foreach (DerivationEdgeView up in lineage.UpstreamInputs)
            {
                string sourceCode = SourceCode(up);
                string suffix = string.IsNullOrWhiteSpace(sourceCode) ? string.Empty : $" (`{sourceCode}`)";
                md.AppendLine($"- {up.PeerName}{suffix}");
            }
        }
        if (!string.IsNullOrWhiteSpace(code))
        {
            md.AppendLine();
            md.AppendLine($"**记录编号**: `{code}`");
        }

        return (plain.ToString().TrimEnd(), md.ToString().TrimEnd());
    }
}
