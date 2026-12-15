using System.Windows;
using System.Windows.Controls;
using SciFile.App.Dialogs;
using SciFile.Core.Domain;
using SciFile.Core.Projects;
using SciFile.Core.Search;

namespace SciFile.App;

public partial class MainWindow
{
    private async void OnCreateProjectClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is not App app) return;
        try { await app.TryCreateProjectFromWelcomeAsync(this); }
        catch (Exception ex) { AppDialog.Show(this, Presentation.FailureText.Describe(ex), "新建项目失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void OnManageProjectsClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is not App app || app.Catalog is null) return;
        new ProjectManagementWindow().ShowDialog();
    }

    private async void OnBackupProjectClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is not App app) return;
        await app.BackupCurrentProjectAsync(this);
    }

    private async void OnCloseProjectClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is not App app) return;
        try { await app.CloseCurrentProjectAsync(); }
        catch (Exception ex) { AppDialog.Show(this, Presentation.FailureText.Describe(ex), "关闭项目失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void OnOpenProjectFolderClick(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.IsChecking && _viewModel.CurrentProject is { } project) App.OpenProjectFolderInExplorer(project.RootPath);
    }

    private async void OnUnarchiveCurrentProjectClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.CurrentProject is not { } project || Application.Current is not App app) return;
        try
        {
            await app.ArchiveProjectAsync(project.Id, archived: false, owner: this);
        }
        catch (Exception ex) { AppDialog.Show(this, Presentation.FailureText.Describe(ex), "取消归档失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    // 表格排序与动态列支持（沿用旧文件）。
    private async void OnFileTableSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        try { await SortTableColumnAsync(e.Column); }
        catch (Exception ex) { _viewModel.StatusText = $"排序失败：{Presentation.FailureText.Describe(ex)}"; }
    }

    internal async Task SortTableColumnAsync(DataGridColumn column)
    {
        BrowseSort? sort = GetTableSort(ActiveRecords, column, out long? fieldId);
        if (sort is null) return;
        bool descending = _viewModel.SortOrder == sort && _viewModel.SortFieldId == fieldId && !_viewModel.SortDescending;
        FileTableGrid.Items.SortDescriptions.Clear();
        await _viewModel.SortTableAsync(sort.Value, fieldId, descending);
        UpdateTableSortHeaders();
    }

    private static BrowseSort? GetTableSort(RecordsView view, DataGridColumn column, out long? fieldId)
    {
        fieldId = null;
        if (column.GetValue(DynamicFieldColumnProperty) is FieldDefinitionDto field)
        { fieldId = field.Id; return BrowseSort.Field; }
        if (ReferenceEquals(column, view.Name)) return BrowseSort.Name;
        if (ReferenceEquals(column, view.Type)) return BrowseSort.Kind;
        if (ReferenceEquals(column, view.Size)) return BrowseSort.Size;
        if (ReferenceEquals(column, view.Status)) return BrowseSort.Status;
        if (ReferenceEquals(column, view.Summary)) return BrowseSort.Summary;
        if (ReferenceEquals(column, view.CreatedTime)) return BrowseSort.CreatedTime;
        if (ReferenceEquals(column, view.ModifiedTime)) return BrowseSort.ModifiedTime;
        return null;
    }

    private void UpdateTableSortHeaders()
    {
        foreach (var view in _recordsViews)
        {
            bool active = ReferenceEquals(view, ActiveRecords);
            var filter = view.Pane.Navigation?.Filter;
            BrowseSort order = active ? _viewModel.SortOrder : filter?.Sort ?? BrowseSort.CreatedTime;
            long? activeField = active ? _viewModel.SortFieldId : filter?.SortFieldId;
            bool descending = active ? _viewModel.SortDescending : filter?.SortDescending ?? true;
            foreach (var column in view.Details.Columns)
            {
                var sort = GetTableSort(view, column, out long? fieldId);
                column.SortDirection = sort == order && fieldId == activeField
                    ? descending ? System.ComponentModel.ListSortDirection.Descending : System.ComponentModel.ListSortDirection.Ascending
                    : null;
            }
        }
    }
}
