using System.Diagnostics;
using System.IO;
using System.Windows;
using SciFile.App.Dialogs;
using SciFile.Core.Projects;

namespace SciFile.App;

public partial class App
{
    /// <summary>完整项目备份：选项目外的 zip 路径，预检已知缺失，打包科研文件与 .scifile 必要数据。</summary>
    internal async Task BackupCurrentProjectAsync(MainWindow owner)
    {
        if (CurrentProject is not { } project)
        {
            AppDialog.Show(owner, "请先打开一个项目。", "备份项目", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_workspace?.ViewModel.IsProjectBusy == true)
        {
            AppDialog.Show(owner, "当前项目正在扫描或处理任务，请完成或取消后再备份。", "备份项目", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ProjectLayout layout = ProjectLayout.ForRoot(project.RootPath);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "备份项目",
            Filter = "SciFile 项目备份 ZIP|*.zip",
            DefaultExt = ".zip",
            AddExtension = true,
            FileName = $"{project.Name}_{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dialog.ShowDialog(owner) != true) return;

        var service = new ProjectBackupService(layout);
        ProjectBackupPlan plan;
        try
        {
            await owner.SavePendingProjectEditsAsync();
            _workspace?.ViewModel.StorageGuard?.RequireCurrent();
            string destination = dialog.FileName;
            plan = await Task.Run(() => service.PreflightAsync(destination));
        }
        catch (Exception ex)
        {
            AppDialog.Show(owner, Presentation.FailureText.Describe(ex), "无法开始备份", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (plan.KnownMissing.Count > 0)
        {
            string sample = string.Join("\n", plan.KnownMissing.Select(m => $"· {m.RelativePath}"));
            MessageBoxResult confirm = AppDialog.Show(owner,
                $"找不到 {plan.KnownMissing.Count} 个原文件。备份会保留它们的标签、笔记等整理信息，但不包含这些文件的内容。\n\n{sample}\n\n仍然继续备份吗？",
                "部分文件无法备份", MessageBoxButton.OKCancel, MessageBoxImage.Warning, confirmLabel: "继续备份");
            if (confirm != MessageBoxResult.OK) return;
        }

        if (!ReferenceEquals(owner, MainWindow) || CurrentProject?.Id != project.Id ||
            _workspace?.ViewModel.IsProjectBusy == true || !owner.IsEnabled)
        {
            if (owner.IsVisible && owner.IsEnabled)
                AppDialog.Show(owner, "当前项目已切换或正在处理其他任务，请稍后重新备份。", "备份项目", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var progressWindow = new ProjectBackupProgressWindow(project.Name);
        using var cts = new CancellationTokenSource();
        progressWindow.CancelRequested += () => cts.Cancel();
        var progress = new Progress<ProjectBackupProgress>(progressWindow.Update);
        bool wasEnabled = owner.IsEnabled;
        owner.IsEnabled = false;
        progressWindow.ShowProgress(owner);
        try
        {
            ProjectBackupResult result = await CreateBackupAfterSavingEditsAsync(owner, service, plan, progress, cts.Token);
            progressWindow.Finish();
            progressWindow.Close();
            string missingNote = result.Manifest.KnownMissing.Length == 0
                ? string.Empty
                : $"\n\n有 {result.Manifest.KnownMissing.Length} 个原文件未找到。备份只保留了它们的整理信息，未包含文件内容。";
            MessageBoxResult open = AppDialog.Show(owner,
                $"备份已保存并通过检查。{missingNote}\n\n保存位置\n{result.PackagePath}\n\n要恢复项目，请将 ZIP 解压到空文件夹，再用「打开已有项目」选择解压出的项目文件夹。原项目会保留。",
                "备份完成", MessageBoxButton.YesNo, MessageBoxImage.Information,
                confirmLabel: "打开所在文件夹", declineLabel: "完成");
            if (open == MessageBoxResult.Yes)
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{result.PackagePath}\"") { UseShellExecute = true }); }
                catch { }
            }
        }
        catch (OperationCanceledException)
        {
            progressWindow.Finish();
            progressWindow.Close();
            AppDialog.Show(owner, "已取消备份，未完成的备份文件已清理。", "备份项目", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            progressWindow.Finish();
            progressWindow.Close();
            AppDialog.Show(owner, $"备份失败，没有生成可用的备份包。\n\n{Presentation.FailureText.Describe(ex)}", "备份项目", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (progressWindow.IsVisible) progressWindow.Close();
            owner.IsEnabled = wasEnabled;
        }
    }

    private static async Task<ProjectBackupResult> CreateBackupAfterSavingEditsAsync(MainWindow window,
        ProjectBackupService service, ProjectBackupPlan plan, IProgress<ProjectBackupProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await window.SavePendingProjectEditsAsync();
        cancellationToken.ThrowIfCancellationRequested();
        return await Task.Run(() => service.CreateAsync(plan, progress, cancellationToken), cancellationToken);
    }
}
