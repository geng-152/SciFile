using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SciFile.App.Controls;
using SciFile.App.Presentation;
using SciFile.Core.Domain;

namespace SciFile.App;

public partial class MainWindow
{
    private WorkspaceGraphSession Graphs => _viewModel.GraphSession;
    private bool GraphOpen => Graphs.OpenScope.HasValue;
    private readonly RelationGraphCanvas _mainGraph, _miniGraph;
    private WorkspaceGraphState? _mainState, _miniState;
    private bool _mirroring, _graphClosed, _graphNavigating;
    private DispatcherOperation? _graphUpdate;
    private CancellationTokenSource? _graphRequest;
    private RelationGraphSnapshot? Snapshot => Graphs.Snapshot;
    private readonly DispatcherTimer _graphPoll = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(200)
    };
    private bool _refreshGraph;
    private (GraphScope Selected, GraphScope? Opened, bool Preview)? _requestedGraphs;

    private void InitializeGraph()
    {
        InitializeGraphAcceleration();
        _viewModel.RelationEdited += OnRelationEdited;
        GraphOverviewHost.Child = _miniGraph;
        GraphCanvasHost.Child = _mainGraph;
        _mainGraph.NodeInvoked += OnGraphNode;
        _miniGraph.NodeInvoked += OnSidebarNode;
        _mainGraph.PositionsChanged += MirrorGraph;
        _miniGraph.PositionsChanged += MirrorSidebar;
        _mainGraph.PointerStarting += PauseSidebar;
        _miniGraph.PointerStarting += PauseMain;
        Loaded += OnGraphLoaded;
        _graphPoll.Tick += OnGraphPoll;
        StateChanged += OnGraphWindowStateChanged;
        GraphOverviewArea.IsVisibleChanged += OnGraphVisibility;
        GraphWorkspace.IsVisibleChanged += OnGraphVisibility;
        GraphRetry.IsVisibleChanged += OnRetryOverlay;
        GraphOverviewRetry.IsVisibleChanged += OnRetryOverlay;
    }

    private void OnGraphLoaded(object sender, RoutedEventArgs e) => QueueGraphUpdate();
    private void OnRelationEdited()
    {
        if (!GraphVisible || _graphClosed || _viewModel.IsArchivedProject || _mainGraph.IsMouseCaptured ||
            _miniGraph.IsMouseCaptured || _viewModel.GraphReader is not { HasChanges: true } reader) return;
        // An explicit edit can request a refresh just like the toolbar. Scanner
        // commits and an edit during a read still use the coalescing poll.
        if (reader.Current is { IsCompleted: false }) return;
        _refreshGraph = true;
        QueueGraphUpdate();
    }
    private void OnGraphWindowStateChanged(object? sender, EventArgs e) => QueueGraphUpdate();
    private void OnGraphVisibility(object sender, DependencyPropertyChangedEventArgs e) => QueueGraphUpdate();

    // A child HWND would cover a WPF retry button. Keep the last good graph visible
    // underneath it with the software renderer, then restore the selected mode.
    private void OnRetryOverlay(object sender, DependencyPropertyChangedEventArgs e)
    {
        var canvas = sender == GraphRetry ? _mainGraph : _miniGraph;
        canvas.SetHardwareAcceleration(GraphAcceleration.IsChecked && !(bool)e.NewValue);
    }

    private bool GraphVisible => WindowState != WindowState.Minimized &&
        (GraphOverviewArea.IsVisible || GraphWorkspace.IsVisible);

    private void OnGraphPoll(object? sender, EventArgs e)
    {
        if (!GraphVisible || _viewModel.GraphReader is not { } reader)
        {
            _graphPoll.Stop();
            return;
        }
        if (_graphRequest is null && !_graphNavigating && !_mainGraph.IsMouseCaptured &&
            !_miniGraph.IsMouseCaptured && reader.IsDue) QueueGraphUpdate();
    }

    private void DisposeGraph()
    {
        _graphClosed = true;
        _viewModel.RelationEdited -= OnRelationEdited;
        _mainGraph.HardwareFailed -= GraphHardwareFailed;
        _miniGraph.HardwareFailed -= GraphHardwareFailed;
        _mainGraph.CanShowGraph = _miniGraph.CanShowGraph = null;
        Loaded -= OnGraphLoaded;
        _graphPoll.Stop();
        _graphPoll.Tick -= OnGraphPoll;
        StateChanged -= OnGraphWindowStateChanged;
        GraphOverviewArea.IsVisibleChanged -= OnGraphVisibility;
        GraphWorkspace.IsVisibleChanged -= OnGraphVisibility;
        GraphRetry.IsVisibleChanged -= OnRetryOverlay;
        GraphOverviewRetry.IsVisibleChanged -= OnRetryOverlay;
        GraphPopup.IsOpen = false;
        _graphUpdate?.Abort();
        _graphRequest?.Cancel();
        _mainGraph.NodeInvoked -= OnGraphNode;
        _miniGraph.NodeInvoked -= OnSidebarNode;
        _mainGraph.PositionsChanged -= MirrorGraph;
        _miniGraph.PositionsChanged -= MirrorSidebar;
        _mainGraph.PointerStarting -= PauseSidebar;
        _miniGraph.PointerStarting -= PauseMain;
        LocalGraphPopup.IsOpen = false;
        SaveGraphViews();
        GraphOverviewHost.Child = GraphCanvasHost.Child = null;
    }

    private void SaveGraphViews()
    {
        if (_mainState is not null) _mainGraph.SaveView(_mainState);
        if (_miniState is not null && (!_mirroring || _miniState.Scope.Center.HasValue)) _miniGraph.SaveView(_miniState);
    }

    private void OnNavigationAreaSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double h = GraphScope.OverviewHeight(e.NewSize.Width, e.NewSize.Height);
        GraphOverviewRow.Height = new GridLength(h);
        GraphOverviewArea.Visibility = GraphDivider.Visibility = VisibleIf(h > 32);
    }

    // 选择同步会先清空旧视图，再填充主项与多选项。等这一批事件全部完成后再读。
    private void QueueGraphUpdate()
    {
        if (_graphClosed || !IsLoaded || _graphUpdate?.Status == DispatcherOperationStatus.Pending) return;
        _graphUpdate = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(UpdateGraphs));
    }

    private async void UpdateGraphs()
    {
        if (_graphClosed || _viewModel.GraphReader is not { } reader) return;
        _graphPoll.IsEnabled = GraphVisible && !_viewModel.IsArchivedProject;
        var selected = _viewModel.SelectedGraph;
        bool local = selected.Center.HasValue;
        if (_miniState is not null && _miniState.Scope != selected && LocalGraphPopup.PlacementTarget == MiniGraphTools)
            LocalGraphPopup.IsOpen = false;
        GraphOverviewTitle.Text = selected.Title;
        MiniGraphTools.Visibility = VisibleIf(local);
        _miniGraph.Focusable = local;
        bool localMain = Graphs.OpenScope?.Center.HasValue == true;
        LocalGraphTools.Visibility = VisibleIf(localMain);
        GraphTools.Visibility = VisibleIf(!localMain);
        bool preview = GraphOverviewArea.IsVisible;
        GraphScope? opened = GraphWorkspace.IsVisible ? Graphs.OpenScope : null;
        if (!GraphVisible)
        {
            _graphRequest?.Cancel();
            return;
        }
        var desired = (selected, opened, preview);
        if (!_refreshGraph && _graphRequest is { IsCancellationRequested: false } && _requestedGraphs == desired) return;
        _requestedGraphs = desired;
        _graphRequest?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_viewModel.ProjectToken);
        _graphRequest = request;
        var token = request.Token;
        try
        {
            if (!_refreshGraph && !GraphOpen)
            {
                await _viewModel.SelectionQuiet.WaitAsync(token);
                if (selected != _viewModel.SelectedGraph || _graphClosed) return;
            }
            bool refresh = _refreshGraph;
            _refreshGraph = false;
            var snapshot = await reader.ReadAsync(refresh);
            token.ThrowIfCancellationRequested();
            GraphRetry.Visibility = GraphOverviewRetry.Visibility = Visibility.Collapsed;
            GraphHint.Visibility = GraphOverviewHint.Visibility = Visibility.Visible;
            bool focusOnOpen = _mainState?.Scope != opened;
            if (opened is { Center: long returningId } && _returningLocal &&
                (!snapshot.Nodes.TryGetValue(returningId, out var returning) || returning.Guid != opened.Value.Guid))
            {
                CloseGraph();
                return;
            }
            if (Snapshot != snapshot)
            {
                SaveGraphViews();
                Graphs.Invalidate(snapshot);
                _mainState = _miniState = null;
                _mirroring = false;
            }
            if (opened is GraphScope missing && missing.Center is long center &&
                (!snapshot.Nodes.TryGetValue(center, out var current) || current.Guid != missing.Guid))
            {
                _mainGraph.Visibility = Visibility.Hidden;
                GraphHint.Text = reader.HasChanges ? "正在加载…" : "中心记录已失效，请返回记录。";
            }
            else if (opened is GraphScope scope)
            {
                var state = Graphs.Get(scope);
                if (_mainState == state && state.Projection is not null && !_mainGraph.IsVisible)
                {
                    _mainGraph.Visibility = Visibility.Visible;
                    GraphHint.Text = GraphMessage(state.Projection);
                    _returningLocal = false;
                }
                if (_mainState != state || state.Projection is null)
                {
                    GraphTitle.Text = scope.Title;
                    GraphHint.Text = "正在加载…";
                    if (_mainState is not null) _mainGraph.SaveView(_mainState);
                    if (!_mirroring && _miniState == state) _miniGraph.SaveView(state);
                    _mainState = null;
                    _mirroring = false;
                    _mainGraph.Visibility = Visibility.Hidden;
                    bool resume = state.Projection is null || state.Positions.Count == 0;
                    var projection = await ProjectAsync(state, snapshot, token);
                    await _mainGraph.SetProjectionAsync(projection, state, resume, token);
                    token.ThrowIfCancellationRequested();
                    _mainState = state;
                    _returningLocal = false;
                    _mainGraph.Visibility = Visibility.Visible;
                    if (scope.Center is long id) GraphTitle.Text += " · " + snapshot.Nodes[id].Name;
                    GraphTitle.ToolTip = $"{projection.Nodes.Count} 条记录，{projection.Edges.Count} 条关系";
                    GraphHint.Text = GraphMessage(projection);
                    if (focusOnOpen && GraphWorkspace.IsVisible && !GraphPopup.IsOpen && !LocalGraphPopup.IsOpen && !_miniGraph.IsKeyboardFocusWithin) _mainGraph.Focus();
                }
            }
            if (!preview || !GraphOverviewArea.IsVisible) return;
            // 新建记录的选择可能先于合并读取到达。等待新快照，不展示上一条记录的图。
            if (selected.Center is long idSelected && (!snapshot.Nodes.TryGetValue(idSelected, out var node) || node.Guid != selected.Guid))
            {
                if (_miniState is not null) _miniGraph.SaveView(_miniState);
                _miniState = null;
                _mirroring = false;
                _miniGraph.Visibility = Visibility.Hidden;
                GraphOverviewHint.Text = reader.HasChanges ? "正在加载…" : "中心记录已失效";
                return;
            }
            var overview = Graphs.Get(selected);
            if (_miniState == overview && overview.Projection is not null && _mirroring == (_mainState == overview))
            {
                _miniGraph.Visibility = Visibility.Visible;
                return;
            }
            if (_miniState is not null && _miniState != _mainState) _miniGraph.SaveView(_miniState);
            _miniState = null;
            _miniGraph.Visibility = Visibility.Hidden;
            GraphOverviewHint.Text = "正在加载…";
            bool refine = overview.Projection is null || overview.Positions.Count == 0;
            var projected = await ProjectAsync(overview, snapshot, token);
            _mirroring = _mainState == overview;
            if (_mirroring) _miniGraph.Mirror(_mainGraph, overview);
            else await _miniGraph.SetProjectionAsync(projected, overview, refine, token);
            token.ThrowIfCancellationRequested();
            _miniState = overview;
            _miniGraph.Visibility = Visibility.Visible;
            GraphOverviewHint.Text = GraphMessage(projected);
            GraphOverviewTitle.ToolTip = $"{projected.Nodes.Count} 条记录，{projected.Edges.Count} 条关系";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            GraphHint.Visibility = GraphOverviewHint.Visibility = Visibility.Collapsed;
            _miniGraph.Visibility = VisibleIf(_miniState?.Scope == selected);
            GraphRetry.ToolTip = GraphOverviewRetry.ToolTip = FailureText.Describe(ex);
            GraphRetry.Visibility = VisibleIf(opened.HasValue);
            GraphOverviewRetry.Visibility = VisibleIf(preview);
        }
        finally
        {
            if (_graphRequest == request) _graphRequest = null;
        }
    }

    private static string GraphMessage(RelationGraphProjection projection) =>
        projection.Nodes.Count == 0 ? "没找到匹配的记录" : projection.Edges.Count == 0 ? "暂无关系" : "";

    private async Task<RelationGraphProjection> ProjectAsync(WorkspaceGraphState state, RelationGraphSnapshot snapshot, CancellationToken token)
    {
        if (state.Projection is not null) return state.Projection;
        var (scope, depth) = (state.Scope, Graphs.LocalDepth);
        var result = await Task.Run(() => scope.Project(snapshot, depth, token), token);
        token.ThrowIfCancellationRequested();
        return state.Projection = result;
    }

    private void MirrorGraph()
    {
        if (_mirroring && _miniState == _mainState && _mainState is not null)
            _miniGraph.Mirror(_mainGraph);
    }

    private bool SharedLocal => _mirroring && _miniState == _mainState && _miniState?.Scope.Center.HasValue == true;

    private void MirrorSidebar()
    {
        if (SharedLocal) _mainGraph.Mirror(_miniGraph);
    }

    private void PauseSidebar()
    {
        if (SharedLocal) _miniGraph.StopMotion();
    }

    private void PauseMain()
    {
        if (SharedLocal) _mainGraph.StopMotion();
    }

    private void OnGraphAreaWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_viewModel.SelectedGraph.Center.HasValue || (e.Source != _miniGraph && !_miniGraph.IsMouseOver))
            OnNavTreePreviewMouseWheel(sender, e);
    }

    private void OnExpandGraph(object sender, RoutedEventArgs e) => OpenGraph(_viewModel.SelectedGraph);
    private GraphScope? _returnFromGlobal;
    private bool _returningLocal;
    private void OnGlobalGraphClick(object sender, RoutedEventArgs e) => ToggleGlobalGraph();

    private void ToggleGlobalGraph()
    {
        if (!_viewModel.IsGlobalGraphOpen || _workspacePage != WorkspacePage.Files)
        {
            if (!_viewModel.IsGlobalGraphOpen)
            {
                _returnFromGlobal = Graphs.OpenScope;
                if (SharedLocal) _miniGraph.SaveView(_miniState!);
            }
            OpenGraph(default);
            return;
        }

        var previous = _returnFromGlobal;
        _returnFromGlobal = null;
        if (previous is GraphScope { Center: long id } local &&
            (Snapshot is null || Snapshot.Nodes.TryGetValue(id, out var record) && record.Guid == local.Guid))
        {
            _returningLocal = true;
            OpenGraph(local);
            return;
        }
        CloseGraph();
    }

    private void OnGraphBack(object sender, RoutedEventArgs e) => CloseGraph();

    private void OpenGraph(GraphScope scope)
    {
        LocalGraphPopup.IsOpen = false;
        if (Graphs.OpenScope != scope)
        {
            _graphRequest?.Cancel();
            GraphPopup.IsOpen = false;
            GraphTitle.Text = scope.Title;
            _viewModel.SetGraphScope(scope);
            // Resolve the toolbar height before the first layout of the restored host.
            LocalGraphTools.Visibility = VisibleIf(scope.Center.HasValue);
            GraphTools.Visibility = VisibleIf(!scope.Center.HasValue);
            if (!scope.Center.HasValue) _viewModel.StatusText = string.Empty;
            _mainGraph.Visibility = Visibility.Hidden;
            GraphHint.Text = "正在加载…";
        }
        _workspacePage = WorkspacePage.Files;
        ApplyPaneVisibility();
        _mainGraph.Focus();
    }

    private void CloseGraph()
    {
        _returnFromGlobal = null;
        _returningLocal = false;
        _mainGraph.SuspendForReturn();
        _graphRequest?.Cancel();
        GraphPopup.IsOpen = LocalGraphPopup.IsOpen = false;
        if (SharedLocal) _miniGraph.SaveView(_miniState!);
        if (_mainState is not null) _mainGraph.SaveView(_mainState);
        _mainState = null;
        _viewModel.SetGraphScope(null);
        _workspacePage = WorkspacePage.Files;
        ApplyPaneVisibility();
        // 背景接收快捷键，不改变表格当前行或滚动位置。
        WindowSurface.Focus();
    }

    private async void OnGraphNode(RelationGraphNode node) => await NavigateGraphAsync(node);

    private async void OnSidebarNode(RelationGraphNode node) => await NavigateGraphAsync(node, sidebar: true);

    private async Task NavigateGraphAsync(RelationGraphNode node, bool sidebar = false)
    {
        var source = sidebar ? _miniState : _mainState;
        if (_graphNavigating || source is null || (sidebar && !source.Scope.Center.HasValue)) return;
        var hint = sidebar ? GraphOverviewHint : GraphHint;
        _graphNavigating = true;
        try
        {
            await SavePendingProjectEditsAsync();
            if (_graphClosed || source != (sidebar ? _miniState : _mainState) ||
                (sidebar && source.Scope != _viewModel.SelectedGraph)) return;
            if (!await _viewModel.TryNavigateToObjectAsync(node.ObjectId, node.Guid, node.Name))
            {
                hint.Text = _viewModel.StatusText + " 请在全局关系图中刷新。";
                return;
            }
            if (_graphClosed) return;
            CloseGraph();
            ApplyActiveSelection(keepMultiple: false);
        }
        catch (Exception ex)
        {
            if (!_graphClosed) hint.Text = FailureText.Describe(ex);
        }
        finally { _graphNavigating = false; }
    }

    private void OnLocalOptions(object sender, RoutedEventArgs e)
    {
        var scope = sender == MiniGraphTools ? _viewModel.SelectedGraph : Graphs.OpenScope;
        if (scope?.Center is null) return;
        GraphPopup.IsOpen = false;
        LocalGraphPopup.PlacementTarget = (UIElement)sender;
        GraphDepth.SelectedIndex = Graphs.LocalDepth - 1;
        LocalGraphPopup.IsOpen = true;
    }

    private void OnLocalDepthChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!LocalGraphPopup.IsOpen || GraphDepth.SelectedIndex < 0 || GraphDepth.SelectedIndex + 1 == Graphs.LocalDepth) return;
        LocalGraphPopup.IsOpen = false;
        RebuildGraphs(null);
        Graphs.SetLocalDepth(GraphDepth.SelectedIndex + 1);
    }

    private void OnGraphReset(object sender, RoutedEventArgs e)
    {
        var scope = sender == LocalGraphFit && LocalGraphPopup.PlacementTarget == MiniGraphTools
            ? _viewModel.SelectedGraph : Graphs.OpenScope;
        GraphPopup.IsOpen = LocalGraphPopup.IsOpen = false;
        if (scope is not GraphScope current || (sender == LocalGraphFit) != current.Center.HasValue) return;
        RebuildGraphs(current);
        var state = Graphs.Get(current);
        state.Rearranging = true;
        state.Positions.Clear();
        state.Camera = state.SidebarCamera = null;
        state.Projection = null;
    }

    // 改深度时更新所有局部图，适应画布时仅重排当前图及其镜像。
    private void RebuildGraphs(GraphScope? only)
    {
        _graphRequest?.Cancel();
        bool Rebuild(WorkspaceGraphState? graph) => graph is not null &&
            (only is null ? graph.Scope.Center.HasValue : graph.Scope == only);
        if (Rebuild(_miniState))
        {
            _miniGraph.SaveView(_miniState!);
            _miniState = null;
            _miniGraph.Visibility = Visibility.Hidden;
            _mirroring = false;
        }
        if (Rebuild(_mainState))
        {
            _mainGraph.SaveView(_mainState!);
            _mainState = null;
            _mainGraph.Visibility = Visibility.Hidden;
        }
        QueueGraphUpdate();
    }

    private void OnRefreshGraph(object sender, RoutedEventArgs e)
    {
        GraphPopup.IsOpen = LocalGraphPopup.IsOpen = false;
        _refreshGraph = true;
        QueueGraphUpdate();
    }
}
