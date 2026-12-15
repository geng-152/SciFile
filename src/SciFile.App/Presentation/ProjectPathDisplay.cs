using System.IO;
using SciFile.Core.Domain;

namespace SciFile.App.Presentation;

internal static class ProjectPathDisplay
{
    public static string Format(string? path, string? projectRoot)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        if (string.IsNullOrEmpty(projectRoot) || !Path.IsPathFullyQualified(path)) return path;

        string relative = Path.GetRelativePath(
            PathNormalizer.NormalizeDisplayPath(projectRoot),
            PathNormalizer.NormalizeDisplayPath(path));
        return relative == "." ? "项目文件夹" : relative;
    }
}
