using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Data.Sqlite;
using SciFile.Core.Domain;
using SciFile.App.Dialogs;
using SciFile.App.Services;
using SciFile.App.ViewModels;
using SciFile.Core.Projects;
using SciFile.Core.Scanning;
using SciFile.Core.Services;

namespace SciFile.App;

public partial class App
{
    private ProjectCatalog? _projects;
    private ProjectWorkspace? _workspace;
    private string _appRoot = string.Empty;
    private bool _switchingProject;
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _projectDrafts = new();

    private static async Task<DesktopLayout?> PrepareWorkspaceViewAsync(MainViewModel viewModel)
    {
        var layout = viewModel.SettingsService is { } settings
            ? await settings.GetJsonAsync<DesktopLayout>(SettingsService.WindowLayoutKey)
            : null;
        // 首次查询就用保存的视图，避免把折叠目录下的列表选择带到网格的其他页。
        if (layout is not null) viewModel.IsGridView = layout.Grid;
        await viewModel.PrepareStartupAsync();
        return layout;
    }

    internal ProjectCatalog? Catalog => _projects;
    internal ProjectRecord? CurrentProject => _workspace?.ViewModel.CurrentProject;
    internal bool IsProjectBusyNow => _workspace?.ViewModel.IsProjectBusy == true;


    /// <summary>欢迎页的新建入口：先选文件夹与名称，成功后打开该项目。</summary>
    internal async Task<bool> TryCreateProjectFromWelcomeAsync(Window owner)
    {
        ProjectCatalog catalog = EnsureCatalog();
        if (!ProjectFolderDialog.TryPickNewProject(owner, catalog, out string name, out string folder))
        {
            return false;
        }

        try
        {
            GuardBusyForProjectMaintenance();
            OpenedProject opened;
            try { opened = await catalog.CreateAsync(name, folder, makeActive: false); }
            catch (StorageConfirmationRequiredException request)
            {
                if (!ConfirmStorage(owner, request)) return false;
                opened = await catalog.CreateAsync(name, folder, makeActive: false, storageApproval: request.Key);
            }
            await OpenRecordAsync(opened.Project, owner: owner, checkedProject: opened);
            return true;
        }
        catch (Exception ex)
        {
            AppDialog.Show(owner, Presentation.FailureText.Describe(ex), "新建项目失败", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    /// <summary>欢迎页/项目管理窗口的打开入口：选文件夹后按 projectId 登记、复制或移动。</summary>
    internal async Task<bool> TryOpenProjectFolderFromWelcomeAsync(Window owner)
    {
        string? folder = ProjectFolderDialog.PickFolder(owner, "打开已有项目");
        if (folder is null) return false;
        return await TryOpenFolderAsync(owner, folder);
    }

    internal async Task<bool> TryOpenFolderAsync(Window owner, string folder, string? expectedId = null)
    {
        try
        {
            if (_workspace?.ViewModel.IsChecking != true) GuardBusyForProjectMaintenance();
            if (MainWindow is MainWindow currentWindow && _workspace is not null && !_workspace.ViewModel.IsChecking)
                await currentWindow.SavePendingProjectEditsAsync();
            OpenedProject? opened = await CheckFolderAsync(owner, folder, expectedId);
            if (opened is null) return false;
            await OpenRecordAsync(opened.Project, owner: owner, backgroundCheck: opened.Kind == ProjectOpenKind.Registered,
                checkedProject: opened);
            return true;
        }
        catch (Exception ex)
        {
            AppDialog.Show(owner, Presentation.FailureText.Describe(ex), "打开项目失败", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private static bool ConfirmStorage(Window? owner, StorageConfirmationRequiredException request) =>
        AppDialog.Show(owner, request.Message, "确认项目位置", MessageBoxButton.OKCancel,
            MessageBoxImage.Warning, MessageBoxResult.Cancel, "继续使用", "取消") == MessageBoxResult.OK;

    private async Task<OpenedProject?> CheckFolderAsync(Window owner, string folder, string? expectedId = null,
        bool unarchive = false)
    {
        ProjectCatalog catalog = EnsureCatalog();
        ProjectUpgradeRequest? approvedUpgrade = null;
        SearchRepairRequest? approvedRepair = null;
        string? storageApproval = null;
        var choice = ProjectIdentityChoice.Auto;
        while (true)
        {
            using var cts = new CancellationTokenSource();
            ProjectBackupProgressWindow? window = null;
            IProgress<ProjectBackupProgress>? progress = null;
            StorageConfirmationRequiredException? storage = null;
            ProjectLocationConflictException? conflict = null;
            ProjectUpgradeRequiredException? upgrade = null;
            SearchRepairRequiredException? repair = null;
            bool enabled = owner.IsEnabled;
            try
            {
                owner.IsEnabled = false;
                // WPF 在构造时就登记窗口。启动已有加载窗，另建未显示的窗口会阻止最后关窗时退出。
                if (owner is not ProjectLoadingWindow)
                {
                    window = new ProjectBackupProgressWindow(Path.GetFileName(folder), "正在检查项目文件");
                    window.CancelRequested += cts.Cancel;
                    progress = new Progress<ProjectBackupProgress>(window.Update);
                    window.ShowProgress(owner);
                }
                return await Task.Run(() => catalog.OpenAsync(folder, choice, cts.Token,
                    makeActive: false, expectedId: expectedId, unarchive: unarchive, progress: progress,
                    approvedUpgrade: approvedUpgrade, approvedRepair: approvedRepair, storageApproval: storageApproval));
            }
            catch (OperationCanceledException) { return null; }
            catch (StorageConfirmationRequiredException ex) { storage = ex; }
            catch (ProjectLocationConflictException ex) { conflict = ex; }
            catch (ProjectUpgradeRequiredException ex) { upgrade = ex; }
            catch (SearchRepairRequiredException ex) { repair = ex; }
            finally
            {
                window?.Finish();
                window?.Close();
                owner.IsEnabled = enabled;
            }
            if (storage is not null)
            {
                if (!ConfirmStorage(owner, storage)) return null;
                storageApproval = storage.Key;
                choice = ProjectIdentityChoice.Auto;
                approvedRepair = null;
                approvedUpgrade = null;
                continue;
            }
            if (repair is not null)
            {
                if (AppDialog.Show(owner, repair.Message, "检查项目搜索", MessageBoxButton.OKCancel,
                    MessageBoxImage.Warning, MessageBoxResult.Cancel, "重建并打开") != MessageBoxResult.OK) return null;
                approvedRepair = repair.Request;
                continue;
            }
            approvedRepair = null;
            if (upgrade is not null)
            {
                if (AppDialog.Show(owner, upgrade.Message, "升级项目整理信息", MessageBoxButton.OKCancel,
                    MessageBoxImage.Warning, MessageBoxResult.Cancel, "升级并打开") != MessageBoxResult.OK) return null;
                approvedUpgrade = upgrade.Request;
                continue;
            }
            approvedUpgrade = null;
            if (ProjectIdentityDialog.Ask(owner, conflict!) is not { } answer) return null;
            choice = answer;
        }
    }

    internal async Task OpenProjectFromManagerAsync(ProjectRecord project, ProjectManagementWindow owner)
    {
        if (await TryOpenFolderAsync(owner, project.RootPath, project.Id) && owner.IsVisible) owner.Close();
    }

    private async Task OpenRecordAsync(ProjectRecord project, MainWindow? closing = null, Window? owner = null,
        bool backgroundCheck = false, OpenedProject? checkedProject = null)
    {
        ProjectCatalog catalog = EnsureCatalog();
        if (!Directory.Exists(project.RootPath))
        {
            throw new DirectoryNotFoundException($"项目位置暂时无法访问：{project.RootPath}\n它可能已被移动或删除；可从项目管理窗口重新指定项目位置。");
        }

        ProjectRecord? current = CurrentProject;
        if (current is not null && current.Id == project.Id && current.IsArchived == project.IsArchived &&
            PathNormalizer.ToPathKey(current.RootPath) == PathNormalizer.ToPathKey(project.RootPath)) return;
        if (_workspace?.ViewModel.IsChecking != true) GuardBusyForProjectMaintenance();
        else if (_switchingProject) throw new InvalidOperationException("正在打开项目，请稍候。");
        _switchingProject = true;
        ProjectWorkspace? previous = _workspace;
        MainWindow? previousWindow = previous is not null ? MainWindow as MainWindow : closing;
        ProjectWorkspace? next = null;
        MainWindow? nextWindow = null;
        Window? loadingOwner = owner ?? previousWindow ?? MainWindow;
        var loading = new ProjectLoadingWindow(project.Name);
        try
        {
            loading.ShowFor(loadingOwner);
            await LoadShortcutsAsync();
            if (previous is not null && previousWindow is not null) await previousWindow.PrepareProjectSwitchAsync();
            if (previous is not null && current is not null)
            {
                _projectDrafts[current.Id] = previous.ViewModel.CaptureProjectDrafts();
            }

            ProjectLayout layout = ProjectLayout.ForRoot(project.RootPath);
            next = await ProjectWorkspace.OpenAsync(layout, project.IsArchived,
                new Progress<ScanProgressReport>(loading.UpdateProgress), expectedId: project.Id,
                backgroundCheck: backgroundCheck, checkedProject: checkedProject);
            if (_projectDrafts.TryGetValue(project.Id, out var drafts)) next.ViewModel.RestoreProjectDrafts(drafts);
            next.ViewModel.SetProjects(catalog.Projects, project);
            DesktopLayout? savedLayout = await PrepareWorkspaceViewAsync(next.ViewModel);
            nextWindow = new(next.ViewModel, savedLayout) { Title = $"SciFile — {project.Name}", IsEnabled = false };
            // 构造时已恢复窗口布局。WPF 不允许以不激活的方式首次显示最大化窗口。
            nextWindow.ShowActivated = nextWindow.WindowState == WindowState.Maximized;
            nextWindow.Show();
            await next.ViewModel.CompleteStartupAsync();
            await catalog.ActivateAsync(project.Id);
        }
        catch
        {
            nextWindow?.CloseAfterProjectSwitch();
            if (next is not null) await next.DisposeAsync();
            throw;
        }
        finally
        {
            loading.Finish();
            _switchingProject = false;
        }

        _workspace = next;
        MainWindow = nextWindow;
        nextWindow.IsEnabled = true;
        previousWindow?.CloseAfterProjectSwitch();
        nextWindow.Activate();
        next.ViewModel.StartCheck();
        if (previous is not null) await previous.DisposeAsync();
    }

    internal async Task ArchiveProjectAsync(string id, bool archived, Window? owner = null)
    {
        ProjectCatalog catalog = EnsureCatalog();
        GuardBusyForProjectMaintenance();
        if (!archived && catalog.Projects.FirstOrDefault(p => p.Id == id) is { IsArchived: true } current)
        {
            var opened = await CheckFolderAsync(owner ?? MainWindow, current.RootPath, current.Id, unarchive: true);
            if (opened is null) return;
            if (CurrentProject?.Id != id)
            {
                RefreshProjectChoices();
                return;
            }
            await OpenRecordAsync(opened.Project, owner: owner, checkedProject: opened);
            _workspace!.ViewModel.StatusText = "已取消归档，恢复编辑与自动扫描。";
            return;
        }

        if (archived && catalog.ActiveProject?.Id == id)
        {
            MainWindow? oldWindow = MainWindow as MainWindow;
            ProjectWorkspace? old = _workspace;
            if (oldWindow is not null) oldWindow.IsEnabled = false;
            try
            {
                if (oldWindow is not null) await oldWindow.PrepareProjectSwitchAsync();
                await catalog.SetArchivedAsync(id, archived: true);
            }
            catch
            {
                if (oldWindow is not null) oldWindow.IsEnabled = true;
                throw;
            }
            _workspace = null;
            if (old is not null)
            {
                _projectDrafts[id] = old.ViewModel.CaptureProjectDrafts();
                await old.DisposeAsync();
            }

            SqliteConnection.ClearAllPools();
            _switchingProject = false;
            await ShowWelcomeUntilResolvedAsync(closing: oldWindow);
            return;
        }

        await catalog.SetArchivedAsync(id, archived);
        RefreshProjectChoices();
    }

    /// <summary>只移除本机入口；项目文件夹与 .scifile 原样保留，以后可重新打开。</summary>
    internal async Task RemoveProjectAsync(string id)
    {
        ProjectCatalog catalog = EnsureCatalog();
        GuardBusyForProjectMaintenance();
        if (catalog.ActiveProject?.Id == id)
        {
            MainWindow? oldWindow = MainWindow as MainWindow;
            ProjectWorkspace? old = _workspace;
            if (oldWindow is not null) oldWindow.IsEnabled = false;
            try
            {
                if (oldWindow is not null) await oldWindow.PrepareProjectSwitchAsync();
                await catalog.RemoveAsync(id);
            }
            catch
            {
                if (oldWindow is not null) oldWindow.IsEnabled = true;
                throw;
            }
            _workspace = null;
            if (old is not null)
            {
                _projectDrafts[id] = old.ViewModel.CaptureProjectDrafts();
                await old.DisposeAsync();
            }

            SqliteConnection.ClearAllPools();
            _switchingProject = false;
            await ShowWelcomeUntilResolvedAsync(closing: oldWindow);
            return;
        }

        await catalog.RemoveAsync(id);
        RefreshProjectChoices();
    }

    internal async Task RenameProjectAsync(string id, string name)
    {
        try { await EnsureCatalog().RenameAsync(id, name); }
        catch (StorageConfirmationRequiredException request)
        {
            if (!ConfirmStorage(null, request)) return;
            await EnsureCatalog().RenameAsync(id, name, storageApproval: request.Key);
        }
        RefreshProjectChoices();
    }

    internal async Task<bool> RelocateProjectAsync(Window owner, string id, string folder)
    {
        if (await CheckFolderAsync(owner, folder, id) is null) return false;
        RefreshProjectChoices();
        return true;
    }

    internal async Task CloseCurrentProjectAsync()
    {
        if (_workspace?.ViewModel.IsChecking != true) GuardBusyForProjectMaintenance();
        MainWindow? oldWindow = MainWindow as MainWindow;
        ProjectWorkspace? old = _workspace;
        if (oldWindow is not null)
        {
            oldWindow.IsEnabled = false;
            try { await oldWindow.PrepareProjectSwitchAsync(); }
            catch { oldWindow.IsEnabled = true; throw; }
        }
        _workspace = null;
        if (old is not null && _projects?.ActiveProject is { } active)
        {
            _projectDrafts[active.Id] = old.ViewModel.CaptureProjectDrafts();
            await old.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        await EnsureCatalog().ClearActiveAsync();
        await ShowWelcomeUntilResolvedAsync(closing: oldWindow);
    }

    /// <summary>欢迎窗口循环：窗口自己处理新建/打开并标记 Started；关闭窗口即退出应用。</summary>
    private Task ShowWelcomeUntilResolvedAsync(MainWindow? closing)
    {
        var welcome = new WelcomeWindow(this);
        MainWindow = welcome;
        if (closing is { IsVisible: true })
        {
            // 欢迎窗口加载后再关闭项目窗口，避免 WPF 因最后一个窗口关闭而退出。
            welcome.Loaded += CloseProjectWindow;

            void CloseProjectWindow(object sender, RoutedEventArgs e)
            {
                welcome.Loaded -= CloseProjectWindow;
                closing.CloseAfterProjectSwitch();
            }
        }

        welcome.ShowDialog();
        if (welcome.Started)
        {
            return Task.CompletedTask;
        }

        Shutdown(0);
        return Task.CompletedTask;
    }

    internal bool HasOpenProject => _workspace is not null && MainWindow is { IsVisible: true };


    private ProjectCatalog EnsureCatalog()
    {
        if (_projects is null) throw new InvalidOperationException("还没准备好项目列表，请稍后重试。");
        return _projects;
    }

    private void GuardBusyForProjectMaintenance()
    {
        _workspace?.ViewModel.StorageGuard?.RequireCurrent();
        if (_switchingProject) throw new InvalidOperationException("正在打开项目，请稍候。");
        if (_workspace?.ViewModel.IsProjectBusy == true)
        {
            throw new InvalidOperationException("当前项目正在扫描或处理任务，请完成或取消后再变更项目。");
        }
    }

    private void RefreshProjectChoices()
    {
        if (_projects is null || _workspace is null || _projects.ActiveProject is not { } active) return;
        _workspace.ViewModel.SetProjects(_projects.Projects, active);
        if (MainWindow is MainWindow window) window.Title = $"SciFile — {active.Name}";
    }

    internal static void OpenProjectFolderInExplorer(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            }
        }
        catch
        {
            // 打开资源管理器失败不改变项目状态。
        }
    }
}
