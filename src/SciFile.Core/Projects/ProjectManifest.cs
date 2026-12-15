using System.Text.Json;

namespace SciFile.Core.Projects;

/// <summary>项目内 .scifile/project.json 的内容。它是项目身份与名称的权威来源，本机登记只是入口。</summary>
public sealed record ProjectManifest(
    int Format,
    string ProjectId,
    string Name,
    string CreatedAtUtc)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PendingBackupId { get; init; }

    public const int CurrentFormat = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static ProjectManifest CreateNew(string name) =>
        new(CurrentFormat, Guid.CreateVersion7().ToString("N"), NormalizeName(name), DateTimeOffset.UtcNow.ToString("O"));

    public static ProjectManifest FromJson(string json)
    {
        ProjectManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ProjectManifest>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("无法读取项目信息，原有数据未被修改。", ex);
        }

        if (manifest is null) throw new InvalidDataException("项目信息文件是空的，原有数据未被修改。");
        if (manifest.Format != CurrentFormat)
        {
            throw new InvalidDataException($"暂不支持此项目信息格式 {manifest.Format}，原有数据未被修改。");
        }

        if (manifest.PendingBackupId is not null && !Guid.TryParseExact(manifest.PendingBackupId, "N", out _))
            throw new InvalidDataException("备份信息不完整，请重新解压到空位置。");

        if (!Guid.TryParseExact(manifest.ProjectId, "N", out _))
        {
            throw new InvalidDataException("项目编号无效，原有数据未被修改。");
        }

        if (!DateTimeOffset.TryParse(manifest.CreatedAtUtc, out _))
        {
            throw new InvalidDataException("项目信息中的创建时间无效，原有数据未被修改。");
        }

        try
        {
            return manifest with { Name = NormalizeName(manifest.Name) };
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("项目信息中的项目名称无效，原有数据未被修改。", ex);
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public ProjectManifest Rename(string name) => this with { Name = NormalizeName(name) };

    public ProjectManifest WithNewIdentity() => this with { ProjectId = Guid.CreateVersion7().ToString("N") };

    /// <summary>项目名称只用于显示与备份默认文件名，限制为 1–100 个可显示字符。</summary>
    public static string NormalizeName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string clean = name.Trim();
        if (clean.Length > 100 || clean.Any(char.IsControl))
        {
            throw new ArgumentException("项目名称请使用 1–100 个可显示字符。");
        }

        return clean;
    }
}
