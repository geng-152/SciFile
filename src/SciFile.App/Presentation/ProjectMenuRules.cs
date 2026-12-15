using SciFile.Core.Projects;

namespace SciFile.App.Presentation;

/// <summary>项目菜单与欢迎窗口的文案规则；项目列表统一在项目管理窗口。</summary>
public static class ProjectMenuRules
{
    public static string ProjectMenuTitle(ProjectRecord? current) =>
        current is null ? "项目" : $"项目：{current.Name}";

    public static string Title(ProjectRecord? current) =>
        current is null ? "SciFile" : $"SciFile — {current.Name}";

    public static string WindowTitle(ProjectRecord project) => $"SciFile — {project.Name}";

    public static bool IsCurrent(ProjectRecord project, ProjectRecord? current) =>
        current is not null && string.Equals(project.Id, current.Id, StringComparison.Ordinal);
}
