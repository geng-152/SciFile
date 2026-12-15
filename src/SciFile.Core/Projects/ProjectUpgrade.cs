namespace SciFile.Core.Projects;

/// <summary>只对本次检查过的项目、原始管理文件和用户选定的身份有效。</summary>
public sealed record ProjectUpgradeRequest(string RootPath, string ProjectId, string ProjectName,
    string? BackupId, bool Independent, ProjectIdentityChoice Choice, string Fingerprint);

public sealed class ProjectUpgradeRequiredException(ProjectUpgradeRequest request) : InvalidOperationException(
    $"「{request.ProjectName}」需要升级整理信息。\n{request.RootPath}\n\n" +
    (request.BackupId is not null ? "只升级解压出的副本，原备份和源项目不变。" :
        "升级前会在项目的 .scifile 文件夹内保留原整理信息和项目身份。这份副本不包含科研文件，不能代替完整备份。") +
    "\n升级后，旧版 SciFile 可能无法再打开此项目。可以先取消，用原版本做好完整备份。\n\n确认升级并继续打开吗？")
{
    public ProjectUpgradeRequest Request { get; } = request;
}
