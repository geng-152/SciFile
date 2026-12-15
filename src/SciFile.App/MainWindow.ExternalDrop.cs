using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using SciFile.App.Dialogs;
using SciFile.App.Services;
using SciFile.Core.Projects;

namespace SciFile.App;

public partial class MainWindow
{
    private async Task OnExternalFilesDropAsync(FrameworkElement surface, DragEventArgs e)
    {
        e.Effects = DragDropEffects.None;
        e.Handled = true;
        ClearDropCue();
        if (!CanWriteDrop || !e.AllowedEffects.HasFlag(DragDropEffects.Copy)) return;
        var target = FindWorkspaceDropTarget(surface, e.OriginalSource as DependencyObject, external: true);
        if (target is null) return;

        _handlingWorkspaceDrop = true;
        using var intake = new ExternalDropFiles();
        try
        {
            // A virtual attachment can disappear as soon as the source's DoDragDrop returns.
            ReceiveBeforeDropEnds(e.Data, intake);
            if (intake.Sources.Count > 0) e.Effects = DragDropEffects.Copy;
            await Dispatcher.Yield(DispatcherPriority.Background);
            await ConfirmAndImportAsync(target, intake.Sources, intake.Notices);
        }
        catch (OperationCanceledException) { _viewModel.StatusText = "已取消复制文件到项目"; }
        catch (Exception ex)
        {
            _viewModel.StatusText = $"无法复制文件到项目：{Presentation.FailureText.Describe(ex)} 可以先下载或另存，再拖入。";
        }
        finally { _handlingWorkspaceDrop = false; }
    }

    private async void OnCopyFilesIntoProjectClick(object sender, RoutedEventArgs e)
    {
        if (!CanWriteDrop) return;
        var picker = new OpenFileDialog { Title = "选择要复制到项目的文件", Multiselect = true };
        if (picker.ShowDialog(this) != true) return;
        _handlingWorkspaceDrop = true;
        try
        {
            await ConfirmAndImportAsync(new(WorkspaceDropKind.Import, ActiveRecords.Root),
                picker.FileNames.Select(path => new ProjectImportSource(path)).ToArray(), []);
        }
        catch (Exception ex) { _viewModel.StatusText = $"无法复制文件到项目：{Presentation.FailureText.Describe(ex)}"; }
        finally { _handlingWorkspaceDrop = false; }
    }

    private void ReceiveBeforeDropEnds(IDataObject data, ExternalDropFiles intake)
    {
        if (ExternalDropFiles.HasFilePaths(data))
        {
            intake.Receive(data, (_, _, _) => { }, CancellationToken.None);
            return;
        }

        using var cancel = new CancellationTokenSource();
        var progress = new ProjectBackupProgressWindow(_viewModel.CurrentProject!.Name, "正在接收附件");
        bool finished = false;
        progress.CancelRequested += cancel.Cancel;
        progress.Closing += (_, args) =>
        {
            if (finished) return;
            args.Cancel = true;
            cancel.Cancel();
        };
        bool enabled = IsEnabled;
        var clock = Stopwatch.StartNew();
        long lastUpdate = -100;
        try
        {
            IsEnabled = false;
            progress.ShowProgress(this);
            intake.Receive(data, (name, completed, total) =>
            {
                if (clock.ElapsedMilliseconds - lastUpdate < 90) return;
                lastUpdate = clock.ElapsedMilliseconds;
                progress.Update(new(ProjectBackupPhase.Packing, name, completed, total));
                Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            }, cancel.Token);
        }
        finally
        {
            finished = true;
            progress.Finish();
            progress.Close();
            IsEnabled = enabled;
        }
    }

    private async Task ConfirmAndImportAsync(WorkspaceDropTarget target, IReadOnlyList<ProjectImportSource> sources,
        IReadOnlyList<string> notices)
    {
        if (sources.Count == 0)
        {
            _viewModel.StatusText = "来源没有提供可保存的文件。请先下载附件或另存图片，再拖入。";
            return;
        }
        if (_viewModel.CurrentProject is not { } project || _viewModel.IsReadOnly || !IsVisible) return;
        string? category = target.Kind switch
        {
            WorkspaceDropKind.Tag => $"添加到项目后打上标签：{target.Node?.Tag?.HierarchyPath ?? target.Node?.Label}",
            WorkspaceDropKind.Favorite => "添加到项目后加入收藏",
            _ => null
        };
        var registeredPaths = await _viewModel.GetRegisteredImportPathKeysAsync();
        if (_viewModel.CurrentProject?.Id != project.Id || _viewModel.IsReadOnly || !IsVisible) return;
        var dialog = new ProjectImportWindow(project.RootPath, sources, category, notices, registeredPaths) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Plan is not { } plan) return;

        using var cancel = new CancellationTokenSource();
        var progress = new ProjectBackupProgressWindow(project.Name, "正在复制到项目");
        bool finished = false;
        progress.CancelRequested += cancel.Cancel;
        progress.Closing += (_, args) =>
        {
            if (finished) return;
            args.Cancel = true;
            cancel.Cancel();
        };
        var updates = new Progress<ProjectImportProgress>(p =>
        {
            if (!finished) progress.Update(new(ProjectBackupPhase.Packing, p.Path, p.Completed, p.Total, p.Bytes, p.TotalBytes));
        });
        bool enabled = IsEnabled;
        ViewModels.MainViewModel.DropImportOutcome? outcome;
        try
        {
            IsEnabled = false;
            progress.ShowProgress(this);
            outcome = await _viewModel.ImportDroppedFilesAsync(plan, updates, cancel.Token);
            if (outcome is not null)
                await ClassifyDropAsync(target, outcome.Records);
        }
        finally
        {
            finished = true;
            progress.Finish();
            progress.Close();
            IsEnabled = enabled;
        }
        if (outcome is null) return;

        var result = outcome.Transfer;
        if (result.Copied == 0 && outcome.Records.Length > 0 && target.Kind == WorkspaceDropKind.Import)
            await _viewModel.NavigateToObjectByIdAsync(outcome.Records[0]);
        string folders = result.CreatedDirectories > 0 ? $"，建立 {result.CreatedDirectories:N0} 个文件夹" : "";
        string summary = $"{(result.Cancelled ? "已取消后续复制 · " : "")}已复制 {result.Copied:N0} 个文件{folders}，已在项目中找到 {outcome.Records.Length:N0} 条对应记录，跳过 {result.Skipped + notices.Count:N0} 项，失败 {result.Failures.Count:N0} 项";
        var details = notices.Concat(plan.Items.Where(i => i.Action == ProjectImportAction.Skip)
            .Select(i => $"{i.Source}：{i.Reason}")).Concat(result.Failures)
            .Concat(outcome.Unregistered.Select(path => $"还没有添加到项目：{path}。可检查忽略规则及回收站。")).ToList();
        if (outcome.RegistrationError is { } error) details.Insert(0, error);
        if (category is not null && outcome.Records.Length > 0) details.Add(_viewModel.StatusText);
        _viewModel.StatusText = summary;
        if (details.Count > 0 && IsVisible) ProjectImportWindow.ShowResult(this, summary, details);
    }
}
