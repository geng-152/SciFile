using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SciFile.Core.Domain;

namespace SciFile.Core.Projects;

/// <summary>新建前按系统实际位置检查。只请求创建子目录所需的访问权，不用用户文件做写入探针。</summary>
public sealed record ProjectCreationLocation(string? Error = null, string? Warning = null)
{
    public static ProjectCreationLocation Inspect(string folder)
    {
        string path = PathNormalizer.NormalizeDisplayPath(folder);
        if (!Directory.Exists(path)) return new(Error: "文件夹不存在或不可访问，请另选位置。");
        if (!OperatingSystem.IsWindows()) return new();
        string actual;
        using (var handle = CreateFileW(PathNormalizer.ToLongPath(path), 0, 7, 0, 3, 0x02000000, 0))
        {
            if (handle.IsInvalid) return new(Error: "无法访问所选项目位置，请检查文件夹权限。");
            var name = new StringBuilder(32768);
            uint length = GetFinalPathNameByHandleW(handle, name, (uint)name.Capacity, 0);
            if (length == 0 || length >= name.Capacity) return new(Error: "无法确认文件夹的实际位置，请直接选择项目文件夹。");
            actual = PathNormalizer.NormalizeDisplayPath(name.ToString());
        }

        string Known(Environment.SpecialFolder key) => Environment.GetFolderPath(key);
        string home = Known(Environment.SpecialFolder.UserProfile);
        string documents = Known(Environment.SpecialFolder.MyDocuments);
        var result = Classify(actual,
            [Known(Environment.SpecialFolder.Windows), Environment.SystemDirectory, Known(Environment.SpecialFolder.ProgramFiles),
             Known(Environment.SpecialFolder.ProgramFilesX86), Environment.GetEnvironmentVariable("ProgramW6432"), AppContext.BaseDirectory],
            [Known(Environment.SpecialFolder.DesktopDirectory), documents, Downloads(home)],
            [], // Sync warnings are shared with opening existing projects in ProjectStorage.
            [.. new[] { "WeChat Files", "xwechat_files", "Tencent Files" }
                .Where(_ => documents.Length != 0).Select(n => Path.Combine(documents, n))]);
        if (result.Error is not null) return result;
        if (ProjectNestingRules.IsDriveOrUncRoot(actual))
            return new(Error: "不能将整个磁盘或共享位置作为项目。");
        using var access = CreateFileW(PathNormalizer.ToLongPath(path), 0x0004, 7, 0, 3, 0x02000000, 0);
        return access.IsInvalid ? new(Error: "此处没有创建项目管理目录的权限，请另选可写入的文件夹。") : result;
    }

    internal static ProjectCreationLocation Classify(string path, string?[] blocked, string?[] broad,
        string?[] sync, string?[] chat)
    {
        bool Inside(string? location) => !string.IsNullOrWhiteSpace(location) &&
            ProjectNestingRules.IsSameOrInside(path, location);
        if (blocked.Any(Inside)) return new(Error: "不能在系统目录或软件安装目录创建项目，请另选独立文件夹。");
        var warnings = new List<string>();
        if (broad.Any(p => !string.IsNullOrWhiteSpace(p) &&
            PathNormalizer.ToPathKey(path) == PathNormalizer.ToPathKey(p)))
            warnings.Add("你选择了整个桌面、文档或下载目录。项目将纳入其中与课题无关的文件，备份也可能包含这些内容。");
        if (sync.Any(Inside)) warnings.Add("所选文件夹位于同步盘。其他设备或同步工具同时改动管理文件，可能造成冲突或数据丢失。");
        if (chat.Any(Inside)) warnings.Add("所选文件夹位于聊天接收目录。自动接收或清理附件可能改变项目内容。");
        return warnings.Count == 0 ? new() : new(Warning: string.Join("\n", warnings) +
            "\n建议为课题单独建立一个本地文件夹。仍要在这里创建项目吗？");
    }

    private static string? Downloads(string home)
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        int result = SHGetKnownFolderPath(in id, 0, 0, out nint path);
        try { return result == 0 ? Marshal.PtrToStringUni(path) : home.Length > 0 ? Path.Combine(home, "Downloads") : null; }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string file, uint access, uint share, nint security, uint creation,
        uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint size, uint flags);
}
