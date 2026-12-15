namespace SciFile.Core.Domain;

/// <summary>
/// 统一的路径规范化工具：折叠相对路径、统一反斜杠、区分盘符与 UNC，并提供长路径前缀支持。
/// </summary>
public static class PathNormalizer
{
    public const int MaxLegacyPathLength = 260;

    /// <summary>
    /// 规范化用于展示和存储的原始路径（保持原始大小写）。
    /// </summary>
    public static string NormalizeDisplayPath(string rawPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawPath);

        string trimmed = rawPath.Trim();
        if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = @"\\" + trimmed[8..];
        }
        else if (trimmed.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[4..];
        }

        string full = Path.GetFullPath(trimmed).Replace('/', '\\');
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && full.Length > root.Length)
        {
            full = full.TrimEnd('\\');
        }

        return full;
    }

    /// <summary>
    /// 生成用于唯一索引与比对的小写归一化路径键。
    /// </summary>
    public static string ToPathKey(string path) => NormalizeDisplayPath(path).ToLowerInvariant();

    /// <summary>
    /// 获取父目录的小写归一化键；根目录返回空字符串。
    /// </summary>
    public static string ToParentDirKey(string path)
    {
        string normalized = NormalizeDisplayPath(path);
        string? parent = Path.GetDirectoryName(normalized);
        return string.IsNullOrEmpty(parent) ? string.Empty : ToPathKey(parent);
    }

    /// <summary>
    /// 当路径达到或超过 260 字符时附加 \\?\（或 \\?\UNC\）长路径前缀，用于内部只读文件访问。
    /// </summary>
    public static string ToLongPath(string path)
    {
        string normalized = NormalizeDisplayPath(path);
        if (normalized.Length < MaxLegacyPathLength)
        {
            return normalized;
        }

        if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return @"\\?\UNC\" + normalized[2..];
        }

        return @"\\?\" + normalized;
    }
}
