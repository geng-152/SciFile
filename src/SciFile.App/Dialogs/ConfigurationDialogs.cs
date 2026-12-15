using SciFile.App.Controls;
using SciFile.App.Presentation;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SciFile.Core.Domain;
using SciFile.Core.Scanning;
using SciFile.Core.Services;

namespace SciFile.App.Dialogs;

/// <summary>
/// 扫描目录与忽略规则管理窗口。
/// </summary>
public sealed class ScanAndIgnoreRulesWindow : Window
{
    private readonly FileLifecycleService _lifecycle;
    private readonly DirectoryScanner? _scanner;
    private readonly string? _projectRoot;
    private readonly ObservableCollection<ScanRootEntry> _roots = new();
    private readonly ObservableCollection<IgnoreRuleEntry> _rules = new();
    private readonly ListBox _rootsList;
    private readonly ListBox _rulesList;
    private readonly TextBox _newPatternBox;
    private bool _isBusy;

    public bool Changed { get; private set; }

    private string PathLabel(string path) => ProjectPathDisplay.Format(path, _projectRoot);
    private string RuleLabel(IgnoreRuleEntry rule) =>
        rule.RuleType == "exact_path" ? PathLabel(rule.RuleKey) : rule.RuleKey;

    public ScanAndIgnoreRulesWindow(FileLifecycleService lifecycle, DirectoryScanner? scanner = null, bool projectScoped = false,
        string? projectRoot = null)
    {
        _lifecycle = lifecycle;
        _scanner = scanner;
        _projectRoot = projectRoot;
        Title = "监测目录与忽略规则";
        Width = 680;
        Height = 540;
        MinWidth = 540;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.2, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var rootsHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var toggleSubBtn = new Button { Content = "切换包含子目录", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(6, 0, 0, 0) };
        var removeRootOnlyBtn = new Button { Content = "仅移除监测", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(6, 0, 0, 0), ToolTip = "移除监测目录但保留已建档记录" };
        var removeRootAndFilesBtn = new Button { Content = "移除并清记录...", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(6, 0, 0, 0), ToolTip = "移除监测目录并删除软件中该目录下的记录（保留磁盘原文件）" };
        DockPanel.SetDock(removeRootAndFilesBtn, Dock.Right);
        DockPanel.SetDock(removeRootOnlyBtn, Dock.Right);
        DockPanel.SetDock(toggleSubBtn, Dock.Right);
        rootsHeader.Children.Add(removeRootAndFilesBtn);
        rootsHeader.Children.Add(removeRootOnlyBtn);
        rootsHeader.Children.Add(toggleSubBtn);
        rootsHeader.Children.Add(new TextBlock { Text = "已纳入监测目录", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetRow(rootsHeader, 0);
        root.Children.Add(rootsHeader);

        _rootsList = new ListBox { ItemsSource = _roots, Margin = new Thickness(0, 0, 0, 10) };
        _rootsList.ItemTemplate = CreateRootTemplate();
        Grid.SetRow(_rootsList, 1);
        root.Children.Add(_rootsList);
        if (projectScoped)
        {
            // 单文件夹项目：扫描范围由项目文件夹决定，这里只允许调整忽略规则。
            Title = "忽略规则";
            rootsHeader.Visibility = Visibility.Collapsed;
            _rootsList.Visibility = Visibility.Collapsed;
            root.RowDefinitions[0].Height = new GridLength(0);
            root.RowDefinitions[1].Height = new GridLength(0);
        }

        var rulesHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var toggleRuleBtn = new Button { Content = "启用 / 停用", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(6, 0, 0, 0) };
        var deleteRuleBtn = new Button { Content = "删除选中规则", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(6, 0, 0, 0) };
        DockPanel.SetDock(deleteRuleBtn, Dock.Right);
        DockPanel.SetDock(toggleRuleBtn, Dock.Right);
        rulesHeader.Children.Add(deleteRuleBtn);
        rulesHeader.Children.Add(toggleRuleBtn);
        rulesHeader.Children.Add(new TextBlock { Text = "忽略规则", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetRow(rulesHeader, 2);
        root.Children.Add(rulesHeader);

        _rulesList = new ListBox { ItemsSource = _rules, Margin = new Thickness(0, 0, 0, 8) };
        _rulesList.ItemTemplate = CreateRuleTemplate();
        Grid.SetRow(_rulesList, 3);
        root.Children.Add(_rulesList);

        var bottomBar = new DockPanel();
        Button closeBtn = DialogActionButtons.Create("完成", isCancel: true);
        var addRuleBtn = new Button { Content = "+ 添加忽略规则", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0) };
        _newPatternBox = new TextBox { Padding = new Thickness(6, 4, 6, 4), ToolTip = "星号代表任意文字。输入 *.bak 可忽略所有以 .bak 结尾的文件。" };
        DockPanel.SetDock(closeBtn, Dock.Right);
        DockPanel.SetDock(addRuleBtn, Dock.Right);
        bottomBar.Children.Add(closeBtn);
        bottomBar.Children.Add(addRuleBtn);
        bottomBar.Children.Add(_newPatternBox);
        Grid.SetRow(bottomBar, 4);
        root.Children.Add(bottomBar);

        toggleSubBtn.Click += async (_, _) =>
        {
            if (_isBusy)
            {
                return;
            }
            if (_rootsList.SelectedItem is not ScanRootEntry r || r.EntryType != "dir")
            {
                AppDialog.Show(this, "请先在“已纳入监测目录”列表中选中一个文件夹。", "切换包含子目录", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _isBusy = true;
            string originalTitle = Title;
            try
            {
                bool targetIncludeSubdirs = !r.IncludeSubdirs;
                if (!targetIncludeSubdirs)
                {
                    ScanRootRemovalPreview? preview = await _lifecycle.PreviewSubdirCleanupAsync(r.Id);
                    bool alsoCleanSubdirs = false;
                    if (preview is { ManagedFileCount: > 0 })
                    {
                        string coveredNote = preview.CoveredByOtherRootsCount > 0
                            ? $"\n其他监测目录下的 {preview.CoveredByOtherRootsCount:N0} 条记录将保留。"
                            : string.Empty;
                        MessageBoxResult choice = AppDialog.Show(
                            this,
                            $"监测范围将改为仅当前层。\n{PathLabel(r.RootPath)}\n\n" +
                            $"可清理 {preview.ManagedFileCount:N0} 条子目录记录。" +
                            $"其中 {preview.FilesWithUserDataCount:N0} 条含整理信息，涉及 {preview.LinkCount:N0} 条关联。{coveredNote}\n\n" +
                            "选择「是」会清理这些记录，磁盘原文件保留。\n" +
                            "选择「否」只更改监测范围。",
                            "切换为仅包含当前层",
                            MessageBoxButton.YesNoCancel,
                            MessageBoxImage.Question,
                            MessageBoxResult.Yes);

                        if (choice == MessageBoxResult.Cancel)
                        {
                            return;
                        }
                        alsoCleanSubdirs = choice == MessageBoxResult.Yes;
                    }

                    await _lifecycle.SetScanRootIncludeSubdirsAsync(r.Id, false);
                    Changed = true;
                    if (alsoCleanSubdirs && preview is not null)
                    {
                        IsEnabled = false;
                        try
                        {
                            var progress = new Progress<int>(deleted =>
                                Title = $"正在清理 · {deleted:N0} / {preview.ManagedFileCount:N0} 条");
                            ScanRootRemovalResult res = await _lifecycle.CleanupSubdirRecordsAsync(r.Id, progress);
                            Title = originalTitle;
                            AppDialog.Show(this, $"已清理 {res.DeletedRecordCount:N0} 条子目录记录。磁盘原文件已保留。",
                                "清理完成", MessageBoxButton.OK, MessageBoxImage.Information);
                        }
                        finally
                        {
                            Title = originalTitle;
                            IsEnabled = true;
                        }
                    }
                    else if (preview is { ManagedFileCount: 0, CoveredByOtherRootsCount: > 0 })
                    {
                        await ReloadAsync(keepRootId: r.Id);
                        AppDialog.Show(
                            this,
                            $"已将“{PathLabel(r.RootPath)}”切换为[仅当前层]。\n\n" +
                            $"其他监测目录下的 {preview.CoveredByOtherRootsCount:N0} 条记录已保留。",
                            "已更新监测范围",
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                        return;
                    }

                    await ReloadAsync(keepRootId: r.Id);
                }
                else
                {
                    await _lifecycle.SetScanRootIncludeSubdirsAsync(r.Id, true);
                    Changed = true;
                    await ReloadAsync(keepRootId: r.Id);

                    if (_scanner is not null &&
                        AppDialog.Show(this, $"已将“{PathLabel(r.RootPath)}”切换为[含子目录]，是否立即扫描子目录中的文件？",
                            "立即重扫子目录", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) == MessageBoxResult.Yes)
                    {
                        if (!Directory.Exists(PathNormalizer.ToLongPath(r.RootPath)))
                        {
                            AppDialog.Show(this, $"磁盘上未找到目录“{PathLabel(r.RootPath)}”，无法扫描子目录。",
                                "目录不可访问", MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }

                        IsEnabled = false;
                        try
                        {
                            var scanProg = new Progress<ScanProgressReport>(p =>
                                Title = $"扫描子目录 · 已扫 {p.ScannedFiles:N0} 项 · 新增 {p.AddedCount}");
                            RefreshSummary summary = await _scanner.RefreshDirectoryAsync(
                                r.RootPath,
                                includeSubdirectories: true,
                                highPriority: true,
                                progress: scanProg);
                            Title = originalTitle;
                            await ReloadAsync(keepRootId: r.Id);

                            var details = new List<string>
                            {
                                $"新增 {summary.AddedCount:N0} 条",
                                $"更新 {summary.UpdatedCount:N0} 条"
                            };
                            if (summary.MissingCount > 0) details.Add($"未找到 {summary.MissingCount:N0} 个文件");
                            if (summary.SkippedTrashedCount > 0) details.Add($"跳过回收站 {summary.SkippedTrashedCount:N0} 条");
                            if (summary.ReadFailedCount > 0) details.Add($"读取失败 {summary.ReadFailedCount:N0} 条");
                            if (summary.SkippedReparseCount > 0) details.Add($"已跳过指向其他位置的链接 {summary.SkippedReparseCount:N0} 条");
                            if (summary.IgnoredCleanedCount > 0) details.Add($"按忽略规则移除空白记录 {summary.IgnoredCleanedCount:N0} 条");
                            if (summary.IgnoredKeptCount > 0) details.Add($"有整理信息，已保留 {summary.IgnoredKeptCount:N0} 条");
                            string completeSuffix = summary.EnumerationCompleted ? string.Empty : "\n注意：部分子文件夹无法读取，请检查访问权限。";
                            AppDialog.Show(
                                this,
                                $"已完成“{PathLabel(r.RootPath)}”的子目录扫描：{string.Join("，", details)}。{completeSuffix}",
                                "子目录扫描完成",
                                MessageBoxButton.OK,
                                MessageBoxImage.Information);
                        }
                        finally
                        {
                            Title = originalTitle;
                            IsEnabled = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppDialog.Show(this, $"切换包含子目录或同步记录失败：\n{FailureText.Describe(ex)}", "操作失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                Title = originalTitle;
                IsEnabled = true;
                _isBusy = false;
            }
        };

        removeRootOnlyBtn.Click += async (_, _) =>
        {
            if (_isBusy)
            {
                return;
            }
            if (_rootsList.SelectedItem is not ScanRootEntry r)
            {
                AppDialog.Show(this, "请先在“已纳入监测目录”列表中选中要移除的目录。", "仅移除监测", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _isBusy = true;
            try
            {
                await _lifecycle.RemoveScanRootAsync(r.Id, removeManagedRecords: false);
                Changed = true;
                await ReloadAsync();
            }
            catch (Exception ex)
            {
                AppDialog.Show(this, $"移除监测失败：\n{FailureText.Describe(ex)}", "操作失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _isBusy = false;
            }
        };

        removeRootAndFilesBtn.Click += async (_, _) =>
        {
            if (_isBusy)
            {
                return;
            }
            if (_rootsList.SelectedItem is not ScanRootEntry r)
            {
                AppDialog.Show(this, "请先在“已纳入监测目录”列表中选中要移除的目录。", "移除并清记录", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _isBusy = true;
            string originalTitle = Title;
            try
            {
                ScanRootRemovalPreview? preview = await _lifecycle.PreviewScanRootRemovalAsync(r.Id);
                if (preview is null)
                {
                    return;
                }

                string scopeText = preview.IncludeSubdirs ? " · 含子目录" : " · 仅当前层";
                string msg = preview.ManagedFileCount == 0
                    ? $"目录：{PathLabel(preview.RootPath)}{scopeText}\n该范围内暂无可清理的独立记录，确认移除该监测目录？"
                    : $"目录：{PathLabel(preview.RootPath)}{scopeText}\n\n" +
                      $"将删除 {preview.ManagedFileCount:N0} 条记录，其中 {preview.FilesWithUserDataCount:N0} 条含整理信息。将断开 {preview.LinkCount:N0} 条关联。\n\n" +
                      "磁盘原文件将保留。";

                if (AppDialog.Show(this, msg, "移除监测并清理软件记录", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    return;
                }

                IsEnabled = false;
                var progress = new Progress<int>(deleted =>
                    Title = $"正在清理 · {deleted:N0} / {preview.ManagedFileCount:N0} 条");
                ScanRootRemovalResult res = await _lifecycle.RemoveScanRootAsync(r.Id, removeManagedRecords: true, progress: progress);
                Changed = true;
                await ReloadAsync();
                Title = originalTitle;
                AppDialog.Show(this, $"已移除监测目录并清理 {res.DeletedRecordCount:N0} 条记录。磁盘原文件已保留。",
                    "清理完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                AppDialog.Show(this, $"移除并清理记录失败：\n{FailureText.Describe(ex)}", "操作失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                Title = originalTitle;
                IsEnabled = true;
                _isBusy = false;
            }
        };

        toggleRuleBtn.Click += async (_, _) =>
        {
            if (_rulesList.SelectedItem is IgnoreRuleEntry rule)
            {
                await _lifecycle.SetIgnoreRuleEnabledAsync(rule.Id, !rule.IsEnabled);
                Changed = true;
                await ReloadAsync(keepRuleId: rule.Id);
            }
        };

        deleteRuleBtn.Click += async (_, _) =>
        {
            if (_rulesList.SelectedItem is not IgnoreRuleEntry rule)
            {
                return;
            }

            if (AppDialog.Show(this,
                $"删除规则「{RuleLabel(rule)}」？\n匹配的文件将在后续扫描中重新检查。",
                "删除忽略规则", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                return;
            }

            await _lifecycle.DeleteIgnoreRuleAsync(rule.Id);
            Changed = true;
            await ReloadAsync();
        };

        addRuleBtn.Click += async (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_newPatternBox.Text))
            {
                await _lifecycle.AddIgnorePatternAsync(_newPatternBox.Text, "用户自定义规则");
                _newPatternBox.Clear();
                Changed = true;
                await ReloadAsync();
            }
        };

        Content = root;
        Loaded += async (_, _) => await ReloadAsync();
    }

    private async Task ReloadAsync(long? keepRootId = null, long? keepRuleId = null)
    {
        long? targetRootId = keepRootId ?? (_rootsList.SelectedItem as ScanRootEntry)?.Id;
        long? targetRuleId = keepRuleId ?? (_rulesList.SelectedItem as IgnoreRuleEntry)?.Id;

        IReadOnlyList<ScanRootEntry> roots = await _lifecycle.GetScanRootsAsync();
        _roots.Clear();
        foreach (ScanRootEntry r in roots.Where(x => x.EntryType == "dir"))
        {
            _roots.Add(r);
        }
        if (targetRootId is long rid && _roots.FirstOrDefault(x => x.Id == rid) is ScanRootEntry matchedRoot)
        {
            _rootsList.SelectedItem = matchedRoot;
            _rootsList.ScrollIntoView(matchedRoot);
        }

        IReadOnlyList<IgnoreRuleEntry> rules = await _lifecycle.GetIgnoreRulesAsync();
        _rules.Clear();
        foreach (IgnoreRuleEntry rule in rules)
        {
            _rules.Add(rule);
        }
        if (targetRuleId is long ruleId && _rules.FirstOrDefault(x => x.Id == ruleId) is IgnoreRuleEntry matchedRule)
        {
            _rulesList.SelectedItem = matchedRule;
            _rulesList.ScrollIntoView(matchedRule);
        }
    }

    private DataTemplate CreateRootTemplate()
    {
        var factory = new FrameworkElementFactory(typeof(TextBlock));
        factory.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding
        {
            Converter = new SimpleFuncConverter<ScanRootEntry>(r => $"{PathLabel(r.RootPath)} · {(r.IncludeSubdirs ? "含子目录" : "仅当前层")}")
        });
        return new DataTemplate { VisualTree = factory };
    }

    private DataTemplate CreateRuleTemplate()
    {
        var factory = new FrameworkElementFactory(typeof(TextBlock));
        factory.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding
        {
            Converter = new SimpleFuncConverter<IgnoreRuleEntry>(r =>
                $"{RuleLabel(r)} · {(r.IsEnabled ? "已启用" : "已停用")}" + (string.IsNullOrEmpty(r.Note) ? "" : $" — {r.Note}"))
        });
        return new DataTemplate { VisualTree = factory };
    }
}

/// <summary>
/// 用户外部应用配置窗口：为不同文件扩展名配置多个外部程序。
/// </summary>
public sealed class ExternalAppsWindow : Window
{
    private readonly ObservableCollection<ExternalAppConfig> _apps;
    private readonly ListBox _list;

    public IReadOnlyList<ExternalAppConfig> Apps => _apps.ToList();

    public ExternalAppsWindow(IEnumerable<ExternalAppConfig> currentApps)
    {
        _apps = new ObservableCollection<ExternalAppConfig>(currentApps);
        Title = "配置外部应用";
        Width = 760;
        MinWidth = 680;
        Height = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new DockPanel { Margin = new Thickness(14) };

        var footer = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        Button saveBtn = DialogActionButtons.Create("保存", isDefault: true);
        Button cancelBtn = DialogActionButtons.Create("取消", isCancel: true);
        saveBtn.Click += (_, _) => { DialogResult = true; Close(); };
        footer.Children.Add(saveBtn);
        footer.Children.Add(cancelBtn);
        root.Children.Add(footer);

        var addPanel = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(addPanel, Dock.Top);
        addPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        addPanel.RowDefinitions.Add(new RowDefinition());
        addPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        addPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        addPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        addPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (var (label, column) in new[] { ("应用名称", 0), ("程序路径", 1), ("扩展名", 2) })
        {
            var title = new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 5) };
            Grid.SetColumn(title, column); addPanel.Children.Add(title);
        }
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6) };
        error.SetResourceReference(TextBlock.ForegroundProperty, "App.Button.Foreground");
        DockPanel.SetDock(error, Dock.Top);
        var nameBox = new TextBox { Padding = new Thickness(5, 3, 5, 3), ToolTip = "如 Origin 或 VS Code" };
        var exeBox = new TextBox { Padding = new Thickness(5, 3, 5, 3), Margin = new Thickness(6, 0, 6, 0), ToolTip = "可执行文件的完整路径" };
        var extBox = new TextBox { Text = "*", Padding = new Thickness(5, 3, 5, 3), ToolTip = "用逗号分隔扩展名，如 .csv,.txt。* 匹配所有文件" };
        var browseBtn = new Button { Content = "浏览…", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(6, 0, 0, 0) };
        var addBtn = new Button { Content = "+ 添加", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(6, 6, 0, 0) };
        var delBtn = new Button { Content = "删除选中", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 6, 0, 0) };

        Grid.SetRow(nameBox, 1); Grid.SetColumn(nameBox, 0);
        Grid.SetRow(exeBox, 1); Grid.SetColumn(exeBox, 1);
        Grid.SetRow(extBox, 1); Grid.SetColumn(extBox, 2);
        Grid.SetRow(browseBtn, 1); Grid.SetColumn(browseBtn, 3);
        Grid.SetRow(delBtn, 2); Grid.SetColumn(delBtn, 0);
        Grid.SetRow(addBtn, 2); Grid.SetColumn(addBtn, 3);

        addPanel.Children.Add(nameBox);
        addPanel.Children.Add(exeBox);
        addPanel.Children.Add(extBox);
        addPanel.Children.Add(browseBtn);
        addPanel.Children.Add(delBtn);
        addPanel.Children.Add(addBtn);
        root.Children.Add(addPanel);
        root.Children.Add(error);
        var empty = new TextBlock { Text = "暂无外部应用", Margin = new Thickness(8) };
        DockPanel.SetDock(empty, Dock.Top); root.Children.Add(empty);
        void UpdateEmpty() => empty.Visibility = _apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _apps.CollectionChanged += (_, _) => UpdateEmpty(); UpdateEmpty();

        browseBtn.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog { Filter = "可执行程序|*.exe;*.bat;*.cmd|所有文件|*.*", Title = "选择外部应用程序" };
            if (dlg.ShowDialog(this) == true)
            {
                exeBox.Text = dlg.FileName;
                if (string.IsNullOrWhiteSpace(nameBox.Text))
                {
                    nameBox.Text = Path.GetFileNameWithoutExtension(dlg.FileName);
                }
            }
        };

        addBtn.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text) || string.IsNullOrWhiteSpace(exeBox.Text))
            {
                error.Text = "请填写应用名称和程序路径。"; return;
            }
            if (!Path.IsPathFullyQualified(exeBox.Text.Trim()) || !File.Exists(exeBox.Text.Trim()))
            {
                error.Text = "程序路径须为已存在的完整文件路径。"; return;
            }
            error.Text = string.Empty;
            string exts = string.IsNullOrWhiteSpace(extBox.Text) ? "*" : extBox.Text.Trim();
            _apps.Add(new ExternalAppConfig(nameBox.Text.Trim(), exeBox.Text.Trim(), "\"{path}\"", exts));
            nameBox.Clear();
            exeBox.Clear();
            extBox.Text = "*";
        };

        _list = new ListBox { ItemsSource = _apps };
        _list.ItemTemplate = new DataTemplate
        {
            VisualTree = CreateAppTemplateFactory()
        };
        delBtn.Click += (_, _) =>
        {
            if (_list.SelectedItem is ExternalAppConfig selected)
            {
                _apps.Remove(selected);
            }
        };

        root.Children.Add(_list);
        Content = root;
    }

    private static FrameworkElementFactory CreateAppTemplateFactory()
    {
        var f = new FrameworkElementFactory(typeof(TextBlock));
        f.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding
        {
            Converter = new SimpleFuncConverter<ExternalAppConfig>(a => $"{a.Name} [{a.Extensions}] — {a.ExecutablePath}")
        });
        return f;
    }
}

/// <summary>
/// 表格视图自定义字段列显示配置窗口。
/// </summary>
public sealed class TableColumnsWindow : Window
{
    private readonly List<(long FieldId, CheckBox Box)> _checks = new();
    private readonly CheckBox _sizeBox = null!;
    private readonly CheckBox _statusBox = null!;
    private readonly CheckBox _summaryBox = null!;
    private readonly CheckBox _createdTimeBox = null!;
    private readonly CheckBox _modifiedTimeBox = null!;

    public IReadOnlyList<long> SelectedFieldIds { get; private set; } = Array.Empty<long>();
    public ViewModels.TableColumnOptions SelectedOptions { get; private set; } = new();

    public TableColumnsWindow(
        IReadOnlyList<FieldDefinitionDto> allFields,
        IReadOnlyCollection<long> currentColumnIds,
        ViewModels.TableColumnOptions currentOptions)
    {
        Title = "选择要显示的列";
        Width = 420;
        Height = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new DockPanel { Margin = new Thickness(14) };
        var footer = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        Button okBtn = DialogActionButtons.Create("确定", isDefault: true);
        Button cancelBtn = DialogActionButtons.Create("取消", isCancel: true);
        okBtn.Click += (_, _) =>
        {
            SelectedFieldIds = _checks.Where(c => c.Box.IsChecked == true).Select(c => c.FieldId).ToArray();
            SelectedOptions = new ViewModels.TableColumnOptions(
                ShowSize: _sizeBox.IsChecked == true,
                ShowStatus: _statusBox.IsChecked == true,
                ShowSummary: _summaryBox.IsChecked == true,
                ShowCreatedTime: _createdTimeBox.IsChecked == true,
                ShowModifiedTime: _modifiedTimeBox.IsChecked == true);
            DialogResult = true;
            Close();
        };
        footer.Children.Add(okBtn);
        footer.Children.Add(cancelBtn);
        root.Children.Add(footer);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = "固定列",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        });

        _sizeBox = CreateOption("大小 / 记录编号", currentOptions.ShowSize);
        _statusBox = CreateOption("状态", currentOptions.ShowStatus);
        _summaryBox = CreateOption("笔记", currentOptions.ShowSummary);
        _createdTimeBox = CreateOption("添加时间", currentOptions.ShowCreatedTime);
        _modifiedTimeBox = CreateOption("修改时间", currentOptions.ShowModifiedTime);
        stack.Children.Add(_sizeBox);
        stack.Children.Add(_statusBox);
        stack.Children.Add(_summaryBox);
        stack.Children.Add(_createdTimeBox);
        stack.Children.Add(_modifiedTimeBox);

        stack.Children.Add(new Separator { Margin = new Thickness(0, 10, 0, 10) });
        stack.Children.Add(new TextBlock
        {
            Text = "属性列",
            ToolTip = "按这里的顺序显示在名称和类型之后",
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        });

        if (allFields.Count == 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "暂无自定义属性",
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap
            });
        }
        else
        {
            foreach (FieldDefinitionDto f in allFields)
            {
                var cb = new CheckBox
                {
                    Content = $"{f.Name} · {FieldDataTypeHelper.ToDisplayLabel(f.DataType)}",
                    IsChecked = currentColumnIds.Contains(f.Id),
                    Margin = new Thickness(0, 0, 0, 6)
                };
                _checks.Add((f.Id, cb));
                stack.Children.Add(cb);
            }
        }

        scroll.Content = stack;
        root.Children.Add(scroll);
        Content = root;
    }

    private static CheckBox CreateOption(string label, bool value) => new()
    {
        Content = label,
        IsChecked = value,
        Margin = new Thickness(0, 0, 0, 6)
    };
}

internal sealed class SimpleFuncConverter<T>(Func<T, string> map) : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        => value is T typed ? map(typed) : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}
