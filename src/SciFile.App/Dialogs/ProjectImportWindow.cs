using System.IO;
using System.Windows;
using System.Windows.Controls;
using SciFile.App.Controls;
using SciFile.Core.Projects;

namespace SciFile.App.Dialogs;

internal sealed class ProjectImportWindow : Window
{
    private readonly string _projectRoot;
    private readonly IReadOnlyList<ProjectImportSource> _sources;
    private readonly IReadOnlyList<string> _notices;
    private readonly IReadOnlySet<string> _registeredPaths;
    private readonly TextBox _destination = new() { IsReadOnly = true };
    private readonly CheckBox _keepBoth = new() { Content = "遇到同名文件时，给新副本自动编号，保留两份", Margin = new Thickness(0, 9, 0, 0) };
    private readonly ListBox _preview = new();
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private readonly Button _confirm = DialogActionButtons.Create("确认", isDefault: true);
    private CancellationTokenSource? _planning;

    public ProjectImportWindow(string projectRoot, IReadOnlyList<ProjectImportSource> sources, string? category,
        IReadOnlyList<string> notices, IReadOnlySet<string> registeredPaths)
    {
        _projectRoot = projectRoot;
        _sources = sources;
        _notices = notices;
        _registeredPaths = registeredPaths;
        Title = "复制文件到项目";
        Width = 740;
        Height = 500;
        MinWidth = 450;
        MinHeight = 335;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        _destination.Text = projectRoot;

        var root = new DockPanel { Margin = new Thickness(18) };
        var top = new StackPanel();
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        if (category is not null)
            top.Children.Add(new TextBlock { Text = category, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        var location = new DockPanel();
        var browse = DialogActionButtons.Create("选择项目内文件夹…");
        browse.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(browse, Dock.Right);
        location.Children.Add(browse);
        location.Children.Add(_destination);
        top.Children.Add(new TextBlock { Text = "复制到（原文件保留在原位置）", Margin = new Thickness(0, 0, 0, 4) });
        top.Children.Add(location);
        top.Children.Add(_keepBoth);
        top.Children.Add(_summary);

        var footer = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = DialogActionButtons.Create("取消", isCancel: true);
        _confirm.IsEnabled = false;
        _confirm.Click += (_, _) => { if (Plan is not null) DialogResult = true; };
        footer.Children.Add(_confirm);
        footer.Children.Add(cancel);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        ScrollViewer.SetHorizontalScrollBarVisibility(_preview, ScrollBarVisibility.Auto);
        root.Children.Add(_preview);
        Content = root;

        browse.Click += async (_, _) =>
        {
            if (ProjectFolderDialog.PickFolder(this, "选择当前项目内的文件夹") is not { } folder) return;
            _destination.Text = folder;
            await RefreshPlanAsync();
        };
        _keepBoth.Checked += async (_, _) => await RefreshPlanAsync();
        _keepBoth.Unchecked += async (_, _) => await RefreshPlanAsync();
        Loaded += async (_, _) => await RefreshPlanAsync();
        Closed += (_, _) => _planning?.Cancel();
    }

    public ProjectImportPlan? Plan { get; private set; }

    private async Task RefreshPlanAsync()
    {
        _planning?.Cancel();
        using var pass = new CancellationTokenSource();
        _planning = pass;
        string target = _destination.Text;
        bool keepBoth = _keepBoth.IsChecked == true;
        _confirm.IsEnabled = false;
        Plan = null;
        _summary.Text = "正在检查要添加的文件…";
        try
        {
            var plan = await Task.Run(() => ProjectImportService.Prepare(_projectRoot, target, _sources, keepBoth, pass.Token, _registeredPaths));
            if (pass.IsCancellationRequested) return;
            Plan = plan;
            _preview.ItemsSource = plan.Items.Select(Describe).Concat(_notices).ToArray();
            int files = plan.Items.Count(i => i.Action == ProjectImportAction.Copy);
            int directories = plan.Items.Count(i => i.Action == ProjectImportAction.Directory);
            int existing = plan.Items.Count(i => i.Action == ProjectImportAction.Existing);
            _summary.Text = $"复制 {files:N0} 个文件 · {directories:N0} 个文件夹 · 已在项目中 {existing:N0} 个文件 · 跳过 {plan.Items.Count - files - directories - existing + _notices.Count:N0} 项";
            _confirm.Content = files + directories > 0 ? "确认复制" : "确认";
            _confirm.IsEnabled = files + directories + existing > 0;
        }
        catch (OperationCanceledException) when (pass.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (pass.IsCancellationRequested) return;
            _summary.Text = Presentation.FailureText.Describe(ex);
            _preview.ItemsSource = null;
        }
        finally { if (ReferenceEquals(_planning, pass)) _planning = null; }
    }

    private string Describe(ProjectImportItem item) => item.Action switch
    {
        ProjectImportAction.Skip => $"跳过 · {item.Source} · {item.Reason}",
        ProjectImportAction.Existing => $"已在项目中 · {Path.GetRelativePath(_projectRoot, item.Destination)}",
        ProjectImportAction.Directory => $"文件夹 · {Path.GetRelativePath(_projectRoot, item.Destination)}",
        _ => $"复制 · {Path.GetRelativePath(_projectRoot, item.Destination)}"
    };

    public static void ShowResult(Window owner, string headline, IReadOnlyList<string> details)
    {
        var window = new Window
        {
            Title = "文件处理结果", Width = 660, Height = 390, Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var root = new DockPanel { Margin = new Thickness(18) };
        var text = new TextBlock { Text = headline, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(text, Dock.Top);
        root.Children.Add(text);
        var close = DialogActionButtons.Create("关闭", isDefault: true, isCancel: true);
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Margin = new Thickness(0, 10, 0, 0);
        close.Click += (_, _) => window.Close();
        DockPanel.SetDock(close, Dock.Bottom);
        root.Children.Add(close);
        var list = new ListBox { ItemsSource = details };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        root.Children.Add(list);
        window.Content = root;
        window.ShowDialog();
    }
}
