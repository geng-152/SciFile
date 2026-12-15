using SciFile.Core.Domain;

namespace SciFile.Core.Projects;

/// <summary>项目文件夹边界、嵌套与“副本还是手工移动”的纯规则；不做磁盘读写，便于直接测试。</summary>
public static class ProjectNestingRules
{
    public const string ManagementDirectoryName = ".scifile";

    /// <summary>盘符根（C:\）或 UNC 共享根（\\server\share）不能直接作为项目文件夹。</summary>
    public static bool IsDriveOrUncRoot(string rootPath)
    {
        string full = PathNormalizer.NormalizeDisplayPath(rootPath);
        string? pathRoot = Path.GetPathRoot(full);
        return pathRoot is not null &&
               string.Equals(full.TrimEnd('\\'), pathRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>候选路径是否等于根本身或位于其内部，同级的 Proj2 不属于 Proj。</summary>
    public static bool IsSameOrInside(string candidatePath, string rootPath)
    {
        string candidate = PathNormalizer.NormalizeDisplayPath(candidatePath);
        string root = PathNormalizer.NormalizeDisplayPath(rootPath);
        if (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = root.TrimEnd('\\') + "\\";
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsManagementDirectoryName(string directoryName) =>
        string.Equals(directoryName, ManagementDirectoryName, StringComparison.OrdinalIgnoreCase);

    /// <summary>新建项目前的纯规则检查；磁盘上是否已有 .scifile 由 ProjectLayout 判断。返回 null 表示允许。</summary>
    public static string? ValidateCreateRoot(string rootPath, IEnumerable<ProjectRecord> registeredProjects)
    {
        if (IsDriveOrUncRoot(rootPath))
        {
            return "请选择硬盘或共享位置里的一个文件夹，不能将整个硬盘或共享位置作为项目。";
        }

        foreach (ProjectRecord project in registeredProjects)
        {
            if (IsSameOrInside(rootPath, project.RootPath))
            {
                return string.Equals(PathNormalizer.NormalizeDisplayPath(rootPath), PathNormalizer.NormalizeDisplayPath(project.RootPath), StringComparison.OrdinalIgnoreCase)
                    ? $"这个文件夹已经是项目「{project.Name}」。请用「打开已有项目」。"
                    : $"不能在项目「{project.Name}」的文件夹内部再建项目。";
            }

            if (IsSameOrInside(project.RootPath, rootPath))
            {
                return $"所选文件夹内部已有项目「{project.Name}」。请另选文件夹，项目内不能再放其他项目。";
            }
        }

        return null;
    }

    /// <summary>同一 projectId 出现在另一路径时，依据原位置状态决定处理方式。</summary>
    public enum IdentityCase
    {
        Registered,
        Copy,
        Move,
        AskUser
    }

    /// <param name="registeredSameRoot">本机登记的项目根是否就是这次打开的文件夹。</param>
    /// <param name="oldDriveReady">原登记路径所在驱动器当前是否可访问；不可访问时无法区分移动与复制。</param>
    /// <param name="oldRootStillSameProject">原路径上仍是同一个 projectId 的项目。</param>
    public static IdentityCase DecideIdentityCase(bool registeredSameRoot, bool oldDriveReady, bool oldRootStillSameProject)
    {
        if (registeredSameRoot) return IdentityCase.Registered;
        if (!oldDriveReady) return IdentityCase.AskUser;
        return oldRootStillSameProject ? IdentityCase.Copy : IdentityCase.Move;
    }

    /// <summary>登记路径所在卷是否就绪；用于区分“文件夹被移走”和“硬盘暂时未连接”。</summary>
    public static bool IsDriveReady(string path)
    {
        try
        {
            string full = PathNormalizer.NormalizeDisplayPath(path);
            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return false;
            return new DriveInfo(root).IsReady;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
