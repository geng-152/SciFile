using SciFile.Core.Domain;

namespace SciFile.Core.Projects;

/// <summary>
/// 一个项目文件夹内的固定布局：项目根下 .scifile 保存身份、管理库、封面与缓存。
/// 这里只负责路径与 project.json，不打开数据库、不扫描文件。
/// </summary>
public sealed class ProjectLayout
{
    public const string ManagementDirectoryName = ProjectNestingRules.ManagementDirectoryName;
    public const string ManifestFileName = "project.json";
    public const string DatabaseFileName = "scifile.db";
    public const string CoversDirectoryName = "covers";
    public const string CacheDirectoryName = "cache";

    private ProjectLayout(string root, string? temporaryDirectory = null)
    {
        Root = root;
        ScifileDirectory = Path.Combine(root, ManagementDirectoryName);
        ManifestPath = Path.Combine(ScifileDirectory, ManifestFileName);
        DatabasePath = Path.Combine(temporaryDirectory ?? ScifileDirectory, DatabaseFileName);
        CoversDirectory = Path.Combine(ScifileDirectory, CoversDirectoryName);
        CacheDirectory = Path.Combine(temporaryDirectory ?? ScifileDirectory, CacheDirectoryName);
    }

    public string Root { get; }
    public string ScifileDirectory { get; }
    public string ManifestPath { get; }
    public string DatabasePath { get; }
    public string CoversDirectory { get; }
    public string CacheDirectory { get; }

    public static ProjectLayout ForRoot(string rootPath) =>
        new(PathNormalizer.NormalizeDisplayPath(rootPath));

    public async Task<ProjectLayout> CreateArchiveViewAsync(string temporaryDirectory, CancellationToken ct = default)
    {
        var view = new ProjectLayout(Root, temporaryDirectory);
        using var source = await ProjectSource.OpenAsync(this, ct).ConfigureAwait(false);
        await source.InspectAsync(ct).ConfigureAwait(false);
        await source.SnapshotAsync(view.DatabasePath, ct).ConfigureAwait(false);
        await new Data.DatabaseMigrator(new Data.SqliteConnectionFactory(view.DatabasePath, false, false))
            .MigrateAsync(ct, keepUpgradeCopy: false).ConfigureAwait(false);
        await ProjectSearchIndex.CheckCopyAsync(view.DatabasePath, true, ct).ConfigureAwait(false);
        var plan = await ProjectLocationPlan.ReadAsync(view, null, null, false, ct).ConfigureAwait(false);
        if (!string.Equals(plan.OldRoot, Root, StringComparison.OrdinalIgnoreCase))
            await plan.ApplyAsync(view.DatabasePath, ct).ConfigureAwait(false);
        await Data.DatabaseMigrator.InspectAsync(view.DatabasePath, ct, full: true).ConfigureAwait(false);
        await ProjectIntegrity.VerifyAsync(view.DatabasePath, CoversDirectory, ct).ConfigureAwait(false);
        return view;
    }

    internal ProjectLayout InDirectory(string path) => new(Root, path);

    public static bool HasManagementDirectory(string rootPath) =>
        Directory.Exists(Path.Combine(PathNormalizer.NormalizeDisplayPath(rootPath), ManagementDirectoryName));

    public bool HasManifest => File.Exists(ManifestPath);

    public void RequireDatabase()
    {
        if (!File.Exists(DatabasePath))
        {
            throw new InvalidDataException($"找不到项目的整理信息，已停止打开。\n文件：{DatabasePath}\n如有备份，请解压到空文件夹，再用「打开已有项目」打开。");
        }
    }

    public async Task RequireCurrentDatabaseAsync(CancellationToken ct = default, OpenedProject? checkedProject = null)
    {
        if (Directory.Exists(Path.Combine(ScifileDirectory, ProjectInstall.Journal)))
            throw new InvalidDataException("上次项目操作未完成，请从「打开已有项目」重新检查并恢复。");
        using var source = await ProjectSource.OpenAsync(this, ct).ConfigureAwait(false);
        // The catalog released its locks before the UI switched projects. Match the entire
        // manifest and database again under new locks, never just file length or timestamp.
        if (!source.Immutable || checkedProject is not { Kind: ProjectOpenKind.Registered, CheckedFingerprint: { } fingerprint }
            || checkedProject.Project.RootPath != Root || await source.FingerprintAsync(ct).ConfigureAwait(false) != fingerprint)
        {
            var (upgrade, damage) = await source.InspectWithSearchAsync(ct).ConfigureAwait(false);
            if (upgrade)
                throw new InvalidDataException("此项目需要升级整理信息，请从「打开已有项目」确认后再继续。");
            if (damage is not null)
                throw new InvalidDataException("搜索索引不完整，请从「打开已有项目」检查并重建。");
        }
        await using var db = await new Data.SqliteConnectionFactory(source.View.DatabasePath, false,
            readOnly: true, immutable: source.Immutable).CreateOpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT root_path FROM scan_roots WHERE is_enabled=1 ORDER BY id LIMIT 1;";
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is string saved &&
            PathNormalizer.ToPathKey(saved) != PathNormalizer.ToPathKey(Root))
            throw new InvalidDataException("项目位置已变化，请从「打开已有项目」核对位置后再继续。");
    }

    public async Task<bool> InspectDatabaseAsync(CancellationToken ct = default)
    {
        RequireDatabase();
        using var source = await ProjectSource.OpenAsync(this, ct, allowLiveRead: true).ConfigureAwait(false);
        return await source.InspectAsync(ct).ConfigureAwait(false);
    }

    /// <summary>读取并校验项目身份；文件缺失或内容无效时抛出，绝不自动重建。</summary>
    public async Task<ProjectManifest> ReadManifestAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(ManifestPath))
        {
            throw new InvalidDataException($"找不到项目信息文件：{ManifestPath}");
        }

        string json = await File.ReadAllTextAsync(ManifestPath, cancellationToken).ConfigureAwait(false);
        try
        {
            return ProjectManifest.FromJson(json);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"{ex.Message}\n文件：{ManifestPath}", ex);
        }
    }

    /// <summary>仅在选定的普通文件夹里创建管理目录与身份文件；失败时只清理本次新建的 .scifile。</summary>
    public async Task<ProjectManifest> CreateAsync(ProjectManifest manifest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!Directory.Exists(Root))
        {
            throw new DirectoryNotFoundException($"项目文件夹不存在或不可访问：{Root}");
        }

        if (Directory.Exists(ScifileDirectory) || File.Exists(ScifileDirectory))
        {
            throw new InvalidOperationException($"此处已有 .scifile，未创建项目。\n{ScifileDirectory}\n请用「打开已有项目」打开，或另选文件夹新建。请勿删除 .scifile。");
        }

        DirectoryStamp? createdManagementDirectory = null;
        try
        {
            Directory.CreateDirectory(ScifileDirectory);
            createdManagementDirectory = new(ScifileDirectory);
            Directory.CreateDirectory(CoversDirectory);
            await WriteManifestAsync(manifest, cancellationToken).ConfigureAwait(false);
            return manifest;
        }
        catch
        {
            if (createdManagementDirectory?.Current == true)
            {
                try
                {
                    Directory.Delete(ScifileDirectory, recursive: true);
                }
                catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"项目没有创建成功，且新建的 .scifile 未能清理，请手动检查：{ScifileDirectory}\n{cleanupEx.Message}", cleanupEx);
                }
            }

            throw;
        }
    }

    /// <summary>原子替换 project.json：先写同目录临时文件，再覆盖目标；失败时保留原文件。</summary>
    public async Task WriteManifestAsync(ProjectManifest manifest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!Directory.Exists(ScifileDirectory))
        {
            throw new DirectoryNotFoundException($"项目缺少保存整理信息的 .scifile 文件夹：{ScifileDirectory}");
        }

        var owner = new DirectoryStamp(ScifileDirectory);
        string temp = ManifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, manifest.ToJson(), cancellationToken).ConfigureAwait(false);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    owner.RequireCurrent();
                    File.Move(temp, ManifestPath, overwrite: true);
                    return;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 6)
                {
                    await Task.Delay(25 * attempt, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (owner.Current && File.Exists(temp))
            {
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>把项目内文件的绝对路径换算成以反斜杠分隔的相对路径；不在项目内返回 null。</summary>
    public string? TryGetRelativePath(string fullPath)
    {
        string normalized = PathNormalizer.NormalizeDisplayPath(fullPath);
        if (!ProjectNestingRules.IsSameOrInside(normalized, Root) ||
            string.Equals(normalized, Root, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string relative = Path.GetRelativePath(Root, normalized).Replace('/', '\\');
        if (relative == ".." || relative.StartsWith("..\\", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            return null;
        }

        return relative;
    }

    internal string RequireResearchFile(string path)
    {
        string? relative = TryGetRelativePath(path);
        if (relative is null || relative.Split('\\').Any(part =>
            part.Equals(ManagementDirectoryName, StringComparison.OrdinalIgnoreCase) ||
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.EndsWith('.') || part.EndsWith(' ')))
            throw new InvalidOperationException("只能选择本项目内的科研文件。");

        string current = Root;
        foreach (string part in relative.Split('\\'))
        {
            current = Path.Combine(current, part);
            var attributes = File.GetAttributes(current);
            if (attributes.HasFlag(FileAttributes.ReparsePoint) ||
                (attributes.HasFlag(FileAttributes.Directory) && HasManagementDirectory(current)))
                throw new InvalidOperationException($"不能选择链接或其他项目内的文件。\n{current}");
        }
        if (!File.Exists(current)) throw new FileNotFoundException("找不到所选文件，请检查文件位置。", path);
        return relative;
    }

    public static string? TryGetProjectRelativePath(string rootPath, string fullPath) =>
        ForRoot(rootPath).TryGetRelativePath(fullPath);
}
