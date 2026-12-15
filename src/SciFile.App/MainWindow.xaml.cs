using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SciFile.App.Dialogs;
using SciFile.App.Presentation;
using SciFile.App.Services;
using SciFile.App.ViewModels;
using SciFile.Core.Domain;
using SciFile.Core.Services;

namespace SciFile.App;

public partial class MainWindow : Window
{
    private static readonly DependencyProperty DynamicFieldColumnProperty =
        DependencyProperty.RegisterAttached("DynamicFieldColumn", typeof(FieldDefinitionDto), typeof(MainWindow));

    private readonly MainViewModel _viewModel;
    private readonly Action<FileItemViewModel> _fileNavigationHandler;
    private readonly Action<IReadOnlyList<long>> _selectionRestorationHandler;
    private bool _syncingSelection;
    private sealed record CellDraft(FileItemViewModel Row, ObjectMetadataSnapshot Basis, FieldDefinitionDto? Field, string Text, string RowText);
    private CellDraft? _cellDraft;
    private Task<bool> _cellCommitTask = Task.FromResult(true);
    private DispatcherOperation? _thumbnailViewportUpdate;

    public MainWindow() : this(new MainViewModel(), null)
    {
    }

    public MainWindow(MainViewModel viewModel) : this(viewModel, null)
    {
    }

    /// <param name="startupLayout">启动或切换项目时读到的保存布局；在 <see cref="Window.Show"/> 之前套用。</param>
    public MainWindow(MainViewModel viewModel, DesktopLayout? startupLayout)
        : this(viewModel, startupLayout, new(), new(overview: true)) { }

    internal MainWindow(MainViewModel viewModel, DesktopLayout? startupLayout,
        Controls.RelationGraphCanvas main, Controls.RelationGraphCanvas sidebar)
    {
        _mainGraph = main;
        _miniGraph = sidebar;
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = _viewModel;
        InitializeRecordsViews();
        InitializeNoteEditorBridge();
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.RefreshingPanes += OnRefreshingPanes;
        _viewModel.ThumbnailViewportRefreshRequested += QueueThumbnailViewportUpdate;
        InitializeGraph();
        ApplyActiveSelection(keepMultiple: true);
        ApplyTableColumnOptions();
        UpdateTableSortHeaders();
        ApplyPaneVisibility();
        _fileNavigationHandler = item =>
        {
            if (_viewModel.IsGridView)
            {
                FileGridListBox.ScrollIntoView(item);
            }
            else
            {
                FileTableGrid.ScrollIntoView(item);
            }
        };
        _viewModel.FileNavigationRequested += _fileNavigationHandler;
        _viewModel.TableColumnsChanged += RebuildDynamicTableColumns;
        _selectionRestorationHandler = ids =>
        {
            if (ids.Count == 0) return;
            var selected = GetSelectedRows(ActiveFileView);
            _syncingSelection = true;
            try
            {
                selected?.Clear();
                var wanted = ids.ToHashSet();
                foreach (var item in _viewModel.Items.Where(i => wanted.Contains(i.ObjectId))) selected?.Add(item);
            }
            finally { _syncingSelection = false; }
            ReadActiveSelection(ActiveFileView);
        };
        _viewModel.SelectionRestorationRequested += _selectionRestorationHandler;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        AddHandler(PreviewMouseDownEvent, new MouseButtonEventHandler(OnWindowFieldEditPreviewMouseDown), true);
        // 启动路径里 ViewModel 先完成首屏准备、窗口后构造，动态属性列不会再有 TableColumnsChanged 通知，
        // 所以在套用布局之前按当前定义补建一次，保存的列宽才能落到这些列上。
        if (_viewModel.ActiveTableFields.Count > 0)
        {
            RebuildDynamicTableColumns(_viewModel.ActiveTableFields);
        }

        ApplyStartupLayout(startupLayout);
    }

    private async void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (_recordPress is not null || _blankPress is not null))
        {
            EndRecordPress();
            _blankPress = null;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && SearchSurface.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            WindowSurface.Focus();
            return;
        }
        if (TagChipsHost.IsKeyboardFocusWithin) return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        ModifierKeys modifiers = Keyboard.Modifiers;
        ShortcutAction action = default;
        bool bound = Application.Current is App app && !Keyboard.IsKeyDown(Key.RightAlt) &&
                     app.Shortcuts.TryResolve(new ShortcutGesture(key, modifiers), out action);
        // Editors only release their own modified toggle, never bare typing or IME input.
        if (bound && (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0 &&
            (action == ShortcutAction.Search && SearchSurface.IsKeyboardFocusWithin ||
             action == ShortcutAction.Filters && FilterPanel.IsKeyboardFocusWithin))
        {
            e.Handled = true;
            if (!e.IsRepeat) await RunShortcutAsync(action, e);
            return;
        }

        if (Keyboard.FocusedElement is DependencyObject focused &&
            (focused is TextBoxBase or PasswordBox || FindAncestor<TextBoxBase>(focused) is not null ||
             FindAncestor<ComboBox>(focused) is not null || FileTableGrid.CurrentCell.Column is not null && FindAncestor<DataGridCell>(focused) is { IsEditing: true })) return;

        // 属性展示行（可聚焦 Border）也属于属性编辑范围：Enter 进入编辑，Esc 取消，不能触发打开文件/清空选择。
        if (IsFieldRowFocus(Keyboard.FocusedElement as DependencyObject)) return;

        if (((GraphOpen && _mainGraph.IsKeyboardFocusWithin) || _miniGraph.IsKeyboardFocusWithin) &&
            modifiers == ModifierKeys.None &&
            key is Key.Enter or Key.Left or Key.Right or Key.Up or Key.Down or Key.Add or Key.Subtract or Key.OemPlus or Key.OemMinus) return;

        if (key == Key.Escape && modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            // 长按 Esc 退出搜索后，重复按键不能继续关闭面板或清空选区。
            if (e.IsRepeat && WindowSurface.IsKeyboardFocused) return;
            if (_viewModel.IsFieldEditActive)
            {
                await _viewModel.CancelFieldEditAsync();
                return;
            }

            if (!await TrySaveWindowAsync() || ReturnToFiles()) return;
            _viewModel.IsFilterPanelOpen = false;
            GetSelectedRows(ActiveFileView)?.Clear(); _viewModel.SelectedItems.Clear(); _viewModel.SelectedItem = null; _viewModel.NotifySelectionChanged();
        }
        else if (bound)
        {
            e.Handled = true;
            if (!e.IsRepeat) await RunShortcutAsync(action, e);
        }
    }

    private async void OnUndoSessionEditClick(object sender, RoutedEventArgs e) => await UndoSessionEditAsync();

    private async Task UndoSessionEditAsync()
    {
        if (await TrySaveWindowAsync()) await _viewModel.UndoSessionEditForUiAsync();
    }

    private void RebuildDynamicTableColumns(IReadOnlyList<FieldDefinitionDto> fields)
    {
        foreach (var view in _recordsViews) RebuildDynamicTableColumns(view.Details, fields);
        ApplyTableColumnOptions();
        UpdateTableSortHeaders();
    }

    private static void RebuildDynamicTableColumns(DataGrid grid, IReadOnlyList<FieldDefinitionDto> fields)
    {
        for (int i = grid.Columns.Count - 1; i >= 0; i--)
        {
            if (grid.Columns[i].GetValue(DynamicFieldColumnProperty) is FieldDefinitionDto)
            {
                grid.Columns.RemoveAt(i);
            }
        }

        // 名称和类型固定在前，随后按配置顺序显示属性。
        int insertIndex = Math.Min(2, grid.Columns.Count);
        foreach (FieldDefinitionDto field in fields)
        {
            var binding = new Binding($"FieldCells[{field.Id}]")
            {
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.LostFocus
            };

            DataGridColumn column = field.DataType == FieldDataType.SingleSelect
                ? new DataGridComboBoxColumn
                {
                    Header = field.Name,
                    ItemsSource = field.Choices.Select(c => c.Label).ToArray(),
                    SelectedItemBinding = binding,
                    TextBinding = binding,
                    ElementStyle = (Style)grid.FindResource("DetailsChoice"),
                    Width = new DataGridLength(120)
                }
                : new DataGridTextColumn
                {
                    Header = field.Name,
                    Binding = binding,
                    ElementStyle = (Style)grid.FindResource("DetailsValue"),
                    IsReadOnly = false,
                    Width = new DataGridLength(120)
                };

            column.SetValue(DynamicFieldColumnProperty, field);
            grid.Columns.Insert(insertIndex++, column);
        }
    }

    private async void OnListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Selector source = ActiveFileView;
        if (_syncingSelection || !ReferenceEquals(sender, e.OriginalSource) || !ReferenceEquals(sender, source))
        {
            return;
        }

        if (RecordsAt(source) is { } view && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            view.SelectionAnchor = source.SelectedItem as FileItemViewModel;
        if ((_cellDraft is not null || _viewModel.HasPendingDetailSave || _viewModel.IsFieldEditActive) &&
            !await TrySaveWindowAsync())
        {
            RestoreActiveSelectionFromViewModel();
            return;
        }

        if (ReferenceEquals(source, ActiveFileView)) ReadActiveSelection(source);
    }

    private void RestoreActiveSelectionFromViewModel()
    {
        Selector view = ActiveFileView;
        if (GetSelectedRows(view) is not IList selected)
        {
            return;
        }

        _syncingSelection = true;
        try
        {
            selected.Clear();
            FileItemViewModel? primary = _viewModel.SelectedItem;
            view.SelectedItem = primary is not null && view.Items.Contains(primary) ? primary : null;
        }
        finally
        {
            _syncingSelection = false;
        }

    }

    private Selector ActiveFileView => _viewModel.IsGridView ? FileGridListBox : FileTableGrid;

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectionContext)) QueueGraphUpdate();
        if (e.PropertyName == nameof(MainViewModel.SelectedItem)) CloseMetadataSuggestions();
        if (e.PropertyName == nameof(MainViewModel.ActiveFieldEditor) &&
            _viewModel.ActiveFieldEditor is { IsNewlyCreated: true } editor)
        {
            CloseMetadataSuggestions();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (ReferenceEquals(_viewModel.ActiveFieldEditor, editor))
                {
                    FindFieldRow(editor)?.BringIntoView();
                    FocusFirstEditorInput(editor);
                }
            }));
        }
        if (e.PropertyName is nameof(MainViewModel.SelectedItem) or nameof(MainViewModel.IsSelectedDetailReady)) SyncNoteEditorContext();
        if (e.PropertyName is nameof(MainViewModel.SortOrder) or nameof(MainViewModel.SortDescending) or nameof(MainViewModel.SortFieldId)) UpdateTableSortHeaders();
        if (e.PropertyName is nameof(MainViewModel.IsLeftPaneVisible) or nameof(MainViewModel.IsRightPaneVisible) or nameof(MainViewModel.IsReadOnly)) ApplyPaneVisibility();
        if (e.PropertyName == nameof(MainViewModel.IsFilterPanelOpen)) UpdateFilterLayout();
        if (e.PropertyName is nameof(MainViewModel.IsTrashView) or nameof(MainViewModel.HasMultipleSelection) or nameof(MainViewModel.HasSelectedReplacements) or nameof(MainViewModel.HasMultiPendingDownstreams))
            UpdateSelectionActions();
        if (e.PropertyName is nameof(MainViewModel.SelectedItem) or nameof(MainViewModel.IsGridView))
        {
            ApplyActiveSelection(keepMultiple: e.PropertyName == nameof(MainViewModel.IsGridView));
        }

        if (e.PropertyName is nameof(MainViewModel.Items) or nameof(MainViewModel.IsGridView))
        {
            QueueThumbnailViewportUpdate();
        }

        if (e.PropertyName is nameof(MainViewModel.PreviewTable)) RebuildPreviewTableColumns();
        if (e.PropertyName is nameof(MainViewModel.PreviewImage) or nameof(MainViewModel.PreviewDisplayAtNativeSize))
            UpdatePreviewImageSize(VisualTreeHelper.GetDpi(this));
    }

    /// <summary>按当前表格结构重建预览列：表头只用于显示，绑定走行索引器，避免列名中的 / , ' " 破坏属性路径。</summary>
    private void RebuildPreviewTableColumns()
    {
        PreviewTableGrid.Columns.Clear();
        if (_viewModel.PreviewTable is not { } view || view.Table is not { } table)
        {
            return;
        }

        foreach (PreviewTableColumn column in PreviewTableColumns.Build(table))
        {
            PreviewTableGrid.Columns.Add(new DataGridTextColumn
            {
                Header = column.Header,
                Binding = new Binding(column.BindingPath),
                IsReadOnly = true,
                MinWidth = 72,
                Width = DataGridLength.Auto
            });
        }
    }

    private void ApplyActiveSelection(bool keepMultiple)
    {
        if (_syncingSelection)
        {
            return;
        }

        Selector view = ActiveFileView;
        if (GetSelectedRows(view) is not IList selected)
        {
            return;
        }

        FileItemViewModel? primary = _viewModel.SelectedItem;
        HashSet<long> keepIds = keepMultiple
            ? _viewModel.SelectedItems.Select(item => item.ObjectId).ToHashSet()
            : new HashSet<long>();

        _syncingSelection = true;
        try
        {
            selected.Clear();
            view.SelectedItem = primary is not null && view.Items.Contains(primary) ? primary : null;
            if (keepIds.Count > 0)
            foreach (FileItemViewModel row in view.Items.OfType<FileItemViewModel>())
            {
                if (!ReferenceEquals(row, primary) && keepIds.Contains(row.ObjectId))
                {
                    selected.Add(row);
                }
            }
        }
        finally
        {
            _syncingSelection = false;
        }

        ReadActiveSelection(view);
        if (primary is not null)
        {
            ScrollIntoView(view, primary);
        }
    }

    private void ReadActiveSelection(Selector view)
    {
        bool previous = _syncingSelection;
        _syncingSelection = true;
        try
        {
            _viewModel.SelectedItems.Clear();
            _viewModel.SelectedItems.AddRange(GetSelectedRows(view)!.OfType<FileItemViewModel>().Where(item => item.IsDetailsRecord));
            var primary = view.SelectedItem is FileItemViewModel { IsDetailsRecord: true } item
                ? item : _viewModel.SelectedItems.FirstOrDefault();
            if (_viewModel.SelectedItem == primary) _viewModel.NotifySelectionChanged();
            else _viewModel.SelectedItem = primary;
        }
        finally
        {
            _syncingSelection = previous;
        }
    }

    private static void ScrollIntoView(Selector view, FileItemViewModel item)
    {
        switch (view)
        {
            case ListBox list:
                list.ScrollIntoView(item);
                break;
            case DataGrid grid:
                grid.ScrollIntoView(item);
                break;
        }
    }

    private async void OnBatchEditClick(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<long> targetIds = _viewModel.GetTargetSelectionIds();
        BatchEditInspection? inspection;
        IReadOnlyDictionary<long, ObjectMetadataSnapshot> bases;
        try { (inspection, bases) = await _viewModel.InspectBatchEditAsync(targetIds); }
        catch (Exception ex) { _viewModel.StatusText = FailureText.Describe(ex); return; }
        if (inspection is null)
        {
            AppDialog.Show(this, "请先选中要修改的记录。", "批量编辑", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        Dictionary<long, string?>? cfgMap = null;
        if (_viewModel.MetadataService is not null)
        {
            IReadOnlyList<FieldDefinitionDto> defs = await _viewModel.MetadataService.GetFieldDefinitionsAsync(includeDisabled: true);
            cfgMap = defs.ToDictionary(d => d.Id, d => d.FormatConfigJson);
        }

        var dlg = new BatchEditWindow(
            inspection,
            _viewModel.UnitSuggestions.ToArray(),
            _viewModel.EntityService,
            cfgMap,
            _viewModel.GetTargetSelection().Select(item => item.Name).ToArray())
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true && dlg.Result is BatchEditDialogResult res)
        {
            BatchCommitReport? report = await _viewModel.ApplyBatchEditAsync(targetIds, res.UpdateSummary, res.SummaryText, res.FieldEdits, bases);
            if (report is not null && report.FailedObjectIds.Count > 0)
            {
                AppDialog.Show(
                    this,
                    $"部分记录未能保存。\n已完成 {report.CommittedCount} / {report.TotalTargets} 条，未完成 {report.FailedObjectIds.Count} 条。\n原因：{report.ErrorMessage}",
                    "部分修改未保存",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
    }

    private async void OnManageRulesClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.LifecycleService is null)
        {
            return;
        }

        var win = new ScanAndIgnoreRulesWindow(_viewModel.LifecycleService, _viewModel.Scanner, projectScoped: true,
            projectRoot: _viewModel.CurrentProject?.RootPath) { Owner = this };
        win.ShowDialog();
        if (win.Changed)
        {
            await _viewModel.ReloadRootsAndFilesPublicAsync();
            await _viewModel.ReloadFilterOptionsAsync();
        }
    }

    private bool _flushedBeforeClose;

    private bool _closingInProgress;
    internal async Task PrepareProjectSwitchAsync()
    {
        await SavePendingProjectEditsAsync();
        await SaveDesktopLayoutAsync();
    }

    private async void OnRetrySaveClick(object sender, RoutedEventArgs e)
    {
        if (await TrySaveWindowAsync()) _viewModel.StatusText = "已保存当前修改";
    }

    private async Task<bool> TrySaveWindowAsync()
    {
        try
        {
            await SavePendingProjectEditsAsync();
            return true;
        }
        catch (Exception ex)
        {
            _viewModel.StatusText = FailureText.Describe(ex);
            return false;
        }
    }

    private async Task<bool> CommitCellDraftAsync(CellDraft draft)
    {
        _viewModel.HasCellDraft = true;
        bool ok = await _viewModel.SaveCellAsync(draft.Row, draft.Basis, draft.Field, draft.Text);
        if (ok && ReferenceEquals(_cellDraft, draft)) _cellDraft = null;
        _viewModel.HasCellDraft = _cellDraft is not null;
        _viewModel.CellSaveFailed = !ok;
        return ok;
    }

    private Task? _pendingWindowSave;
    internal Task SavePendingProjectEditsAsync() =>
        _pendingWindowSave is { IsCompleted: false } pending ? pending : _pendingWindowSave = SaveWindowEditsCoreAsync();

    private async Task SaveWindowEditsCoreAsync()
    {
        Task<bool> previous = _cellCommitTask;
        bool retry = previous.IsCompletedSuccessfully && !previous.Result;
        if (!FileTableGrid.CommitEdit(DataGridEditingUnit.Cell, true) ||
            !FileTableGrid.CommitEdit(DataGridEditingUnit.Row, true))
        {
            throw new InvalidOperationException("表格中还有未保存的输入。请改正或取消这次编辑。");
        }

        if (retry && ReferenceEquals(previous, _cellCommitTask) && _cellDraft is { } draft)
            _cellCommitTask = CommitCellDraftAsync(draft);
        if (!await _cellCommitTask || _cellDraft is not null)
            throw new InvalidOperationException($"表格修改未保存。请重试或重新编辑「{_cellDraft?.Row.Name}」的{_cellDraft?.Field?.Name ?? "笔记"}。");

        await _viewModel.CaptureNoteEditorForLeaveAsync(CancellationToken.None);
        if (!await _viewModel.TryLeaveFieldEditAsync())
        {
            var editor = _viewModel.ActiveFieldEditor;
            string failure = string.IsNullOrWhiteSpace(editor?.ValidationError)
                ? "未保存。"
                : $"输入有误：{editor.ValidationError}。";
            throw new InvalidOperationException(
                $"属性「{editor?.FieldName}」{failure}请改正或按 Esc 取消这次编辑。");
        }

        if (!await _viewModel.FlushPendingDetailSaveAsync() || _cellDraft is not null)
            throw new InvalidOperationException("当前记录未保存。输入已保留，请核对后重试。");
    }
    internal void CloseAfterProjectSwitch() { _flushedBeforeClose = true; Close(); }
    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_closingInProgress) { e.Cancel = true; return; }
        if (!_flushedBeforeClose && (_viewModel.HasPendingDetailSave || _layoutLoaded || NoteLiveEditor.IsActive ||
            Application.Current is App { MainWindow: var current } && current == this))
        {
            // 在第一次异步等待前取消本次关闭，确保保存和释放期间 Dispatcher 仍可用。
            e.Cancel = true;
            _closingInProgress = true;
            try
            {
                if (_viewModel.StorageGuard?.IsCurrent() == false)
                {
                    if (AppDialog.Show(this, "项目位置已断开或更换。关闭会丢弃未保存的输入，请先复制需要保留的内容。",
                            "无法保存项目", MessageBoxButton.OKCancel, MessageBoxImage.Warning,
                            MessageBoxResult.Cancel, "放弃未保存内容并关闭", "返回") != MessageBoxResult.OK) return;
                    IsEnabled = false;
                }
                else
                {
                    await SavePendingProjectEditsAsync();
                    IsEnabled = false;
                    await SaveDesktopLayoutAsync();
                }
                if (Application.Current is App app) await app.FinishWindowAsync(this);
                _flushedBeforeClose = true;
                _ = Dispatcher.BeginInvoke(new Action(Close));
            }
            catch (Exception ex)
            {
                IsEnabled = true;
                _viewModel.StatusText = $"未关闭窗口，保存失败：{FailureText.Describe(ex)}";
            }
            finally { _closingInProgress = false; }
            return;
        }

        // 组合宿主的 D3D 资源要在窗口句柄销毁前释放，否则浏览器进程退出阶段可能触发原生崩溃。
        ReleaseNoteEditorBridge();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        EndRecordPress();
        _blankPress = null;
        DisposeGraph();
        StopRecordBoundaryCheck();
        _thumbnailViewportUpdate?.Abort();
        _viewModel.ThumbnailViewportRefreshRequested -= QueueThumbnailViewportUpdate;
        ReleaseRecordsViews();
        _viewModel.UpdateViewportThumbnails([]);
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.RefreshingPanes -= OnRefreshingPanes;
        _viewModel.FileNavigationRequested -= _fileNavigationHandler;
        _viewModel.TableColumnsChanged -= RebuildDynamicTableColumns;
        _viewModel.SelectionRestorationRequested -= _selectionRestorationHandler;
        PreviewKeyDown -= OnWindowPreviewKeyDown;
        ClearDropCue();
        RemoveHandler(PreviewMouseDownEvent, new MouseButtonEventHandler(OnWindowFieldEditPreviewMouseDown));
        ReleaseNoteEditorBridge();
        DataContext = null;
        base.OnClosed(e);
    }

    private async void OnManageMetadataClick(object sender, RoutedEventArgs e)
        => await OpenMetadataManagementAsync(0);

    private async Task OpenMetadataManagementAsync(int initialTabIndex)
    {
        if (_viewModel.MetadataService is null)
        {
            return;
        }

        if (!await TrySaveWindowAsync()) return;
        var win = new MetadataManagementWindow(_viewModel.MetadataService, initialTabIndex) { Owner = this };
        win.ShowDialog();
        if (win.Changed)
        {
            await _viewModel.RefreshAfterMetadataManagementAsync();
        }
    }

    private async void OnConfigureTableColumnsClick(object sender, RoutedEventArgs e)
    {
        var win = new TableColumnsWindow(
            _viewModel.GlobalFields.ToArray(),
            _viewModel.ActiveTableFieldIds,
            _viewModel.TableColumnOptions)
        {
            Owner = this
        };

        if (win.ShowDialog() == true)
        {
            await _viewModel.SaveTableColumnFieldIdsAsync(win.SelectedFieldIds);
            await _viewModel.SaveTableColumnOptionsAsync(win.SelectedOptions);
        }
    }

    private async void OnRelocateSelectedClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedItem is not { IsPhysicalFile: true } item)
        {
            return;
        }

        IReadOnlyList<RelocationCandidate> candidates = _viewModel.RelocationCandidateService is not null
            ? await _viewModel.RelocationCandidateService.FindCandidatesAsync(item.ObjectId)
            : Array.Empty<RelocationCandidate>();

        var relWin = new RelocationWindow(item.DisplayPath, candidates, _viewModel.CurrentProject?.RootPath) { Owner = this };
        if (relWin.ShowDialog() != true || string.IsNullOrWhiteSpace(relWin.SelectedTargetPath))
        {
            return;
        }

        RelocationPreview? preview;
        try
        {
            preview = await _viewModel.PreviewRelocationForSelectedAsync(relWin.SelectedTargetPath);
        }
        catch (Exception ex)
        {
            AppDialog.Show(this, FailureText.Describe(ex), "无法使用这个文件", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (preview is null)
        {
            return;
        }

        if (!preview.CanApply)
        {
            AppDialog.Show(this, preview.Message, "无法使用这个文件", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        MessageBoxResult confirm = AppDialog.Show(
            this,
            $"{preview.Message}\n\n新位置：{_viewModel.ProjectRelativePath(preview.TargetDisplayPath)}\n确定这是原来的文件吗？",
            "确认文件位置",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question, confirmLabel: "更新位置");

        if (confirm == MessageBoxResult.OK)
        {
            try
            {
                await _viewModel.ApplyRelocationForSelectedAsync(preview);
            }
            catch (Exception ex)
            {
                AppDialog.Show(this, FailureText.Describe(ex), "无法更新文件位置", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private async void OnFieldInputPreviewKeyDown(object sender, KeyEventArgs e) => await HandleMetadataPickerKeyAsync(sender, e);

    private async void OnTagInputPreviewKeyDown(object sender, KeyEventArgs e) => await HandleMetadataPickerKeyAsync(sender, e);

    private void OnAddTagClick(object sender, RoutedEventArgs e) => TagInputBox.Focus();

    private async void OnTagChipPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && sender is Button { DataContext: TagDto tag })
        {
            e.Handled = true;
            if (!e.IsRepeat)
            {
                await _viewModel.CancelNewTagAsync(tag);
                TagInputBox.Focus();
            }
        }
    }

    private async void OnSaveCurrentAsTemplateClick(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.IsSelectedDetailReady || _viewModel.SelectedItem is not { IsPersistedRecord: true })
        {
            AppDialog.Show(this, "请先选择项目中的文件。", "存为模板", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!await _viewModel.TryLeaveFieldEditAsync())
        {
            return;
        }

        EditableFieldViewModel[] editors = _viewModel.FieldEditors.ToArray();
        if (editors.Length == 0)
        {
            AppDialog.Show(this, "请先添加属性，再保存为模板。", "存为模板", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new Window
        {
            Title = "将当前属性存为模板",
            Width = 460,
            Height = 500,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.CanResize
        };

        var root = new DockPanel { Margin = new Thickness(14) };
        var topPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        topPanel.Children.Add(new TextBlock { Text = "模板名称：", Margin = new Thickness(0, 0, 0, 4) });
        var nameBox = new TextBox { Padding = new Thickness(6, 4, 6, 4), ToolTip = "输入要保存的模板名称" };
        topPanel.Children.Add(nameBox);
        var includeValuesCheck = new CheckBox
        {
            Content = "将文字、日期、是或否及选项保存为默认值",
            IsChecked = false,
            Margin = new Thickness(0, 8, 0, 0),
            ToolTip = "仅包含文本、日期、是/否及单选/多选；数字始终不从当前记录带入模板"
        };
        topPanel.Children.Add(includeValuesCheck);
        var includeUnitsCheck = new CheckBox
        {
            Content = "保存当前单位为默认单位", IsChecked = true, Margin = new Thickness(0, 6, 0, 0)
        };
        topPanel.Children.Add(includeUnitsCheck);
        DockPanel.SetDock(topPanel, Dock.Top);
        root.Children.Add(topPanel);

        var btnBar = new Controls.ActionButtonPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };
        Button okBtn = Dialogs.DialogActionButtons.Create("保存模板", isDefault: true);
        Button cancelBtn = Dialogs.DialogActionButtons.Create("取消", isCancel: true);
        btnBar.Children.Add(okBtn);
        btnBar.Children.Add(cancelBtn);
        DockPanel.SetDock(btnBar, Dock.Bottom);
        root.Children.Add(btnBar);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var listPanel = new StackPanel();
        var checkMap = new List<(CheckBox Check, EditableFieldViewModel Editor)>(editors.Length);
        foreach (EditableFieldViewModel ed in editors)
        {
            string valSummary = ed.IsSingleSelect
                ? ed.SelectedChoice?.Label ?? string.Empty
                : ed.IsMultiSelect
                    ? string.Join("; ", ed.Choices.Where(c => c.IsSelected).Select(c => c.Label))
                    : ed.IsNumberRange
                        ? (string.IsNullOrWhiteSpace(ed.RangeMinText) && string.IsNullOrWhiteSpace(ed.RangeMaxText)
                            ? string.Empty
                            : $"{ed.RangeMinText.Trim()} ~ {ed.RangeMaxText.Trim()} {ed.UnitText.Trim()}".Trim())
                        : ed.IsBoolean
                            ? ed.BoolLabel
                            : ed.IsDate
                                ? (ed.SelectedDate?.ToString("yyyy-MM-dd") ?? string.Empty)
                                : $"{ed.ValueText.Trim()} {ed.UnitText.Trim()}".Trim();
            string caption = ed.IsNumeric || ed.IsNumberRange
                ? string.IsNullOrWhiteSpace(ed.UnitText) ? $"{ed.FieldName} · 无默认值" : $"{ed.FieldName} · 单位 {ed.UnitText.Trim()}"
                : string.IsNullOrWhiteSpace(valSummary)
                ? $"{ed.FieldName} · 无默认值"
                : $"{ed.FieldName}：{valSummary}";
            var cb = new CheckBox
            {
                Content = caption,
                IsChecked = true,
                Margin = new Thickness(0, 0, 0, 6)
            };
            listPanel.Children.Add(cb);
            checkMap.Add((cb, ed));
        }

        scroll.Content = listPanel;
        root.Children.Add(scroll);
        dlg.Content = root;

        okBtn.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text))
            {
                AppDialog.Show(dlg, "请输入模板名称。", "模板名称为空", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!checkMap.Any(x => x.Check.IsChecked == true))
            {
                AppDialog.Show(dlg, "请至少勾选一个属性。", "未选择属性", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            dlg.DialogResult = true;
        };

        dlg.Loaded += (_, _) => nameBox.Focus();
        if (dlg.ShowDialog() != true)
        {
            return;
        }

        EditableFieldViewModel[] selected = checkMap
            .Where(x => x.Check.IsChecked == true)
            .Select(x => x.Editor)
            .ToArray();
        await _viewModel.SaveFieldsAsTemplateAsync(nameBox.Text.Trim(), selected, includeValuesCheck.IsChecked == true, includeUnitsCheck.IsChecked == true);
    }

    private async void OnSetManualCoverClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedItem is not { IsPersistedRecord: true })
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.webp",
            Title = "选择自定义封面图片"
        };

        if (dialog.ShowDialog(this) == true)
        {
            await _viewModel.SetManualCoverForSelectedAsync(dialog.FileName);
        }
    }

    private async void OnClearManualCoverClick(object sender, RoutedEventArgs e)
    {
        await _viewModel.ClearManualCoverForSelectedAsync();
    }

    private void OnDataGridCellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.Row.Item is not FileItemViewModel vm) return;
        if (e.EditAction != DataGridEditAction.Commit)
        {
            if (_cellDraft is { } failed && vm.Guid == failed.Row.Guid && _cellCommitTask.IsCompleted)
            {
                if (failed.Field is null) vm.Summary = failed.Basis.Summary;
                else vm.FieldCells[failed.Field.Id] = failed.RowText;
                _cellDraft = null;
                _viewModel.HasCellDraft = false;
                _viewModel.CellSaveFailed = false;
                _cellCommitTask = Task.FromResult(true);
            }
            return;
        }

        var field = e.Column.GetValue(DynamicFieldColumnProperty) as FieldDefinitionDto;
        if (field is null && !ReferenceEquals(e.Column, SummaryColumn)) return;
        if (_cellBasis is not { } basis || basis.Guid != vm.Guid)
        {
            e.Cancel = true;
            _viewModel.StatusText = "表格记录已变化，无法保存。";
            return;
        }
        string text = e.EditingElement switch
        {
            TextBox tb => tb.Text,
            ComboBox cb => cb.Text,
            _ => field is null ? vm.Summary : vm.FieldCells[field.Id]
        };
        if (_cellDraft is null && text == _cellOriginalText) return;
        _cellDraft = new(vm, basis, field, text, _cellOriginalText);
        _cellCommitTask = CommitCellDraftAsync(_cellDraft);
    }

    private async void OnPermanentDeleteClick(object sender, RoutedEventArgs e)
        => await _viewModel.PermanentDeleteSelectedAsync((targets, preview) =>
            PermanentDeleteDialog.Confirm(this, targets, preview, _viewModel.CurrentProject?.RootPath));

    private async void OnCreateEntityClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsReadOnly || _viewModel.EntityService is null)
        {
            return;
        }

        ObjectKind defaultKind = _viewModel.SelectedObjectKindFilter?.Value is ObjectKind k && k != ObjectKind.File
            ? k
            : ObjectKind.Sample;
        var dlg = new CreateOrEditEntityWindow(defaultKind) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Result is EntityDialogInput input)
        {
            await _viewModel.CreateEntityAndSelectAsync(input.Kind, input.Title, input.Code, input.Summary);
        }
    }

    private async void OnEditEntityClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsReadOnly || _viewModel.EntityService is null || _viewModel.SelectedItem is not { IsVirtualEntity: true } item)
        {
            return;
        }

        EntitySummaryDto? existing = await _viewModel.EntityService.GetEntityByIdAsync(item.ObjectId);
        if (existing is null)
        {
            return;
        }

        var draft = existing;
        while (true)
        {
            var dlg = new CreateOrEditEntityWindow(existing.Kind, draft) { Owner = this };
            if (dlg.ShowDialog() != true || dlg.Result is not EntityDialogInput input) return;
            try
            {
                await _viewModel.UpdateSelectedEntityAsync(existing, input.Title, input.Code, input.Summary);
                return;
            }
            catch (Exception ex)
            {
                _viewModel.StatusText = FailureText.Describe(ex);
                draft = existing with { Title = input.Title, Code = input.Code, Summary = input.Summary };
            }
        }
    }

    private void OnAddUnifiedRelationClick(object sender, RoutedEventArgs e)
    {
        List<FileItemViewModel> selected = _viewModel.GetTargetSelection();
        if (selected.Count is not (1 or 2)) return;
        FileItemViewModel current = selected.FirstOrDefault(row => row.ObjectId == _viewModel.SelectedItem?.ObjectId) ?? selected[0];
        ShowRelationshipDialog(current, selected);
    }

    private void ShowRelationshipDialog(FileItemViewModel current, IEnumerable<FileItemViewModel> selection)
    {
        if (_viewModel.EntityService is not { } entities || _viewModel.IsReadOnly || _viewModel.IsTrashView) return;
        static ObjectRefTargetDto Target(FileItemViewModel row) => new(row.ObjectId, row.Guid, row.Kind,
            row.Name, row.IsVirtualEntity ? row.EntityCode : row.DisplayPath, row.RecordStatus);

        ObjectRefTargetDto[] peers = selection.Where(row => row.ObjectId != current.ObjectId)
            .DistinctBy(row => row.ObjectId).Select(Target).ToArray();
        var dialog = new UnifiedRelationDialog(entities, Target(current), peers, draft => draft.Kind switch
        {
            UnifiedRelationKind.Upstream => _viewModel.AddDerivationsAsync(current, draft.TargetIds, true),
            UnifiedRelationKind.Downstream => _viewModel.AddDerivationsAsync(current, draft.TargetIds, false),
            _ => _viewModel.AddFileLinksAsync(current, draft.TargetIds)
        }, _viewModel.CurrentProject?.RootPath) { Owner = this };
        dialog.ShowDialog();
    }

    private void OnGridScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ListBox list || e.OriginalSource is not ScrollViewer scroll ||
            !ReferenceEquals(scroll, FindVisualChild<ScrollViewer>(list))) return;

        if (e.VerticalChange != 0 && RecordsAt(list) is { } view) view.ScrollingUp = e.VerticalChange < 0;
        QueueThumbnailViewportUpdate();
    }

    private void OnThumbnailGridLoaded(object sender, RoutedEventArgs e) => QueueThumbnailViewportUpdate();

    private void OnThumbnailGridVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        QueueThumbnailViewportUpdate();
    }

    private void QueueThumbnailViewportUpdate()
    {
        if (_thumbnailViewportUpdate?.Status == DispatcherOperationStatus.Pending) return;
        _thumbnailViewportUpdate = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateThumbnailViewport));
    }

    private void UpdateThumbnailViewport()
    {
        _thumbnailViewportUpdate = null;
        if (!ReferenceEquals(DataContext, _viewModel)) return;
        var visible = new List<FileItemViewModel>();
        var ahead = new List<FileItemViewModel>();
        foreach (var view in _recordsViews.Where(v => v.Grid.IsVisible).OrderByDescending(v => v.Pane.IsActive))
        {
            var list = view.Grid;
            ScrollViewer? scroll;
            WpfToolkit.Controls.VirtualizingWrapPanel? panel;
            {
                scroll = FindVisualChild<ScrollViewer>(list);
                panel = FindVisualChild<WpfToolkit.Controls.VirtualizingWrapPanel>(list);
            }
            if (scroll is null || panel is null) continue;
            int first = int.MaxValue, last = -1;
            int realized = VisualTreeHelper.GetChildrenCount(panel);
            for (int child = 0; child < realized; child++)
            {
                if (VisualTreeHelper.GetChild(panel, child) is not ListBoxItem card ||
                    !card.IsVisible || card.DataContext is not FileItemViewModel { IsPersistedRecord: true } item) continue;
                double top = card.TranslatePoint(new Point(), scroll).Y;
                if (top >= scroll.ViewportHeight || top + card.ActualHeight <= 0) continue;
                int index = list.ItemContainerGenerator.IndexFromContainer(card);
                if (index < 0) continue;
                first = Math.Min(first, index);
                last = Math.Max(last, index);
                visible.Add(item);
            }
            if (last < 0) continue;
            int count = (last - first + 2) / 2;
            for (int i = 1; i <= count; i++)
            {
                int index = view.ScrollingUp ? first - i : last + i;
                if (index >= 0 && index < list.Items.Count && list.Items[index] is FileItemViewModel item)
                    ahead.Add(item);
            }
        }
        visible.AddRange(ahead);
        _viewModel.UpdateViewportThumbnails(visible);
    }

    private void OnFileContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { ContextMenu: { } menu })
        {
            return;
        }

        ConfigureFileMenu(menu);
        e.Handled = !menu.Items.OfType<MenuItem>().Any(item => item.Visibility == Visibility.Visible);
    }

    private void ConfigureFileMenu(ItemsControl menu)
    {
        var context = _viewModel.SelectionContext;
        foreach (MenuItem item in menu.Items.OfType<MenuItem>())
        {
            string tag = item.Tag as string ?? "";
            if (item.HasItems)
            {
                ConfigureFileMenu(item);
                item.Visibility = item.Items.OfType<MenuItem>().Any(child => child.Visibility == Visibility.Visible)
                    ? Visibility.Visible : Visibility.Collapsed;
                continue;
            }

            bool visible = SelectionMenuPolicy.IsVisible(tag, context, _viewModel.SelectedItem?.HasManualCover == true);
            if (tag == "ViewColumns" && _viewModel.IsGridView) visible = false;
            item.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (tag is "Open" or "Locate") item.IsEnabled = context.MissingCount == 0;
            if (tag == "Relocate" && context.MissingCount > 0) item.FontWeight = FontWeights.SemiBold;
            else item.FontWeight = FontWeights.Normal;
            if (tag == "Changed") item.Header = context.IsMultiple ? "批量标记为已查看" : "标记为已查看";
        }
        CollapseEmptyMenuGroups(menu);

    }

    private void OnListMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.IsTrashView || sender is not ItemsControl view || e.OriginalSource is not DependencyObject hit ||
            e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        object? row = ItemsControl.ContainerFromElement(view, hit) switch
        {
            ListBoxItem item when FindAncestor<ButtonBase>(hit) is null => item.Content,
            DataGridRow item when !item.IsEditing && FindAncestor<ButtonBase>(hit) is null &&
                                   FindAncestor<TextBoxBase>(hit) is null &&
                                   FindAncestor<DataGridCell>(hit) is { IsReadOnly: true } => item.Item,
            _ => null
        };
        if (row is FileItemViewModel { IsDetailsRecord: true } file)
        {
            e.Handled = true;
            if (file.IsVirtualEntity) OnEditEntityClick(sender, e); else OpenFileExternally(file);
        }
    }

    private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T match)
            {
                return match;
            }
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
        return null;
    }

    private void OnFileTablePreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0 && sender is DataGrid records)
        {
            QueueRecordBoundaryLoad(records, e.Delta > 0 ? -1 : 1);
            return;
        }
        if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0 || sender is not DataGrid grid ||
            FindVisualChild<ScrollViewer>(grid) is not { } scrollViewer)
        {
            return;
        }

        if (e.Delta > 0)
        {
            scrollViewer.LineLeft();
        }
        else
        {
            scrollViewer.LineRight();
        }
        e.Handled = true;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }
            if (FindVisualChild<T>(child) is T nested)
            {
                return nested;
            }
        }
        return null;
    }

    private void OnOpenExternalClick(object sender, RoutedEventArgs e)
        => OpenSelectedFileExternally();

    private void OnLocateInExplorerClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsChecking) return;
        if (_viewModel.SelectedItem is not { IsPhysicalFile: true } item)
        {
            return;
        }

        string longPath = PathNormalizer.ToLongPath(item.DisplayPath);
        if (item.FileStatus is FileAccessStatus.Missing or FileAccessStatus.Detached || !File.Exists(longPath))
        {
            AppDialog.Show(this, $"文件不存在：\n{_viewModel.ProjectRelativePath(item.DisplayPath)}", "无法定位文件", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (item.DisplayPath.Length >= 260)
        {
            AppDialog.Show(this, $"文件位置太长，可能无法在资源管理器中找到它：\n{_viewModel.ProjectRelativePath(item.DisplayPath)}", "长路径提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.DisplayPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppDialog.Show(this, $"打开资源管理器失败：\n{FailureText.Describe(ex)}", "定位失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedItem is not { IsPhysicalFile: true } item)
        {
            return;
        }

        _viewModel.StatusText = ClipboardText.Desktop.Copy(item.DisplayPath,
            $"已复制完整路径：{_viewModel.ProjectRelativePath(item.DisplayPath)}");
    }


    private void OpenSelectedFileExternally() => OpenFileExternally(_viewModel.SelectedItem);

    private void OpenFileExternally(FileItemViewModel? file)
    {
        if (_viewModel.IsChecking) return;
        if (file is not { IsPhysicalFile: true } item)
        {
            return;
        }

        if (item.FileStatus is FileAccessStatus.Missing or FileAccessStatus.Detached || !File.Exists(PathNormalizer.ToLongPath(item.DisplayPath)))
        {
            AppDialog.Show(
                this,
                $"文件不存在或暂不可访问：\n{_viewModel.ProjectRelativePath(item.DisplayPath)}",
                "无法打开文件",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(item.DisplayPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            string extra = item.DisplayPath.Length >= 260 ? "\n文件路径过长，默认程序可能无法打开。" : string.Empty;
            AppDialog.Show(this, $"外部程序打开失败：\n{FailureText.Describe(ex)}{extra}", "打开失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static bool TryGetListRowTarget(
        ItemsControl source,
        DependencyObject hit,
        out FileItemViewModel? file,
        out DependencyObject? container)
    {
        container = ItemsControl.ContainerFromElement(source, hit);
        object? row = container switch
        {
            ListBoxItem item => item.Content,
            DataGridRow { IsEditing: false } item => item.Item,
            _ => null
        };
        file = row as FileItemViewModel;
        return file is { IsDetailsRecord: true };
    }

    private static bool IsInteractiveChildHit(DependencyObject hit)
        => FindAncestor<ButtonBase>(hit) is not null ||
           FindAncestor<TextBoxBase>(hit) is not null ||
           FindAncestor<ComboBox>(hit) is not null ||
           FindAncestor<ScrollBar>(hit) is not null;

    private static void FocusListTarget(Selector selector, DependencyObject? container, DependencyObject hit)
    {
        if (FindAncestor<DataGridCell>(hit) is { Focusable: true } cell)
        {
            cell.Focus();
            return;
        }

        if (container is UIElement { Focusable: true } itemElement)
        {
            itemElement.Focus();
            return;
        }

        if (selector.Focusable)
        {
            selector.Focus();
        }
    }

    private static IList? GetSelectedRows(ItemsControl source) => source switch
    {
        ListBox list => list.SelectedItems,
        DataGrid grid => grid.SelectedItems,
        _ => null
    };

    private static DataObject? CreateFileDrop(IEnumerable<FileItemViewModel> candidates, out int fileCount)
    {
        string[] paths = candidates
            .Where(x => x.IsPhysicalFile && x.FileStatus is (FileAccessStatus.Accessible or FileAccessStatus.Changed) &&
                        File.Exists(PathNormalizer.ToLongPath(x.DisplayPath)))
            .Select(x => x.DisplayPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        fileCount = paths.Length;
        return fileCount == 0 ? null : new DataObject(DataFormats.FileDrop, paths);
    }

    /// <summary>统一的菜单按钮：把按钮自带的 ContextMenu 在其下方展开。</summary>
    private void OnOpenAttachedMenuClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsChecking) return;
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

}
