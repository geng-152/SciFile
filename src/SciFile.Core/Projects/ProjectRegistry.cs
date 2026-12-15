using System.Text.Json;
using SciFile.Core.Domain;
using SciFile.Core.Scanning;

namespace SciFile.Core.Projects;

/// <summary>
/// 本机项目入口清单 library.json。它只记住“从哪里打开项目”，不是项目管理数据的保存处；
/// 读写失败时保留原文件、不拿空清单覆盖。旧版 projects.json 不读取、不修改、不删除。
/// </summary>
public sealed class ProjectRegistry
{
    public const int CurrentFormat = 1;
    public const string FileName = "library.json";

    private sealed record RegistryDocument(int Format, string? ActiveId, string? Theme, ProjectEntry[] Projects, string[]? StorageApprovals = null);

    private sealed record ProjectEntry(string Id, string Name, string RootPath, bool Archived, string? LastOpenedUtc, string? RootIdentity = null, string? InstallationId = null);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private RegistryDocument _state = new(CurrentFormat, null, null, []);

    public ProjectRegistry(string filePath) =>
        FilePath = Path.GetFullPath(filePath);

    public string FilePath { get; }

    public IReadOnlyList<ProjectRecord> Projects =>
        _state.Projects.Select(ToRecord).ToArray();

    public ProjectRecord? ActiveProject =>
        _state.ActiveId is null ? null : FindById(_state.ActiveId);

    public string? ThemePreference => _state.Theme;

    public static string DefaultFilePath(string appRoot) =>
        Path.Combine(Path.GetFullPath(appRoot), FileName);

    /// <summary>读取清单；文件不存在时创建空清单。内容无效时抛错且保持文件原样。</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(FilePath))
            {
                await SaveAsync(_state, cancellationToken).ConfigureAwait(false);
                return;
            }

            string json;
            try
            {
                json = await File.ReadAllTextAsync(FilePath, cancellationToken).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new IOException("系统拒绝读取本机项目列表。请检查 SciFile 的访问权限。", ex);
            }
            catch (IOException ex)
            {
                throw new IOException($"本机项目列表无法读取，文件未被修改：{FilePath}\n{ex.Message}", ex);
            }

            RegistryDocument document;
            try
            {
                document = JsonSerializer.Deserialize<RegistryDocument>(json, JsonOptions)
                    ?? throw new InvalidDataException("内容为空。");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"无法读取本机项目列表，文件未被修改：{FilePath}", ex);
            }

            Validate(document);
            _state = document;
        }
        finally
        {
            _gate.Release();
        }
    }

    public ProjectRecord? FindById(string id) =>
        _state.Projects.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal)) is { } entry
            ? ToRecord(entry)
            : null;

    public ProjectRecord? FindByRoot(string rootPath)
    {
        string key = PathNormalizer.ToPathKey(rootPath);
        return _state.Projects.FirstOrDefault(p => string.Equals(PathNormalizer.ToPathKey(p.RootPath), key, StringComparison.Ordinal)) is { } entry
            ? ToRecord(entry)
            : null;
    }

    internal string? InstallationId(ProjectRecord? project) =>
        project is null ? null : _state.Projects.Single(p => p.Id == project.Id).InstallationId;

    internal bool FolderIdentityChanged(ProjectRecord record)
    {
        string? previous = _state.Projects.Single(p => p.Id == record.Id).RootIdentity;
        return previous != null && FileIdentity.TryRead(record.RootPath) != previous;
    }

    internal bool StorageApproved(string key) => _state.StorageApprovals?.Contains(key) == true;

    private RegistryDocument Remember(string? key) => key == null || StorageApproved(key) ? _state :
        _state with { StorageApprovals = [.. (_state.StorageApprovals ?? []).TakeLast(127), key] };

    public async Task AddAsync(ProjectRecord project, bool makeActive, CancellationToken cancellationToken = default,
        string? installationId = null, string? storageKey = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state.Projects.Any(p => string.Equals(p.Id, project.Id, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"本机列表中已有此项目：{project.Id}");
            }

            if (_state.Projects.Any(p => string.Equals(PathNormalizer.ToPathKey(p.RootPath), PathNormalizer.ToPathKey(project.RootPath), StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"此文件夹已在项目列表中：{project.RootPath}");
            }

            ProjectEntry[] projects = [.. _state.Projects, ToEntry(project) with { InstallationId = installationId }];
            await SaveAsync(Remember(storageKey) with { Projects = projects, ActiveId = makeActive ? project.Id : _state.ActiveId }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateAsync(ProjectRecord project, CancellationToken cancellationToken = default, bool makeActive = false,
        string? replaceId = null, bool rememberLocation = false, string? installationId = null, string? storageKey = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int index = Array.FindIndex(_state.Projects, p => string.Equals(p.Id, replaceId ?? project.Id, StringComparison.Ordinal));
            if (index < 0) throw new ArgumentException($"未知项目：{project.Id}", nameof(project));
            ProjectEntry[] projects = (ProjectEntry[])_state.Projects.Clone();
            var updated = ToEntry(project) with { InstallationId = installationId ?? projects[index].InstallationId };
            projects[index] = rememberLocation ? updated : updated with { RootIdentity = projects[index].RootIdentity };
            string? activeId = makeActive || (replaceId != null && replaceId == _state.ActiveId) ? project.Id : _state.ActiveId;
            await SaveAsync(Remember(storageKey) with { Projects = projects, ActiveId = activeId },
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>只移除本机登记；不触碰项目文件夹、.scifile 或科研文件。</summary>
    public async Task RemoveAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ProjectEntry[] projects = _state.Projects.Where(p => !string.Equals(p.Id, id, StringComparison.Ordinal)).ToArray();
            if (projects.Length == _state.Projects.Length) throw new ArgumentException($"未知项目：{id}", nameof(id));
            await SaveAsync(_state with
            {
                Projects = projects,
                ActiveId = string.Equals(_state.ActiveId, id, StringComparison.Ordinal) ? null : _state.ActiveId,
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetActiveAsync(string? id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (id is not null && FindById(id) is null) throw new ArgumentException($"未知项目：{id}", nameof(id));
            if (string.Equals(_state.ActiveId, id, StringComparison.Ordinal)) return;
            await SaveAsync(_state with { ActiveId = id }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetThemeAsync(string? theme, CancellationToken cancellationToken = default)
    {
        string? normalized = theme is "Light" or "Dark" or "System" ? theme : null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (string.Equals(_state.Theme, normalized, StringComparison.Ordinal)) return;
            await SaveAsync(_state with { Theme = normalized }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static ProjectRecord ToRecord(ProjectEntry entry) =>
        new(entry.Id, entry.Name, PathNormalizer.NormalizeDisplayPath(entry.RootPath), entry.Archived, entry.LastOpenedUtc);

    private static ProjectEntry ToEntry(ProjectRecord project) => new(
        project.Id,
        ProjectManifest.NormalizeName(project.Name),
        PathNormalizer.NormalizeDisplayPath(project.RootPath),
        project.IsArchived,
        project.LastOpenedUtc,
        FileIdentity.TryRead(project.RootPath));

    private static void Validate(RegistryDocument document)
    {
        if (document.Format != CurrentFormat)
        {
            throw new InvalidDataException($"不认识的本机项目列表格式 {document.Format}。");
        }

        if (document.Projects is null) throw new InvalidDataException("本机项目列表不完整。");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (ProjectEntry entry in document.Projects)
        {
            if (entry is null || !Guid.TryParseExact(entry.Id, "N", out _))
            {
                throw new InvalidDataException("本机项目列表里有无效的项目编号。");
            }

            if (!ids.Add(entry.Id))
            {
                throw new InvalidDataException($"本机项目列表里有重复的项目编号：{entry.Id}");
            }

            try
            {
                ProjectManifest.NormalizeName(entry.Name);
            }
            catch (ArgumentException ex)
            {
                throw new InvalidDataException("本机项目列表里有无效的项目名称。", ex);
            }

            if (string.IsNullOrWhiteSpace(entry.RootPath) || !Path.IsPathFullyQualified(entry.RootPath))
            {
                throw new InvalidDataException($"项目「{entry.Name}」缺少有效的项目路径。");
            }

            if (!roots.Add(PathNormalizer.ToPathKey(entry.RootPath)))
            {
                throw new InvalidDataException($"本机项目列表里有重复的项目路径：{entry.RootPath}");
            }
        }

        if (document.ActiveId is not null && !ids.Contains(document.ActiveId))
        {
            throw new InvalidDataException("本机项目列表的当前项目不存在。");
        }

        if (document.Theme is not (null or "Light" or "Dark" or "System"))
        {
            throw new InvalidDataException("本机项目列表里的主题偏好无效。");
        }
    }

    private async Task SaveAsync(RegistryDocument next, CancellationToken cancellationToken)
    {
        string directory = Path.GetDirectoryName(FilePath) ?? throw new InvalidOperationException("项目列表文件路径无效。");
        Directory.CreateDirectory(directory);
        string temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(next, JsonOptions), cancellationToken).ConfigureAwait(false);
            using (var file = File.Open(temp, FileMode.Open, FileAccess.Write, FileShare.None)) file.Flush(true);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temp, FilePath, overwrite: true);
                    break;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 6)
                {
                    await Task.Delay(25 * attempt, cancellationToken).ConfigureAwait(false);
                }
            }

            _state = next;
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException("系统拒绝保存本机项目列表，原列表未被替换。请检查 SciFile 的写入权限。", ex);
        }
        catch (IOException ex)
        {
            throw new IOException($"本机项目列表保存失败，原有文件未被替换：{FilePath}\n{ex.Message}", ex);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
