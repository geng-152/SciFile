using System.Windows;
using System.Windows.Threading;
using SciFile.App.Presentation;
using SciFile.App.ViewModels;

namespace SciFile.App;

public partial class MainWindow
{
    private async Task RunShortcutAsync(ShortcutAction action, RoutedEventArgs e)
    {
        // 画布有焦点时不要把 Delete、Enter 等按键转发给被遮住的记录列表。
        if ((GraphWorkspace.IsVisible || _viewModel.IsGlobalGraphOpen) && action is ShortcutAction.SelectAll or ShortcutAction.OpenRecord or
            ShortcutAction.CopyPaths or ShortcutAction.Favorite or ShortcutAction.Trash or ShortcutAction.AddTag or
            ShortcutAction.AddRelation or ShortcutAction.BatchEdit) return;
        bool canEditSelection = _viewModel.IsEditable && !_viewModel.IsTrashView && _viewModel.SelectedCount > 0;
        switch (action)
        {
            case ShortcutAction.Search:
                if (SearchSurface.IsKeyboardFocusWithin)
                {
                    WindowSurface.Focus();
                    break;
                }
                ShowRecords();
                if (_workspaceMode == WorkspaceMode.Compact) _viewModel.IsFilterPanelOpen = false;
                GlobalSearchBox.Focus();
                GlobalSearchBox.SelectAll();
                break;
            case ShortcutAction.Filters:
                ToggleFilters();
                break;
            case ShortcutAction.Refresh when _viewModel.RefreshCurrentDirectoryCommand.CanExecute(null):
                await _viewModel.RefreshCurrentDirectoryCommand.ExecuteAsync(null);
                break;
            case ShortcutAction.Back when _viewModel.CanGoBack:
                await _viewModel.GoBackCommand.ExecuteAsync(null);
                break;
            case ShortcutAction.Forward when _viewModel.CanGoForward:
                await _viewModel.GoForwardCommand.ExecuteAsync(null);
                break;
            case ShortcutAction.OpenGlobalRelationGraph:
                ToggleGlobalGraph();
                break;
            case ShortcutAction.LeftPane:
                OnToggleLeftPaneClick(this, e);
                break;
            case ShortcutAction.RightPane:
                OnToggleRightPaneClick(this, e);
                break;
            case ShortcutAction.SplitSideBySide:
            case ShortcutAction.SplitStacked:
                var requested = action == ShortcutAction.SplitSideBySide ? RecordSplitMode.SideBySide : RecordSplitMode.Stacked;
                await SetRecordSplitAsync(RecordInteraction.ToggleSplit(_viewModel.RecordSplit, requested));
                break;
            case ShortcutAction.SelectAll:
                SelectAllRows();
                break;
            case ShortcutAction.OpenRecord when _viewModel.HasSingleSelection:
                if (_viewModel.SelectedItem?.IsVirtualEntity == true) OnEditEntityClick(this, e);
                else OnOpenExternalClick(this, e);
                break;
            case ShortcutAction.CopyPaths:
                OnCopySelectedPathsClick(this, e);
                break;
            case ShortcutAction.Favorite when canEditSelection && _viewModel.ToggleFavoriteSelectedCommand.CanExecute(null):
                await _viewModel.ToggleFavoriteSelectedCommand.ExecuteAsync(null);
                break;
            case ShortcutAction.AddTag when canEditSelection && _viewModel.HasSingleSelection:
                ReturnToFiles();
                if (_workspaceMode == WorkspaceMode.Compact) _workspacePage = WorkspacePage.Details;
                else _viewModel.IsRightPaneVisible = true;
                ApplyPaneVisibility();
                RightInspectorTabs.SelectedItem = TagsInspectorTab;
                await Dispatcher.InvokeAsync(() => TagInputBox.Focus(), DispatcherPriority.Input);
                break;
            case ShortcutAction.AddRelation when canEditSelection:
                OnAddUnifiedRelationClick(this, e);
                break;
            case ShortcutAction.BatchEdit when canEditSelection:
                OnBatchEditClick(this, e);
                break;
            case ShortcutAction.ManageProjects:
                OnManageProjectsClick(this, e);
                break;
            case ShortcutAction.NewProject:
                OnCreateProjectClick(this, e);
                break;
            case ShortcutAction.Trash when canEditSelection && _viewModel.MoveSelectedToTrashCommand.CanExecute(null):
                await _viewModel.MoveSelectedToTrashCommand.ExecuteAsync(null);
                break;
            case ShortcutAction.Undo when _viewModel.CanUndoSession:
                await UndoSessionEditAsync();
                break;
        }
    }
}
