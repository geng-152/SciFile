namespace SciFile.Core.Projects;

/// <summary>本机项目入口的一条记录；权威身份与名称仍以项目内 .scifile/project.json 为准。</summary>
public sealed record ProjectRecord(
    string Id,
    string Name,
    string RootPath,
    bool IsArchived = false,
    string? LastOpenedUtc = null);

/// <summary>打开项目时实际发生的情况，用于界面提示与测试断言。</summary>
public enum ProjectOpenKind
{
    /// <summary>文件夹里已有项目，但本机还没有登记过：登记后打开。</summary>
    NewlyRegistered,

    /// <summary>本机已登记在同一路径：直接打开。</summary>
    Registered,

    /// <summary>同一项目出现在另一路径、原位置仍有同一项目：按副本处理并分配新身份。</summary>
    CopyAsNew,

    /// <summary>同一项目出现在另一路径、原位置已不是该项目：按手工移动处理，只更新登记路径。</summary>
    Moved,

    /// <summary>新建项目成功后打开。</summary>
    Created
}

public sealed record OpenedProject(ProjectRecord Project, ProjectOpenKind Kind)
{
    // Only produced for a closed, unchanged project after both checks pass. Never persisted.
    internal string? CheckedFingerprint { get; init; }
    public ProjectStorage? Storage { get; init; }
}

/// <summary>归档项目以只读方式打开时，任何写库请求都会抛出；界面应先提示取消归档。</summary>
public sealed class ProjectReadOnlyException : InvalidOperationException
{
    public ProjectReadOnlyException(string message = "项目已归档，当前只能查看；取消归档后才能修改。")
        : base(message)
    {
    }
}

/// <summary>同一项目出现在另一路径且无法自动判断时，由用户明确选择处理方式。</summary>
public enum ProjectIdentityChoice
{
    /// <summary>能确定就自动处理；无法确定时抛出 <see cref="ProjectLocationConflictException"/>。</summary>
    Auto,
    TreatAsCopy,
    TreatAsMoved
}

/// <summary>无法确定是副本还是手工移动时抛出；界面应让用户选择“更新原项目位置”或“作为新项目”。</summary>
public sealed class ProjectLocationConflictException : IOException
{
    public ProjectLocationConflictException(string message, string oldRootPath, string newRootPath)
        : base(message)
    {
        OldRootPath = oldRootPath;
        NewRootPath = newRootPath;
    }

    public bool CopyOnly { get; init; }
    public string OldRootPath { get; }

    public string NewRootPath { get; }
}
