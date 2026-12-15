using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using SciFile.App.ViewModels;

namespace SciFile.App;

public partial class MainWindow
{
    private sealed class RecordsView(ContentControl host, Grid root, ListBox grid, DataGrid details, RecordPaneState pane)
    {
        public ContentControl Host { get; } = host;
        public Grid Root { get; } = root;
        public ListBox Grid { get; } = grid;
        public DataGrid Details { get; } = details;
        public RecordPaneState Pane { get; } = pane;
        public Selector Selector => Pane.IsGridView ? Grid : Details;
        public DataGridColumn Name { get; } = details.Columns[0];
        public DataGridColumn Type { get; } = details.Columns[1];
        public DataGridColumn Size { get; } = details.Columns[2];
        public DataGridColumn Status { get; } = details.Columns[3];
        public DataGridColumn Summary { get; } = details.Columns[4];
        public DataGridColumn CreatedTime { get; } = details.Columns[5];
        public DataGridColumn ModifiedTime { get; } = details.Columns[6];
        public FileItemViewModel? SelectionAnchor { get; set; }
        public Dictionary<string, double> ColumnWidths { get; } = new();
        public Dictionary<DataGridColumn, double>? ResizeStart { get; set; }
        public bool ScrollingUp { get; set; }
        public bool ColumnsPending { get; set; }
        public bool Extending { get; set; }
    }

    private const double RecordsSplitterSize = 8;
    private const double MinimumRecordsWidth = 320;
    private const double MinimumRecordsHeight = 180;
    private readonly List<RecordsView> _recordsViews = [];
    private bool _activatingRecords;
    private bool _showingRecordSplit;
    private RecordSplitMode _displayedSplit;
    private RecordsView ActiveRecords => _recordsViews.Single(view => ReferenceEquals(view.Pane, _viewModel.ActiveRecordPane));
    private ListBox FileGridListBox => ActiveRecords.Grid;
    private DataGrid FileTableGrid => ActiveRecords.Details;
    private DataGridColumn NameColumn => ActiveRecords.Name;
    private DataGridColumn SummaryColumn => ActiveRecords.Summary;
    private DataGridColumn CreatedTimeColumn => ActiveRecords.CreatedTime;
    private DataGridColumn ModifiedTimeColumn => ActiveRecords.ModifiedTime;

    private void InitializeRecordsViews()
    {
        var panes = _viewModel.RecordPanes.ToArray();
        BindRecordsView(PrimaryRecordsHost, panes[0]);
        if (panes.Length == 2) BindRecordsView(SecondaryRecordsHost, panes[1]);
        ApplyRecordSplitLayout();
    }

    private void BindRecordsView(ContentControl host, RecordPaneState pane)
    {
        host.DataContext = pane;
        host.ApplyTemplate();
        var template = host.Template;
        var view = new RecordsView(host, (Grid)template.FindName("RecordsSurface", host),
            (ListBox)template.FindName("FileGridListBox", host), (DataGrid)template.FindName("FileTableGrid", host), pane);
        _recordsViews.Add(view);
        view.Details.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnDetailsResizeStarted), true);
        view.Details.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnDetailsResizeCompleted), true);
        view.Pane.PropertyChanged += OnDetailsRowsChanged;
        UpdateDetailsNameWidth(view);
        host.PreviewMouseDown += OnRecordsHostMouseDown;
        host.PreviewGotKeyboardFocus += OnRecordsHostKeyboardFocus;
        foreach (Selector selector in new Selector[] { view.Grid, view.Details })
        {
            selector.AddHandler(ScrollBar.ScrollEvent, new ScrollEventHandler(OnRecordsScrollBarScroll), true);
            if (selector.ContextMenu is { } menu) menu.DataContext = _viewModel;
        }
        view.Grid.Loaded += OnThumbnailGridLoaded;
        view.Grid.IsVisibleChanged += OnThumbnailGridVisibilityChanged;
    }

    private void ReleaseRecordsViews()
    {
        CaptureRecordsScroll();
        foreach (var view in _recordsViews)
        {
            view.Details.RemoveHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnDetailsResizeStarted));
            view.Details.RemoveHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnDetailsResizeCompleted));
            view.Pane.PropertyChanged -= OnDetailsRowsChanged;
            view.Grid.Loaded -= OnThumbnailGridLoaded;
            view.Grid.IsVisibleChanged -= OnThumbnailGridVisibilityChanged;
            view.Host.PreviewMouseDown -= OnRecordsHostMouseDown;
            view.Host.PreviewGotKeyboardFocus -= OnRecordsHostKeyboardFocus;
            foreach (Selector selector in new Selector[] { view.Grid, view.Details })
            {
                selector.RemoveHandler(ScrollBar.ScrollEvent, new ScrollEventHandler(OnRecordsScrollBarScroll));
                if (selector.ContextMenu is { } menu) menu.DataContext = null;
            }
            view.Host.DataContext = null;
        }
    }

    private RecordsView? RecordsAt(object? source) => _recordsViews.FirstOrDefault(view =>
        ReferenceEquals(view.Grid, source) || ReferenceEquals(view.Details, source) ||
        ReferenceEquals(view.Root, source) || ReferenceEquals(view.Host, source));

    private void OnRecordSplitMenuOpened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.Source) || sender is not MenuItem menu) return;
        foreach (MenuItem item in menu.Items.OfType<MenuItem>())
            item.IsChecked = Equals(item.Tag, _viewModel.RecordSplit.ToString());
    }

    private async void OnRecordSplitMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse(tag, out RecordSplitMode mode))
            await SetRecordSplitAsync(mode);
    }

    internal async Task SetRecordSplitAsync(RecordSplitMode mode)
    {
        if (mode == _viewModel.RecordSplit) return;
        CaptureRecordsScroll();
        _viewModel.RecordSplit = mode;
        RecordPaneState? added = null;
        if (mode != RecordSplitMode.Single && _recordsViews.Count == 1)
        {
            added = _viewModel.GetCompanionPane();
            BindRecordsView(SecondaryRecordsHost, added);
            foreach (var (key, width) in _recordsViews[0].ColumnWidths)
                _recordsViews[1].ColumnWidths[key] = width;
            RebuildDynamicTableColumns(_viewModel.ActiveTableFields);
        }
        ApplyRecordSplitLayout();
        RestoreRecordsScroll();
        if (added is not null) await _viewModel.LoadRecordPaneAsync(added);
    }

    private void OnRecordsHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_recordsViews.Count == 0) return;
        bool changed = ApplyRecordSplitLayout();
        if (changed) RestoreRecordsScroll();
    }

    private bool ApplyRecordSplitLayout()
    {
        Point origin = WorkspaceRecords.TranslatePoint(new Point(), this);
        var bounds = new Size(
            Math.Max(0, Math.Min(WorkspaceRecords.ActualWidth, ActualWidth - origin.X)),
            Math.Max(0, Math.Min(WorkspaceRecords.ActualHeight, ActualHeight - origin.Y)));
        var mode = _viewModel.RecordSplit;
        bool vertical = mode == RecordSplitMode.Stacked;
        double length = vertical ? bounds.Height : bounds.Width;
        double minimum = vertical ? MinimumRecordsHeight : MinimumRecordsWidth;
        bool show = mode != RecordSplitMode.Single && _recordsViews.Count == 2 &&
            length >= 2 * minimum + RecordsSplitterSize &&
            (vertical ? bounds.Width >= MinimumRecordsWidth : bounds.Height >= MinimumRecordsHeight);
        bool changed = _showingRecordSplit != show || _displayedSplit != mode;
        if (changed) CaptureRecordsScroll();
        _showingRecordSplit = show;
        _displayedSplit = mode;

        double available = Math.Max(1, length - RecordsSplitterSize);
        double ratio = vertical ? _viewModel.StackedRatio : _viewModel.SideBySideRatio;
        if (show) ratio = Math.Clamp(ratio, minimum / available, 1 - minimum / available);
        var start = new GridLength(ratio, GridUnitType.Star);
        var end = new GridLength(1 - ratio, GridUnitType.Star);
        var divider = new GridLength(RecordsSplitterSize);
        var zero = new GridLength(0);
        var full = new GridLength(1, GridUnitType.Star);
        var columns = WorkspaceRecords.ColumnDefinitions;
        var rows = WorkspaceRecords.RowDefinitions;
        columns[0].Width = show && !vertical ? start : full;
        columns[1].Width = show && !vertical ? divider : zero;
        columns[2].Width = show && !vertical ? end : zero;
        rows[0].Height = show && vertical ? start : full;
        rows[1].Height = show && vertical ? divider : zero;
        rows[2].Height = show && vertical ? end : zero;
        columns[0].MinWidth = columns[2].MinWidth = show && !vertical ? minimum : 0;
        rows[0].MinHeight = rows[2].MinHeight = show && vertical ? minimum : 0;

        var current = ActiveRecords;
        // A drag changes only the two star lengths. The viewport-change event
        // refreshes thumbnails when the visible range actually changes.
        if (!changed && show && current.Pane.IsActive &&
            Grid.GetColumn(ActivePaneMark) == Grid.GetColumn(current.Host) &&
            Grid.GetRow(ActivePaneMark) == Grid.GetRow(current.Host)) return false;
        for (int i = 0; i < _recordsViews.Count; i++)
        {
            var view = _recordsViews[i];
            bool active = ReferenceEquals(view, current);
            Controls.ThumbnailImage.SetSplit(view.Grid, show && !vertical);
            view.Pane.IsActive = active;
            view.Host.Visibility = VisibleIf(show || active);
            Grid.SetColumn(view.Host, show && !vertical ? i * 2 : 0);
            Grid.SetRow(view.Host, show && vertical ? i * 2 : 0);
        }
        ActivePaneMark.Visibility = VisibleIf(show);
        Grid.SetRow(ActivePaneMark, Grid.GetRow(current.Host));
        Grid.SetColumn(ActivePaneMark, Grid.GetColumn(current.Host));
        RecordsSplitter.Visibility = VisibleIf(show);
        RecordsSplitter.ResizeDirection = vertical ? GridResizeDirection.Rows : GridResizeDirection.Columns;
        Grid.SetRow(RecordsSplitter, vertical ? 1 : 0);
        Grid.SetColumn(RecordsSplitter, vertical ? 0 : 1);
        QueueThumbnailViewportUpdate();
        return changed;
    }

    private void OnRecordsSplitterDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_displayedSplit == RecordSplitMode.Stacked)
        {
            var rows = WorkspaceRecords.RowDefinitions;
            double total = rows[0].ActualHeight + rows[2].ActualHeight;
            if (total > 0) _viewModel.StackedRatio = rows[0].ActualHeight / total;
        }
        else
        {
            var cols = WorkspaceRecords.ColumnDefinitions;
            double total = cols[0].ActualWidth + cols[2].ActualWidth;
            if (total > 0) _viewModel.SideBySideRatio = cols[0].ActualWidth / total;
        }
    }

    private void CaptureRecordsScroll()
    {
        foreach (var view in _recordsViews.Where(view => view.Host.IsVisible))
        {
            if (FindVisualChild<ScrollViewer>(view.Selector) is not { } scroll) continue;
            var offset = new Point(scroll.HorizontalOffset, scroll.VerticalOffset);
            if (view.Pane.IsGridView) view.Pane.GridScroll = offset;
            else view.Pane.DetailsScroll = offset;
        }
    }

    private void RestoreRecordsScroll()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            foreach (var view in _recordsViews.Where(view => view.Host.IsVisible))
            {
                if (FindVisualChild<ScrollViewer>(view.Selector) is not { } scroll) continue;
                Point offset = view.Pane.IsGridView ? view.Pane.GridScroll : view.Pane.DetailsScroll;
                scroll.ScrollToHorizontalOffset(offset.X);
                scroll.ScrollToVerticalOffset(offset.Y);
            }
        }));
    }

    private async Task<bool> ActivateRecordsAsync(RecordsView view)
    {
        if (ReferenceEquals(view, ActiveRecords)) return true;
        if (_activatingRecords || _recordDrag is not null || _handlingWorkspaceDrop) return false;
        _activatingRecords = true;
        try
        {
            await SavePendingProjectEditsAsync();
            CaptureRecordsScroll();
            _viewModel.ActivateRecordPane(view.Pane);
            ApplyRecordSplitLayout();
            ApplyTableColumnOptions();
            UpdateTableSortHeaders();
            RestoreRecordsScroll();
            return true;
        }
        catch (Exception ex)
        {
            _viewModel.StatusText = Presentation.FailureText.Describe(ex);
            return false;
        }
        finally { _activatingRecords = false; }
    }

    private async void OnRecordsHostMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (RecordsAt(sender) is not { } view || ReferenceEquals(view, ActiveRecords) || _recordDrag is not null) return;
        if (TryPressRecord(view.Selector, e, out _)) return;
        var activation = ActivateRecordsAsync(view);
        if (activation.IsCompletedSuccessfully && activation.Result) return;
        e.Handled = true;
        if (!await activation || e.OriginalSource is not DependencyObject hit) return;
        if (TryGetListRowTarget(view.Selector, hit, out var item, out var container))
        {
            view.Selector.SelectedItem = item;
            FocusListTarget(view.Selector, container, hit);
        }
        if (e.ChangedButton == MouseButton.Right && view.Selector.ContextMenu is { } menu)
        {
            menu.PlacementTarget = view.Selector;
            ConfigureFileMenu(menu);
            menu.IsOpen = true;
        }
    }

    private async void OnRecordsHostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (RecordsAt(sender) is not { } view || ReferenceEquals(view, ActiveRecords) || _recordDrag is not null) return;
        var activation = ActivateRecordsAsync(view);
        if (activation.IsCompletedSuccessfully && activation.Result) return;
        e.Handled = true;
        if (await activation && e.NewFocus is { } target) Keyboard.Focus(target);
    }
}
