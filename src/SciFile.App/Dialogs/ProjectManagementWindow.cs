using SciFile.App.Controls;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SciFile.App.Presentation;
using SciFile.Core.Projects;

namespace SciFile.App.Dialogs;

internal sealed class ProjectManagementWindow : Window
{
    private sealed record Row(ProjectRecord Project, bool LocationAvailable, bool IsCurrent)
    {
        public string Label => IsCurrent ? $"{Project.Name} · 当前打开" : Project.Name;
        public DateTimeOffset LastOpened => DateTimeOffset.TryParse(Project.LastOpenedUtc,
            CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset parsed) ? parsed : DateTimeOffset.MinValue;
    }

    private readonly App _app = (App)Application.Current;
    private readonly RadioButton _activeTab = new() { Content = "使用中", IsChecked = true, Margin = new Thickness(0, 0, 16, 0) };
    private readonly RadioButton _archivedTab = new() { Content = "已归档" };
    private readonly ListBox _list = new() { DisplayMemberPath = nameof(Row.Label) };
    private readonly TextBlock _empty = new() { Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap, IsHitTestVisible = false };
    private readonly TextBlock _name = new() { FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
    private TextBox? _path;
    private readonly TextBlock _lastOpened = new();
    private readonly Button _primary = DialogActionButtons.Create("打开项目");
    private readonly Button _more = DialogActionButtons.Create("更多 ▾");
    private readonly Button _create = DialogActionButtons.Create("新建项目…");
    private readonly Button _openFolder = DialogActionButtons.Create("打开已有项目…");
    private readonly TextBlock _feedback = new() { Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _details = new();
    private ContextMenu? _moreMenu;
    private Row[] _rows = [];
    private bool _working;

    public ProjectManagementWindow()
    {
        Title = "项目管理";
        Width = 880;
        Height = 487;
        MinWidth = 630;
        MinHeight = 365;
        WindowStartupLocation = Application.Current.MainWindow is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Owner = Application.Current.MainWindow;
        ShowInTaskbar = false;

        AutomationProperties.SetName(_list, "项目列表");
        AutomationProperties.SetLiveSetting(_feedback, AutomationLiveSetting.Polite);

        var root = new DockPanel { Margin = new Thickness(18) };
        var toolbar = new ActionButtonPanel { Margin = new Thickness(0, 0, 0, 14) };
        toolbar.Children.Add(_create);
        toolbar.Children.Add(_openFolder);
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);

        Button close = DialogActionButtons.Create("关闭", isCancel: true);
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Margin = new Thickness(0, 12, 0, 0);
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Bottom);
        root.Children.Add(close);

        var center = new Grid();
        center.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MinWidth = 180 });
        center.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star), MinWidth = 290 });
        var browse = new DockPanel { Margin = new Thickness(0, 0, 14, 0) };
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        tabs.Children.Add(_activeTab);
        tabs.Children.Add(_archivedTab);
        DockPanel.SetDock(tabs, Dock.Top);
        browse.Children.Add(tabs);
        var listPanel = new Grid();
        listPanel.Children.Add(_list);
        listPanel.Children.Add(_empty);
        browse.Children.Add(listPanel);
        center.Children.Add(browse);

        var panel = new DockPanel { Margin = new Thickness(16, 12, 16, 12) };
        var actions = new ActionButtonPanel { Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(_primary);
        actions.Children.Add(_more);
        DockPanel.SetDock(actions, Dock.Bottom);
        panel.Children.Add(actions);
        DockPanel.SetDock(_feedback, Dock.Bottom);
        panel.Children.Add(_feedback);
        _details.Children.Add(_name);
        _details.Children.Add(_status);
        panel.Children.Add(new ScrollViewer { Content = _details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var border = new Border { Child = panel, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
        border.SetResourceReference(Border.BorderBrushProperty, "App.Card.Border");
        border.SetResourceReference(Border.BackgroundProperty, "App.Card.Background");
        Grid.SetColumn(border, 1);
        center.Children.Add(border);
        root.Children.Add(center);
        Content = root;

        _create.Click += async (_, _) => await RunAsync(async () =>
        {
            if (await _app.TryCreateProjectFromWelcomeAsync(this) && IsVisible) Close();
        });
        _openFolder.Click += async (_, _) => await RunAsync(async () =>
        {
            if (await _app.TryOpenProjectFolderFromWelcomeAsync(this) && IsVisible) Close();
        });
        _activeTab.Checked += (_, _) => RenderRows();
        _archivedTab.Checked += (_, _) => RenderRows();
        _list.SelectionChanged += (_, _) => ShowDetails();
        _list.MouseDoubleClick += async (_, e) =>
        {
            if (ItemsControl.ContainerFromElement(_list, e.OriginalSource as DependencyObject) is ListBoxItem)
                await RunPrimaryAsync();
        };
        _list.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter || Selected is null) return;
            e.Handled = true;
            await RunPrimaryAsync();
        };
        _primary.Click += async (_, _) => await RunPrimaryAsync();
        _more.Click += (_, _) => OpenMoreMenu();
        LocationChanged += (_, _) => CloseMoreMenu();
        SizeChanged += (_, _) => CloseMoreMenu();
        Closed += (_, _) => CloseMoreMenu();

        Loaded += async (_, _) =>
        {
            if (_app.CurrentProject?.IsArchived == true) _archivedTab.IsChecked = true;
            await RunAsync(() => ReloadAsync(_app.CurrentProject?.Id), requireIdle: false);
        };
        ShowDetails();
    }

    private Row? Selected => _list.SelectedItem as Row;

    private async Task RunAsync(Func<Task> action, bool requireIdle = true)
    {
        if (_working) return;
        CloseMoreMenu();
        _feedback.Text = string.Empty;
        if (requireIdle && _app.IsProjectBusyNow)
        {
            _feedback.Text = "当前项目正在处理任务，请稍后再试。";
            return;
        }

        _working = true;
        UpdateActions();
        try { await action(); }
        catch (Exception ex)
        {
            if (IsVisible) _feedback.Text = FailureText.Describe(ex);
        }
        finally
        {
            _working = false;
            if (IsVisible) UpdateActions();
        }
    }

    private async Task ReloadAsync(string? selectedId = null)
    {
        ProjectRecord[] projects = _app.Catalog?.Projects.ToArray() ?? [];
        string? currentId = _app.CurrentProject?.Id;
        Row[] rows = projects.Length == 0 ? [] : await Task.Run(() => projects.Select(project =>
            new Row(project, Directory.Exists(project.RootPath), project.Id == currentId)).ToArray());
        if (!IsVisible) return;
        _rows = rows;
        RenderRows(selectedId);
    }

    private void RenderRows(string? selectedId = null)
    {
        string? id = selectedId ?? Selected?.Project.Id;
        bool archived = _archivedTab.IsChecked == true;
        Row[] rows = _rows.Length == 0 ? [] : _rows.Where(row => row.Project.IsArchived == archived)
            .OrderByDescending(row => row.LastOpened)
            .ThenBy(row => row.Project.Name, StringComparer.CurrentCulture)
            .ToArray();
        _list.ItemsSource = rows;
        _list.SelectedItem = rows.FirstOrDefault(row => row.Project.Id == id) ?? rows.FirstOrDefault();
        if (Selected is { } selected) _list.ScrollIntoView(selected);
        _empty.Text = archived ? "还没有已归档的项目。" : "还没有使用中的项目。可以新建项目或打开已有项目。";
        _empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowDetails();
    }

    private void ShowDetails()
    {
        CloseMoreMenu();
        Row? row = Selected;
        _details.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        if (row is not null)
        {
            // 空清单不需要加载文本编辑器。首次选中项目时再创建可复制的路径框。
            if (_path is null)
            {
                _path = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
                AutomationProperties.SetName(_path, "项目文件夹路径");
                _details.Children.Add(DetailLabel("项目文件夹"));
                _details.Children.Add(_path);
                _details.Children.Add(DetailLabel("上次打开"));
                _details.Children.Add(_lastOpened);
            }
            _name.Text = row.Project.Name;
            string status = ProjectPresentationRules.StatusLabel(row.Project, row.LocationAvailable);
            _status.Text = row.IsCurrent ? $"{status} · 当前打开" : status;
            _path.Text = row.Project.RootPath;
            _lastOpened.Text = ProjectPresentationRules.LastOpenedLabel(row.Project, TimeZoneInfo.Local);
        }

        _feedback.Text = string.Empty;
        UpdateActions();
    }

    private void UpdateActions()
    {
        Row? row = Selected;
        _list.IsEnabled = _activeTab.IsEnabled = _archivedTab.IsEnabled =
            _create.IsEnabled = _openFolder.IsEnabled = !_working;
        _primary.Visibility = _more.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        _primary.IsEnabled = _more.IsEnabled = !_working && row is not null;
        if (row is not null)
            _primary.Content = ProjectPresentationRules.PrimaryActionLabel(row.Project, row.LocationAvailable, row.IsCurrent);
    }

    private Task RunPrimaryAsync()
    {
        if (Selected is not { } row) return Task.CompletedTask;
        if (row.IsCurrent && row.LocationAvailable)
        {
            if (!_working) Close();
            return Task.CompletedTask;
        }

        return RunAsync(() => row.LocationAvailable
            ? _app.OpenProjectFromManagerAsync(row.Project, this)
            : RelocateAsync(row), requireIdle: !row.LocationAvailable);
    }

    private void OpenMoreMenu()
    {
        if (_working || Selected is not { } row) return;
        _moreMenu ??= new ContextMenu { Placement = PlacementMode.Top, MinWidth = 158, PlacementTarget = _more };
        _moreMenu.Items.Clear();
        void Add(string title, Func<Task> action, bool enabled = true, bool requireIdle = true)
        {
            var item = new MenuItem
            {
                Header = title,
                IsEnabled = enabled
            };
            item.Click += async (_, _) => await RunAsync(action, requireIdle);
            _moreMenu.Items.Add(item);
        }

        Add("重命名…", () => RenameAsync(row), row.LocationAvailable && !row.Project.IsArchived);
        Add(ProjectPresentationRules.ArchiveActionLabel(row.Project, row.IsCurrent), () => ToggleArchiveAsync(row));
        if (row.LocationAvailable)
            Add("重新指定项目位置…", () => RelocateAsync(row));
        Add("打开文件夹", () =>
        {
            App.OpenProjectFolderInExplorer(row.Project.RootPath);
            return Task.CompletedTask;
        }, row.LocationAvailable, requireIdle: false);
        _moreMenu.Items.Add(new Separator());
        Add("从本机列表移除…", () => RemoveAsync(row));
        _moreMenu.IsOpen = true;
    }

    private void CloseMoreMenu()
    {
        if (_moreMenu is not null) _moreMenu.IsOpen = false;
    }

    private async Task RenameAsync(Row row)
    {
        string? name = TextInputDialog.Create(this, "重命名项目", row.Project.Name,
            "修改项目显示的名称，文件夹路径保持原样。", okLabel: "保存");
        if (string.IsNullOrWhiteSpace(name) || name == row.Project.Name) return;
        await _app.RenameProjectAsync(row.Project.Id, name);
        await ReloadAsync(row.Project.Id);
    }

    private async Task ToggleArchiveAsync(Row row)
    {
        bool archive = !row.Project.IsArchived;
        string action = archive ? "归档" : "取消归档";
        string explanation = ProjectPresentationRules.ArchiveExplanation(row.Project, row.IsCurrent);
        if (AppDialog.Show(this, $"{action}「{row.Project.Name}」？\n\n{explanation}", "项目管理",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, action, "取消") != MessageBoxResult.Yes) return;
        await _app.ArchiveProjectAsync(row.Project.Id, archive, owner: this);
        if (IsVisible) await ReloadAsync();
    }

    private async Task RemoveAsync(Row row)
    {
        if (AppDialog.Show(this, ProjectPresentationRules.RemoveExplanation(row.Project) +
            (row.IsCurrent ? "\n\n会先保存并关闭当前项目，再回到欢迎窗口。" : "") + "\n\n现在从列表移除吗？",
            "从本机列表移除项目", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No, "从列表移除", "取消") != MessageBoxResult.Yes) return;
        await _app.RemoveProjectAsync(row.Project.Id);
        if (IsVisible) await ReloadAsync();
    }

    private async Task RelocateAsync(Row row)
    {
        string? folder = ProjectFolderDialog.PickFolder(this, $"找到「{row.Project.Name}」的项目文件夹");
        if (folder is null) return;
        if (!await _app.RelocateProjectAsync(this, row.Project.Id, folder)) return;
        await ReloadAsync(row.Project.Id);
        if (IsVisible) _feedback.Text = "已更新项目位置，现在可以打开了。";
    }

    private static TextBlock DetailLabel(string text) => new()
    {
        Text = text,
        Margin = new Thickness(0, 14, 0, 4),
        FontWeight = FontWeights.SemiBold
    };
}
