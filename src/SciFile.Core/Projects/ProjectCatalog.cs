using SciFile.Core.Data;
using SciFile.Core.Domain;

namespace SciFile.Core.Projects;

/// <summary>
/// 单文件夹项目的入口编排：新建、打开、登记、归档、移除、重命名与重新定位。
/// 项目内容以项目内 .scifile 为准；这里只写本机入口清单，绝不移动或删除科研文件。
/// </summary>
public sealed class ProjectCatalog
{
    private enum OldProjectState
    {
        SameProject,
        NotProject,
        Unreadable
    }

    private readonly ProjectRegistry _registry;
    internal Func<string, ProjectStorage> InspectStorage { get; init; } = ProjectStorage.Inspect;

    private ProjectStorage CheckStorage(string root, string? approval)
    {
        var storage = InspectStorage(root);
        storage.RequireApproval(approval, _registry);
        return storage;
    }
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ProjectCatalog(string appRoot)
        : this(new ProjectRegistry(ProjectRegistry.DefaultFilePath(appRoot)))
    {
    }

    public ProjectCatalog(ProjectRegistry registry) => _registry = registry;

    public IReadOnlyList<ProjectRecord> Projects => _registry.Projects;

    public ProjectRecord? ActiveProject => _registry.ActiveProject;

    public string? ThemePreference => _registry.ThemePreference;

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        _registry.InitializeAsync(cancellationToken);

    /// <summary>初始化管理目录及数据库后登记新项目，保留文件夹中已有的科研文件。</summary>
    public async Task<OpenedProject> CreateAsync(string name, string rootPath, CancellationToken cancellationToken = default,
        bool makeActive = true, string? storageApproval = null)
    {
        string root = PathNormalizer.NormalizeDisplayPath(rootPath);
        ProjectStorage.RequireLocalPath(root);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(root))
            {
                throw new DirectoryNotFoundException($"项目文件夹不存在或不可访问：{root}");
            }

            var storage = CheckStorage(root, storageApproval);
            string? ruleError = ProjectNestingRules.ValidateCreateRoot(root, _registry.Projects);
            if (ruleError is not null) throw new InvalidOperationException(ruleError);
            if (ProjectCreationLocation.Inspect(root).Error is { } error) throw new InvalidOperationException(error);

            ProjectLayout layout = ProjectLayout.ForRoot(root);
            if (Directory.Exists(layout.ScifileDirectory) || File.Exists(layout.ScifileDirectory))
            {
                throw new InvalidOperationException($"此处已有 .scifile，未创建项目。\n{layout.ScifileDirectory}\n请用「打开已有项目」打开，或另选文件夹新建。请勿删除 .scifile。");
            }

            ValidateProjectTree(layout, cancellationToken);
            ProjectManifest manifest = ProjectManifest.CreateNew(name);
            storage.RequireSame(InspectStorage(root));
            await layout.CreateAsync(manifest, cancellationToken).ConfigureAwait(false);
            var created = new DirectoryStamp(layout.ScifileDirectory);
            ProjectRecord record = new(manifest.ProjectId, manifest.Name, root, IsArchived: false,
                LastOpenedUtc: DateTimeOffset.UtcNow.ToString("O"));
            try
            {
                var factory = new SqliteConnectionFactory(layout.DatabasePath, pooling: false);
                await new DatabaseMigrator(factory).MigrateAsync(cancellationToken).ConfigureAwait(false);
                created.RequireCurrent();
                await _registry.AddAsync(record, makeActive, cancellationToken, storageKey: storage.WarningKey).ConfigureAwait(false);
            }
            catch
            {
                if (created.Current) TryRemoveFreshManagementDirectory(layout);
                throw;
            }

            return new OpenedProject(record, ProjectOpenKind.Created) { Storage = storage };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>打开已有项目文件夹；按 projectId 识别登记、副本或手工移动。</summary>
    public async Task<OpenedProject> OpenAsync(string rootPath,
        ProjectIdentityChoice identityChoice = ProjectIdentityChoice.Auto,
        CancellationToken cancellationToken = default,
        bool makeActive = true, string? expectedId = null, bool unarchive = false,
        IProgress<ProjectBackupProgress>? progress = null, ProjectUpgradeRequest? approvedUpgrade = null,
        SearchRepairRequest? approvedRepair = null, string? storageApproval = null)
    {
        string root = PathNormalizer.NormalizeDisplayPath(rootPath);
        ProjectStorage.RequireLocalPath(root);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(root))
            {
                throw new DirectoryNotFoundException(ProjectNestingRules.IsDriveReady(root)
                    ? $"项目文件夹不存在：{root}\n它可能已被移动或删除；如果整个项目搬到了别处，可在项目列表里重新定位。"
                    : $"项目位置不可访问：{root}\n所在驱动器可能未连接；记录保持不变，连接后重试。");
            }

            var storage = CheckStorage(root, storageApproval);
            ProjectLayout layout = ProjectLayout.ForRoot(root);
            ValidateProjectTree(layout, cancellationToken);
            storage.RequireSame(InspectStorage(root));
            var prior = _registry.FindByRoot(root);
            await ProjectInstall.RecoverAsync(layout, prior, cancellationToken, _registry.InstallationId(prior)).ConfigureAwait(false);
            if (!layout.HasManifest)
            {
                throw new InvalidDataException($"没有找到 SciFile 项目信息。第一次整理普通文件夹，请选「新建项目」。如果以前整理过，请确认选对了完整的项目文件夹。\n文件夹：{root}");
            }

            ProjectManifest manifest = await layout.ReadManifestAsync(cancellationToken).ConfigureAwait(false);
            string? nestingError = ValidateOpenNesting(root, manifest.ProjectId);
            if (nestingError is not null) throw new InvalidOperationException(nestingError);
            if (expectedId != null && expectedId != manifest.ProjectId)
                throw new InvalidOperationException("此处的项目与本机列表中记住的项目不同，请从「打开已有项目」重新选择。");
            var byRoot = _registry.FindByRoot(root);
            if (byRoot != null && byRoot.Id != manifest.ProjectId)
                throw new InvalidOperationException($"本机列表中「{byRoot.Name}」也在这里。请核对位置后，从本机列表移除失效的项目。");
            if (manifest.PendingBackupId is null)
                await ProjectBackupVerification.RejectOrphanAsync(layout, manifest, cancellationToken).ConfigureAwait(false);
            using var source = await ProjectSource.OpenAsync(layout, cancellationToken, allowLiveRead: manifest.PendingBackupId is null)
                .ConfigureAwait(false);
            if (manifest != await layout.ReadManifestAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("项目身份已变化，请重新打开。");
            async Task ConfirmUpgradeAsync(bool independent)
            {
                source.RequireClosed();
                var request = new ProjectUpgradeRequest(root, manifest.ProjectId, manifest.Name, manifest.PendingBackupId,
                    independent, identityChoice, await source.FingerprintAsync(cancellationToken).ConfigureAwait(false));
                if (request != approvedUpgrade) throw new ProjectUpgradeRequiredException(request);
            }
            string installation = Guid.CreateVersion7().ToString("N");
            if (manifest.PendingBackupId != null)
            {
                if (byRoot != null) throw new InvalidOperationException("请把备份重新解压到另一个空文件夹。");
                var intake = await ProjectBackupVerification.CheckExtractedAsync(layout, manifest, progress, cancellationToken)
                    .ConfigureAwait(false);
                bool needsUpgrade = await source.InspectAsync(cancellationToken).ConfigureAwait(false);
                if (needsUpgrade) await ConfirmUpgradeAsync(true).ConfigureAwait(false);
                var independent = manifest.WithNewIdentity() with { PendingBackupId = null };
                var received = new ProjectRecord(independent.ProjectId, independent.Name, root, false, DateTimeOffset.UtcNow.ToString("O"));
                storage.RequireSame(InspectStorage(root));
                await ProjectInstall.PublishAsync(layout, independent, intake,
                    () => _registry.AddAsync(received, makeActive, CancellationToken.None, installation, storage.WarningKey), cancellationToken, backup: true,
                    source: source, installation: installation, upgrade: needsUpgrade,
                    finishing: () => progress?.Report(new(ProjectBackupPhase.Finishing, "正在准备独立的项目副本…"))).ConfigureAwait(false);
                return new(received, ProjectOpenKind.CopyAsNew) { Storage = storage };
            }
            bool checkTogether = source.Immutable && byRoot is { IsArchived: false };
            (bool upgrade, SearchDamage? checkedDamage) = checkTogether
                ? await source.InspectWithSearchAsync(cancellationToken).ConfigureAwait(false)
                : (await source.InspectAsync(cancellationToken).ConfigureAwait(false), null);
            var byId = _registry.FindById(manifest.ProjectId);
            bool registered = byRoot != null;
            bool differentFolder = byRoot != null && _registry.FolderIdentityChanged(byRoot);
            bool archived = byId?.IsArchived == true && !unarchive;

            OldProjectState oldState = registered || byId is null ? OldProjectState.NotProject
                : await InspectOldRootAsync(byId.RootPath, byId.Id, cancellationToken).ConfigureAwait(false);
            var decision = ProjectNestingRules.DecideIdentityCase(registered,
                oldState == OldProjectState.SameProject || (byId != null && oldState != OldProjectState.Unreadable && ProjectNestingRules.IsDriveReady(byId.RootPath)),
                oldState == OldProjectState.SameProject);
            bool copy = decision == ProjectNestingRules.IdentityCase.Copy;
            bool ambiguous = differentFolder || decision == ProjectNestingRules.IdentityCase.AskUser;
            var plan = await ProjectLocationPlan.ReadAsync(source.View, byId?.RootPath, copy ? byId?.RootPath : null,
                !registered || differentFolder, cancellationToken, immutable: source.Immutable).ConfigureAwait(false);
            bool relocated = !string.Equals(plan.OldRoot, root, StringComparison.OrdinalIgnoreCase);
            if (identityChoice == ProjectIdentityChoice.Auto && (ambiguous || plan.NeedsConfirmation))
                throw new ProjectLocationConflictException(
                    $"「{manifest.Name}」\n当前位置 {root}\n可沿用原记录 {plan.Accepted:N0} 项    需要核对 {plan.Review:N0} 项    缺失 {plan.Missing:N0} 项\n" +
                    "无法直接比对原件时，只有文件在项目内的位置、大小和修改时间都一致，才会沿用原记录。未匹配的记录会保留，方便之后核对。",
                    byId?.RootPath ?? plan.OldRoot, root) { CopyOnly = copy };
            copy |= (!registered || differentFolder) && identityChoice == ProjectIdentityChoice.TreatAsCopy;
            var resultManifest = copy ? manifest.WithNewIdentity() : manifest;
            var record = new ProjectRecord(resultManifest.ProjectId, resultManifest.Name, root,
                !copy && archived, DateTimeOffset.UtcNow.ToString("O"));
            bool publish = !record.IsArchived && (upgrade || !registered || relocated || differentFolder || copy);
            if (upgrade && publish) await ConfirmUpgradeAsync(copy).ConfigureAwait(false);
            bool repair = false;
            if (!record.IsArchived && !upgrade &&
                (checkTogether ? checkedDamage : await ProjectSearchIndex.DiagnoseAsync(source, cancellationToken).ConfigureAwait(false)) is { } damage)
            {
                source.RequireClosed();
                var request = new SearchRepairRequest(new(root, manifest.ProjectId, manifest.Name, null, copy,
                    identityChoice, await source.FingerprintAsync(cancellationToken).ConfigureAwait(false)), damage);
                if (request != approvedRepair) throw new SearchRepairRequiredException(request);
                repair = true;
            }
            bool applyLocation = publish;
            publish |= repair;
            Task Register() => (copy && !registered) || byId is null
                ? _registry.AddAsync(record, makeActive, CancellationToken.None, publish ? installation : null, storage.WarningKey)
                : _registry.UpdateAsync(record, CancellationToken.None, makeActive,
                    replaceId: copy ? byId.Id : null, rememberLocation: true, installationId: publish ? installation : null, storageKey: storage.WarningKey);
            cancellationToken.ThrowIfCancellationRequested();
            string? verified = checkTogether && !publish && !upgrade && !record.IsArchived && checkedDamage is null
                ? await source.FingerprintAsync(cancellationToken).ConfigureAwait(false) : null;
            storage.RequireSame(InspectStorage(root));
            if (publish)
                await ProjectInstall.PublishAsync(layout, resultManifest, plan, Register, cancellationToken,
                    source: source, installation: installation, upgrade: upgrade,
                    repair: repair, applyLocation: applyLocation,
                    finishing: () => progress?.Report(new(ProjectBackupPhase.Finishing, "正在完成项目检查…"))).ConfigureAwait(false);
            else await Register().ConfigureAwait(false);

            return new(record, copy ? ProjectOpenKind.CopyAsNew : byId is null ? ProjectOpenKind.NewlyRegistered :
                registered && !relocated && !differentFolder ? ProjectOpenKind.Registered : ProjectOpenKind.Moved)
                { CheckedFingerprint = verified, Storage = storage };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>只移除本机入口；项目文件夹、.scifile 与科研文件全部保留，之后仍可重新打开。</summary>
    public Task RemoveAsync(string id, CancellationToken cancellationToken = default) =>
        _registry.RemoveAsync(id, cancellationToken);

    /// <summary>关闭项目后清空“上次打开”，下次启动回到欢迎窗口；项目本身仍保留在列表中。</summary>
    public async Task ClearActiveAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _registry.SetActiveAsync(null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>归档只改登记状态；归档当前项目时清空当前项目，避免重启自动打开它。</summary>
    public async Task SetArchivedAsync(string id, bool archived, CancellationToken cancellationToken = default)
    {
        if (!archived && _registry.FindById(id) is { IsArchived: true } target)
        {
            await OpenAsync(target.RootPath, cancellationToken: cancellationToken, makeActive: false,
                expectedId: id, unarchive: true).ConfigureAwait(false);
            return;
        }
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ProjectRecord record = _registry.FindById(id) ?? throw new ArgumentException($"未知项目：{id}", nameof(id));
            if (record.IsArchived == archived) return;
            if (!archived) throw new InvalidOperationException("项目状态已变化，请重新选择项目。");
            await _registry.UpdateAsync(record with { IsArchived = archived }, cancellationToken).ConfigureAwait(false);
            if (archived && string.Equals(_registry.ActiveProject?.Id, id, StringComparison.Ordinal))
            {
                await _registry.SetActiveAsync(null, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>重命名先写项目内 project.json（权威名称），再更新本机登记；项目位置不可访问时拒绝。</summary>
    public async Task RenameAsync(string id, string name, CancellationToken cancellationToken = default, string? storageApproval = null)
    {
        string clean = ProjectManifest.NormalizeName(name);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ProjectRecord record = _registry.FindById(id) ?? throw new ArgumentException($"未知项目：{id}", nameof(id));
            if (record.IsArchived) throw new ProjectReadOnlyException("项目已归档，请先取消归档再重命名。");
            var storage = CheckStorage(record.RootPath, storageApproval);
            if (_registry.FolderIdentityChanged(record))
                throw new InvalidOperationException("项目位置已变化，请重新打开项目核对。");
            ProjectLayout layout = ProjectLayout.ForRoot(record.RootPath);
            if (!layout.HasManifest)
            {
                throw new IOException($"项目位置不可访问，无法重命名：{record.RootPath}");
            }

            ProjectManifest manifest = await layout.ReadManifestAsync(cancellationToken).ConfigureAwait(false);
            if (await layout.InspectDatabaseAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("请先打开项目并确认升级，再重命名。");
            if (manifest.ProjectId != id) throw new InvalidDataException("这里的项目已更换，无法重命名。请重新打开项目。");
            storage.RequireSame(InspectStorage(record.RootPath));
            ProjectManifest renamed = manifest.Rename(clean);
            await layout.WriteManifestAsync(renamed, cancellationToken).ConfigureAwait(false);
            try
            {
                await _registry.UpdateAsync(record with { Name = renamed.Name }, cancellationToken, storageKey: storage.WarningKey).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    storage.RequireSame(InspectStorage(record.RootPath));
                    await layout.WriteManifestAsync(manifest, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackEx) when (rollbackEx is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"项目已改名，但本机列表未能更新，也未能恢复原名。请检查项目名称。\n项目文件：{layout.ManifestPath}\n{rollbackEx.Message}", rollbackEx);
                }

                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RelocateAsync(string id, string newRootPath, CancellationToken cancellationToken = default,
        ProjectIdentityChoice choice = ProjectIdentityChoice.Auto, ProjectUpgradeRequest? approvedUpgrade = null)
    {
        if (_registry.FindById(id) is null) throw new InvalidOperationException("在本机列表中找不到这个项目。");
        await OpenAsync(newRootPath, choice, cancellationToken, makeActive: false, expectedId: id, approvedUpgrade: approvedUpgrade).ConfigureAwait(false);
    }

    internal static void ValidateProjectTree(ProjectLayout layout, CancellationToken ct)
    {
        if (ValidateNoProjectAncestor(layout.Root) is { } error) throw new InvalidOperationException(error);
        foreach (string path in new[] { layout.Root, layout.ScifileDirectory, layout.DatabasePath, layout.ManifestPath,
                     layout.CoversDirectory, layout.CacheDirectory })
            if ((File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"请选择实际的项目文件夹和文件，不能使用指向其他位置的链接。\n{path}");
        var stack = new Stack<string>();
        stack.Push(layout.Root);
        while (stack.TryPop(out string? parent))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var dir in new DirectoryInfo(parent).EnumerateDirectories())
            {
                if (ProjectNestingRules.IsManagementDirectoryName(dir.Name))
                {
                    if (parent != layout.Root) throw new InvalidOperationException($"项目内含另一项目。\n{parent}");
                    continue;
                }
                if (!dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) stack.Push(dir.FullName);
            }
        }
    }

    public Task ActivateAsync(string id, CancellationToken cancellationToken = default)
    {
        ProjectRecord record = _registry.FindById(id) ?? throw new ArgumentException($"未知项目：{id}", nameof(id));
        return _registry.UpdateAsync(record with
        {
            LastOpenedUtc = DateTimeOffset.UtcNow.ToString("O")
        }, cancellationToken, makeActive: true);
    }

    public Task SetThemePreferenceAsync(string? theme, CancellationToken cancellationToken = default) =>
        _registry.SetThemeAsync(theme, cancellationToken);

    private async Task<OldProjectState> InspectOldRootAsync(string oldRoot, string projectId, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows() && WindowsVolume.Remote(oldRoot)) return OldProjectState.Unreadable;
        ProjectLayout layout = ProjectLayout.ForRoot(oldRoot);
        try
        {
            _ = File.GetAttributes(layout.ManifestPath);
            ProjectManifest manifest = await layout.ReadManifestAsync(cancellationToken).ConfigureAwait(false);
            return string.Equals(manifest.ProjectId, projectId, StringComparison.Ordinal)
                ? OldProjectState.SameProject
                : OldProjectState.NotProject;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
        {
            return OldProjectState.NotProject;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return OldProjectState.Unreadable;
        }
    }

    /// <summary>沿父目录向上检查，拒绝把项目建在（或打开于）另一个项目文件夹内部，即使外层项目尚未登记。</summary>
    private static string? ValidateNoProjectAncestor(string root)
    {
        string? parent = Directory.GetParent(root)?.FullName;
        while (parent is not null)
        {
            if (ProjectLayout.HasManagementDirectory(parent) || ProjectNestingRules.IsManagementDirectoryName(Path.GetFileName(parent)))
            {
                return $"所选文件夹位于另一个 SciFile 项目内部：{parent}\n一个项目不能嵌套另一个项目；请先打开外层项目，或换一个位置。";
            }

            parent = Directory.GetParent(parent)?.FullName;
        }

        return null;
    }

    /// <summary>打开或作为副本登记时，项目文件夹不能位于另一个项目内部，也不能包住另一个项目。</summary>
    private string? ValidateOpenNesting(string root, string projectId)
    {
        if (ProjectNestingRules.IsDriveOrUncRoot(root))
        {
            return "不能直接使用盘符根目录或网络共享根目录作为项目文件夹。";
        }

        foreach (ProjectRecord other in _registry.Projects.Where(p => !string.Equals(p.Id, projectId, StringComparison.Ordinal)))
        {
            string otherRoot = PathNormalizer.NormalizeDisplayPath(other.RootPath);
            if (string.Equals(PathNormalizer.NormalizeDisplayPath(root), otherRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue; // 同路径的不同身份在打开前单独报告。
            }

            if (ProjectNestingRules.IsSameOrInside(root, otherRoot))
            {
                return $"不能在项目「{other.Name}」的文件夹内部再打开另一个项目。";
            }

            if (ProjectNestingRules.IsSameOrInside(otherRoot, root))
            {
                return $"所选文件夹内部已有项目「{other.Name}」；请另选文件夹，项目内不能再放其他项目。";
            }
        }

        return null;
    }

    private static void TryRemoveFreshManagementDirectory(ProjectLayout layout)
    {
        try
        {
            if (Directory.Exists(layout.ScifileDirectory))
            {
                Directory.Delete(layout.ScifileDirectory, recursive: true);
            }
        }
        catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"项目创建失败，且新建的 .scifile 未能清理，请手动检查：{layout.ScifileDirectory}\n{cleanupEx.Message}", cleanupEx);
        }
    }
}
