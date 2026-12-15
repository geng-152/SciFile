using System.Globalization;
using SciFile.Core.Projects;

namespace SciFile.App.Presentation;

/// <summary>欢迎窗口、项目管理窗口与只读横幅的纯展示规则；不读写磁盘。</summary>
public static class ProjectPresentationRules
{
    public static string StatusLabel(ProjectRecord project, bool locationAvailable) =>
        !locationAvailable ? "位置暂时无法访问"
        : project.IsArchived ? "已归档 · 只读"
        : "使用中";

    public static string PrimaryActionLabel(ProjectRecord project, bool locationAvailable, bool isCurrent) =>
        !locationAvailable ? "找到项目文件夹…"
        : isCurrent ? "返回项目"
        : project.IsArchived ? "只读打开"
        : "打开项目";

    public static string LastOpenedLabel(ProjectRecord project, TimeZoneInfo localZone)
    {
        if (!DateTimeOffset.TryParse(project.LastOpenedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset stamp))
            return "从未打开";
        return TimeZoneInfo.ConvertTime(stamp, localZone).ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
    }

    public static string ArchiveActionLabel(ProjectRecord project, bool isCurrent) =>
        project.IsArchived ? "取消归档"
        : isCurrent ? "归档当前项目…"
        : "归档";

    public static string ArchiveExplanation(ProjectRecord project, bool isCurrent) =>
        project.IsArchived ? "取消归档后恢复编辑与自动扫描。"
        : isCurrent ? "将保存并关闭当前项目，回到欢迎窗口。文件留在原处。归档后只能查看，取消归档后可以编辑。"
        : "项目会移到「已归档」列表，文件留在原处。归档后只能查看，取消归档后可以编辑。";

    public static string RemoveExplanation(ProjectRecord project) =>
        $"仅从这台电脑的列表中移除「{project.Name}」。原文件和整理信息（.scifile）都保留在 {project.RootPath}\n以后可用「打开已有项目」重新打开。";

    public static string RelocateExplanation(ProjectRecord project) =>
        $"选择项目「{project.Name}」的新文件夹位置。只更新软件记住的位置，不移动任何文件。";

    public static string ReadOnlyBannerText => "项目已归档 · 只读";

    public static string OpenFolderTitle => "打开已有项目";

    public static string NewProjectHint => "SciFile 会扫描所选文件夹和子文件夹，不会移动或修改原文件。";
}
