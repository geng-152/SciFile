using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SciFile.App.Presentation;
using SciFile.App.ViewModels;
using SciFile.Core.Domain;
using SciFile.Core.Services;

namespace SciFile.App;

public partial class MainWindow
{
    private void OnDetailsRowsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RecordPaneState.TableRows) &&
            _recordsViews.FirstOrDefault(view => ReferenceEquals(view.Pane, sender)) is { } view)
            UpdateDetailsNameWidth(view);
    }

    private void UpdateDetailsNameWidth(RecordsView view)
    {
        int depth = view.Pane.Details?.MaxDepth ?? view.Pane.TableRows.Select(row => row.DetailsDepth).DefaultIfEmpty().Max();
        view.Name.MinWidth = depth * DetailsColumnLayout.Indent + 116;
        ApplyDetailsColumns(view);
    }

    private void QueueDetailsColumns(RecordsView view)
    {
        // Detached controls have no render pass to consume queued column changes.
        if (PresentationSource.FromVisual(view.Details) is null) { ApplyDetailsColumns(view); return; }
        if (view.ColumnsPending) return;
        view.ColumnsPending = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, new Action(() =>
        {
            view.ColumnsPending = false;
            if (DataContext == _viewModel && view.Details.IsVisible) ApplyDetailsColumns(view);
        }));
    }

    private void OnDetailsTableSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && RecordsAt(sender) is { } view) QueueDetailsColumns(view);
    }

    private void OnDetailsScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ViewportWidthChange != 0 && RecordsAt(sender) is { } view &&
            ReferenceEquals(e.OriginalSource, FindVisualChild<ScrollViewer>(view.Details)))
            QueueDetailsColumns(view);
    }

    private void ApplyTableColumnOptions()
    {
        foreach (var view in _recordsViews) ApplyDetailsColumns(view);
    }

    private static string WidthKey(DataGridColumn column) =>
        column.GetValue(DynamicFieldColumnProperty) is FieldDefinitionDto field
            ? $"field:{field.Id}" : DetailsColumnLayout.PreferenceKey(column.Header?.ToString() ?? "");

    private void ApplyDetailsColumns(RecordsView view)
    {
        DataGrid grid = view.Details;
        if (view.ResizeStart is not null) return;
        TableColumnOptions options = _viewModel.TableColumnOptions;
        var columns = new List<DataGridColumn>();
        var specs = new List<DetailsColumn>();
        void Add(DataGridColumn column, DetailsColumnKind kind, bool enabled = true)
        {
            if (!enabled)
            {
                column.Visibility = Visibility.Collapsed;
                return;
            }
            columns.Add(column);
            bool manual = view.ColumnWidths.TryGetValue(WidthKey(column), out double width);
            specs.Add(new(kind, manual ? width : null));
        }

        Add(view.Name, DetailsColumnKind.Name);
        Add(view.Type, DetailsColumnKind.Type);
        foreach (var column in grid.Columns.Where(c => c.GetValue(DynamicFieldColumnProperty) is FieldDefinitionDto))
            Add(column, DetailsColumnKind.Field);
        Add(view.Size, DetailsColumnKind.Size, options.ShowSize);
        Add(view.Status, DetailsColumnKind.Status, options.ShowStatus);
        Add(view.Summary, DetailsColumnKind.Summary, options.ShowSummary);
        Add(view.CreatedTime, DetailsColumnKind.Created, options.ShowCreatedTime);
        Add(view.ModifiedTime, DetailsColumnKind.Modified, options.ShowModifiedTime);

        double viewport = FindVisualChild<ScrollViewer>(grid)?.ViewportWidth ?? 0;
        if (viewport <= 0) viewport = grid.ActualWidth;
        if (viewport <= 0) return;
        double[] widths = DetailsColumnLayout.Resolve(specs, viewport, view.Name.MinWidth, _workspaceMode == WorkspaceMode.Compact);
        for (int i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            if (widths[i] > 0 && (!column.Width.IsAbsolute || Math.Abs(column.Width.Value - widths[i]) > 0.01))
                column.Width = new DataGridLength(widths[i]);
            column.Visibility = VisibleIf(widths[i] > 0);
        }
    }

    private void OnDetailsResizeStarted(object sender, DragStartedEventArgs e)
    {
        if (RecordsAt(sender) is not { } view || e.OriginalSource is not Thumb thumb ||
            FindAncestor<DataGridColumnHeader>(thumb) is null) return;
        view.ResizeStart = view.Details.Columns.Where(c => c.CanUserResize && c.Visibility == Visibility.Visible)
            .ToDictionary(c => c, c => c.ActualWidth);
    }

    private void OnDetailsResizeCompleted(object sender, DragCompletedEventArgs e)
    {
        if (RecordsAt(sender) is not { ResizeStart: { } before } view) return;
        view.ResizeStart = null;
        if (!e.Canceled && _workspaceMode != WorkspaceMode.Compact)
        {
            foreach (var (column, width) in before)
                if (Math.Abs(width - column.ActualWidth) >= 0.5)
                    view.ColumnWidths[WidthKey(column)] = column.ActualWidth;
        }
        ApplyDetailsColumns(view);
    }

    private string _cellOriginalText = string.Empty;
    private ObjectMetadataSnapshot? _cellBasis;
    private void OnDetailsBeginningEdit(object sender, DataGridBeginningEditEventArgs e)
    {
        if (e.Row.Item is not FileItemViewModel { IsDetailsBranch: false } row)
        {
            e.Cancel = true;
            return;
        }
        var field = e.Column.GetValue(DynamicFieldColumnProperty) as FieldDefinitionDto;
        if (_cellDraft is { } draft)
        {
            if (!_cellCommitTask.IsCompleted || draft.Row.Guid != row.Guid || draft.Field?.Id != field?.Id)
            {
                e.Cancel = true;
                _viewModel.StatusText = $"请先保存或取消「{draft.Row.Name}」的{draft.Field?.Name ?? "笔记"}修改。";
                return;
            }
            _cellBasis = draft.Basis;
            _cellOriginalText = draft.RowText;
            if (field is null) row.Summary = draft.Text;
            else row.FieldCells[field.Id] = draft.Text;
            return;
        }
        _cellOriginalText = field is null ? row.Summary : row.FieldCells[field.Id];
        FieldValueDto? original = field is null ? null : row.CellValues?.GetValueOrDefault(field.Id);
        _cellBasis = new(row.ObjectId, row.Summary, original is null ? [] : [ObjectMetadataSnapshot.Input(original)],
            original is null ? [] : [original.FieldId], [], row.Guid);
    }

    private async void OnDetailsBranchClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FileItemViewModel { IsDetailsBranch: true } folder })
        {
            e.Handled = true;
            await ToggleDetailsBranchFromWindowAsync(folder);
            if (sender is ToggleButton toggle) toggle.GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateTarget();
        }
    }

    private async Task ToggleDetailsBranchFromWindowAsync(FileItemViewModel folder)
    {
        var view = ActiveRecords;
        var pane = view.Pane;
        try
        {
            await SavePendingProjectEditsAsync();
            if (!IsCurrentDetailsView(view) || pane.IsListLoading || !pane.TableRows.Contains(folder)) return;
            SelectDetailsRow(view, folder);
            await _viewModel.ToggleDetailsBranchAsync(pane, folder);
            var newRow = pane.TableRows.FirstOrDefault(row => ReferenceEquals(row.DetailsBranch, folder.DetailsBranch));
            if (newRow is not null && IsCurrentDetailsView(view)) SelectDetailsRow(view, newRow);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _viewModel.StatusText = $"展开或收起失败：{FailureText.Describe(ex)}"; }
    }

    private (RecordsView View, DetailsSession Session, Key Key)? _pendingTreeKey;
    private bool TryUseDetailsTreeKey(KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down) ||
            ActiveRecords.Pane.Details is not { } session) return false;
        e.Handled = true;
        if (!ActiveRecords.Pane.IsListLoading && !ActiveRecords.Extending)
            _ = MoveDetailsSelectionAsync(ActiveRecords, session, e.Key);
        else if (ActiveRecords.Extending)
            _pendingTreeKey = (ActiveRecords, session, e.Key);
        return true;
    }

    private bool IsCurrentDetailsView(RecordsView view) =>
        ReferenceEquals(DataContext, _viewModel) && ReferenceEquals(view.Pane, _viewModel.ActiveRecordPane) &&
        !view.Pane.IsGridView && !Dispatcher.HasShutdownStarted;

    private async Task MoveDetailsSelectionAsync(RecordsView view, DetailsSession session, Key key)
    {
        var pane = view.Pane;
        var grid = view.Details;
        try
        {
            if (pane.TableRows.Count == 0) return;
            int current = grid.SelectedIndex;
            if (grid.SelectedItems.Count > 1) current = grid.Items.IndexOf(grid.CurrentItem);
            if (current < 0)
            {
                SelectDetailsRow(view, pane.TableRows[0]);
                return;
            }

            var (target, toggle) = DetailsTree.Navigate(session.Entries, session.Start + current, key);
            if (toggle)
            {
                await ToggleDetailsBranchFromWindowAsync(pane.TableRows[current]);
                return;
            }
            if (target < 0) return;
            if (target < session.Start && key == Key.Left)
                await _viewModel.LoadDetailsParentPageAsync(pane, target);
            else if (target < session.Start || target >= session.End)
                await ExtendRecordListAsync(grid, previous: target < session.Start);

            int local = target - session.Start;
            if (IsCurrentDetailsView(view) && ReferenceEquals(session, pane.Details) &&
                local >= 0 && local < pane.TableRows.Count)
                SelectDetailsRow(view, pane.TableRows[local]);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _viewModel.StatusText = $"移动选中行失败：{FailureText.Describe(ex)}"; }
    }

    private static void SelectDetailsRow(RecordsView view, FileItemViewModel row)
    {
        var grid = view.Details;
        if (grid.SelectedItems.Count > 1) grid.UnselectAll();
        grid.SelectedItem = row;
        grid.ScrollIntoView(row, view.Name);
        grid.CurrentCell = new DataGridCellInfo(row, view.Name);
        if (!grid.IsKeyboardFocusWithin && Keyboard.FocusedElement is null && GetWindow(grid)?.IsActive == true)
            grid.Focus();
    }

}
