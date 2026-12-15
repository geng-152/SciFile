using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using SciFile.App.Presentation;

namespace SciFile.App;

public partial class MainWindow
{
    private enum WorkspacePage { Files, Navigation, Details }

    private WorkspaceMode _workspaceMode = WorkspaceMode.Wide;
    private WorkspacePage _workspacePage;
    private double _leftPreference = double.NaN;
    private double _rightPreference = double.NaN;
    private double _paneDragStartWidth;

    private System.Windows.Threading.DispatcherOperation? _splitLayout;
    private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (FileWorkspace is not null && CompactFilterBack is not null) ApplyPaneVisibility();
        if (_recordsViews.Count > 1 && _splitLayout?.Status != System.Windows.Threading.DispatcherOperationStatus.Pending)
            _splitLayout = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (IsLoaded && ApplyRecordSplitLayout()) RestoreRecordsScroll();
            }));
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateSplitterPixel(newDpi);
        UpdatePreviewImageSize(newDpi);
        ApplyNativeFramePalette();
    }

    private void UpdatePreviewImageSize(DpiScale dpi)
    {
        if (SelectedPreviewImage is null) return;

        if (_viewModel.PreviewDisplayAtNativeSize && _viewModel.PreviewImage is { } image)
        {
            SelectedPreviewImage.MaxWidth = image.PixelWidth / dpi.DpiScaleX;
            SelectedPreviewImage.MaxHeight = Math.Min(240, image.PixelHeight / dpi.DpiScaleY);
        }
        else
        {
            SelectedPreviewImage.MaxWidth = double.PositiveInfinity;
            SelectedPreviewImage.MaxHeight = 240;
        }
    }

    private void UpdateSplitterPixel(DpiScale dpi)
    {
        LeftPaneSplitter.Tag = 1 / dpi.DpiScaleX;
        RightPaneSplitter.Tag = 1 / dpi.DpiScaleX;
        LeftRailSeam.Width = 1 / dpi.DpiScaleX;
        RightRailSeam.Width = 1 / dpi.DpiScaleX;
        ChromeSeam.Height = 1 / dpi.DpiScaleY;
        StatusSeam.Height = 1 / dpi.DpiScaleY;
    }

    private void ApplyPaneVisibility()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double width = WindowSurface.ActualWidth > 0 ? WindowSurface.ActualWidth : Width;
        double height = WindowSurface.ActualHeight > 0 ? WindowSurface.ActualHeight : Height;
        if (PresentationSource.FromVisual(this) is HwndSource frame && GetClientRect(frame.Handle, out var client))
        {
            width = client.Right / dpi.DpiScaleX;
            height = client.Bottom / dpi.DpiScaleY;
        }
        var layout = WorkspaceLayout.Resolve(
            width, height,
            _viewModel.IsLeftPaneVisible, _viewModel.IsRightPaneVisible, _leftPreference, _rightPreference);
        bool compact = layout.Mode == WorkspaceMode.Compact;
        if (layout.Mode != _workspaceMode)
        {
            if (compact && RightPane.IsKeyboardFocusWithin) _workspacePage = WorkspacePage.Details;
            else if (layout.Mode != WorkspaceMode.Wide && LeftPane.IsKeyboardFocusWithin) _workspacePage = WorkspacePage.Navigation;
            else _workspacePage = WorkspacePage.Files;
        }
        _workspaceMode = layout.Mode;

        bool navigationPage = layout.Mode != WorkspaceMode.Wide && _workspacePage == WorkspacePage.Navigation;
        bool detailsPage = compact && _workspacePage == WorkspacePage.Details;
        Grid.SetColumn(LeftPane, navigationPage ? 2 : 0);
        Grid.SetColumn(RightPane, detailsPage ? 2 : 4);
        Grid.SetRowSpan(LeftPane, navigationPage ? 2 : 1);
        Grid.SetRowSpan(RightPane, detailsPage ? 2 : 1);
        LeftPaneColumn.Width = new GridLength(layout.Left > 0 ? layout.Left : WorkspaceLayout.PaneRailWidth);
        RightPaneColumn.Width = new GridLength(layout.Right > 0 ? layout.Right : WorkspaceLayout.PaneRailWidth);
        FilePaneColumn.MinWidth = compact ? 0 : WorkspaceLayout.MinimumFileWidth;
        MainLayout.ColumnDefinitions[1].Width = new GridLength(layout.Left > 0 ? WorkspaceLayout.SplitterWidth : 0);
        MainLayout.ColumnDefinitions[3].Width = new GridLength(layout.Right > 0 ? WorkspaceLayout.SplitterWidth : 0);
        LeftPaneSplitter.Visibility = VisibleIf(layout.Left > 0);
        RightPaneSplitter.Visibility = VisibleIf(layout.Right > 0);
        LeftRailSeam.Visibility = VisibleIf(layout.Left == 0);
        RightRailSeam.Visibility = VisibleIf(layout.Right == 0);
        LeftPane.Visibility = VisibleIf(layout.Left > 0 || navigationPage);
        RightPane.Visibility = VisibleIf(layout.Right > 0 || detailsPage);
        _viewModel.SetInspectorVisibility(RightPane.Visibility == Visibility.Visible, RightInspectorTabs.SelectedIndex == 0);
        bool showCenter = !navigationPage && !detailsPage;
        FileWorkspace.Visibility = !showCenter ? Visibility.Collapsed : GraphOpen ? Visibility.Hidden : Visibility.Visible;
        WorkspaceBackdrop.Visibility = FileWorkspace.Visibility;
        GraphWorkspace.Visibility = VisibleIf(showCenter && GraphOpen);
        if (!showCenter) GraphPopup.IsOpen = false;
        if (LocalGraphPopup.PlacementTarget?.IsVisible == false) LocalGraphPopup.IsOpen = false;
        QueueGraphUpdate();
        UpdatePaneButton(LeftPaneToggle, layout.Left > 0 || navigationPage, isLeft: true);
        UpdatePaneButton(RightPaneToggle, layout.Right > 0 || detailsPage, isLeft: false);
        // Leave room for the menu and a usable search field before aligning them in one row.
        const double minimumSearchWidth = 220;
        const double inlineMargins = 56;
        bool stackHeader = compact || width < GlobalMenu.DesiredSize.Width + minimumSearchWidth + inlineMargins;
        Grid.SetRow(GlobalMenu, stackHeader ? 1 : 0);
        Grid.SetColumnSpan(GlobalMenu, stackHeader ? 2 : 1);
        Grid.SetColumn(SearchSurface, stackHeader ? 0 : 1);
        Grid.SetColumnSpan(SearchSurface, stackHeader ? 2 : 1);
        SearchSurface.Margin = stackHeader ? new Thickness(0, 2, 0, 2) : new Thickness(16, 4, 16, 4);
        SearchBand.MinHeight = stackHeader ? 0 : 48;
        GlobalMenu.MinHeight = stackHeader ? 24 : 32;
        WorkspaceStatus.MinHeight = compact ? 24 : 28;
        BackgroundStatusSlot.Visibility = VisibleIf(!compact);
        ReadOnlyBanner.Visibility = VisibleIf(_viewModel.IsArchivedProject && !compact);
        ReadOnlyCompact.Visibility = VisibleIf(_viewModel.IsArchivedProject && compact);
        FileWorkspace.Margin = compact ? new Thickness(8, 0, 8, 2) : new Thickness(16, 8, 16, 8);
        UpdateSplitterPixel(dpi);
        ApplyTableColumnOptions();
        ArrangeWorkspaceToolbar(WorkspaceHeader.ActualWidth);
        UpdateFilterLayout();
        PreviewContentSurface.MaxHeight = MainLayout.ActualHeight <= 0 ? 240
            : Math.Clamp((MainLayout.ActualHeight - 88) * 0.45, 72, 240);
    }

    private static Visibility VisibleIf(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private static void UpdatePaneButton(Button button, bool expanded, bool isLeft)
    {
        var icon = (Path)button.Content;
        icon.RenderTransform = (isLeft == expanded) ? Transform.Identity : new ScaleTransform(-1, 1);
        string name = (expanded ? "收起" : "展开") + (isLeft ? "导航栏" : "详情栏");
        button.ToolTip = name;
        System.Windows.Automation.AutomationProperties.SetName(button, name);
    }

    private void UpdateFilterLayout()
    {
        bool compact = _workspaceMode == WorkspaceMode.Compact;
        bool filterPage = compact && _viewModel.IsFilterPanelOpen;
        CompactFilterBack.Visibility = VisibleIf(filterPage);
        WorkspaceHeading.Visibility = VisibleIf(!compact);
        AppliedFilters.Visibility = VisibleIf(!compact);
        WorkspaceSelection.Visibility = VisibleIf(!filterPage);
        WorkspaceHeader.Visibility = VisibleIf(!filterPage);
        WorkspaceRecords.Visibility = VisibleIf(!filterPage);
        Grid.SetRow(FilterPanel, filterPage ? 0 : 2);
        Grid.SetRowSpan(FilterPanel, filterPage ? 7 : 1);
        Panel.SetZIndex(FilterPanel, filterPage ? 1 : 0);
        double height = Math.Max(0, MainLayout.ActualHeight);
        FilterPanel.MaxHeight = filterPage || height == 0 ? double.PositiveInfinity
            : Math.Max(0, Math.Min(280, Math.Min(height * 0.35, height - WorkspaceHeader.ActualHeight
              - AppliedFilters.ActualHeight - WorkspaceSelection.ActualHeight - 176)));
    }

    private void OnAppliedFiltersPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (AppliedFilterScroller.ScrollableWidth <= 0 || e.Delta == 0) return;
        AppliedFilterScroller.ScrollToHorizontalOffset(AppliedFilterScroller.HorizontalOffset - e.Delta);
        e.Handled = true;
    }

    private void OnSelectionBarSizeChanged(object sender, SizeChangedEventArgs e) => UpdateSelectionActions();

    private void UpdateSelectionActions()
    {
        bool trash = _viewModel.IsTrashView;
        bool hasReplacements = !trash && _viewModel.HasSelectedReplacements;
        bool hasPendingDownstreams = !trash && _viewModel.HasMultiPendingDownstreams;
        var mode = RecordInteraction.ActionsFor(SelectionBar.ActualWidth, trash);
        bool all = mode == SelectionActions.All;
        bool primary = mode != SelectionActions.More;
        MultiKeepReplacement.Visibility = VisibleIf(hasReplacements && all);
        MultiAcknowledgeDownstreams.Visibility = VisibleIf(hasPendingDownstreams && all);
        MultiEdit.Visibility = VisibleIf(!trash && primary);
        MultiFavorite.Visibility = MultiTrash.Visibility = VisibleIf(!trash && all);
        MultiRestore.Visibility = VisibleIf(trash && primary);
        MultiDelete.Visibility = VisibleIf(trash && all);
        MultiMore.Visibility = VisibleIf(!all);
    }

    private void OnMoreSelectionActions(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { Placement = PlacementMode.Bottom, PlacementTarget = MultiMore };
        void AddHidden(Button button, RoutedEventHandler? handler = null)
        {
            if (button.Visibility == Visibility.Visible) return;
            var item = new MenuItem { Header = button.Content, Command = button.Command, IsEnabled = button.IsEnabled };
            if (handler is not null) item.Click += handler;
            menu.Items.Add(item);
        }
        if (_viewModel.IsTrashView)
        {
            AddHidden(MultiRestore);
            AddHidden(MultiDelete, OnPermanentDeleteClick);
        }
        else
        {
            if (_viewModel.HasSelectedReplacements) AddHidden(MultiKeepReplacement);
            if (_viewModel.HasMultiPendingDownstreams) AddHidden(MultiAcknowledgeDownstreams);
            AddHidden(MultiEdit, OnBatchEditClick);
            AddHidden(MultiFavorite);
            AddHidden(MultiTrash);
        }
        menu.IsOpen = true;
    }

    private void OnAppliedFiltersScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        EarlierFilters.Visibility = VisibleIf(e.HorizontalOffset > 0.5);
        LaterFilters.Visibility = VisibleIf(e.ExtentWidth - e.ViewportWidth - e.HorizontalOffset > 0.5);
    }

    private void OnViewMenuOpened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.Source)) return;
        NavigationMenu.IsChecked = LeftPane.IsVisible;
        DetailsMenu.IsChecked = RightPane.IsVisible;
        FiltersMenu.IsChecked = FilterPanel.IsVisible;
        GlobalGraphMenu.IsChecked = GraphWorkspace.IsVisible && _viewModel.IsGlobalGraphOpen;
    }

    private void ShowRecords()
    {
        _workspacePage = WorkspacePage.Files;
        if (GraphOpen) CloseGraph();
        else ApplyPaneVisibility();
    }

    private void OnRecordViewClick(object sender, RoutedEventArgs e)
    {
        ShowRecords();
        if (_workspaceMode == WorkspaceMode.Compact) _viewModel.IsFilterPanelOpen = false;
        OnChoiceMenuClick(sender, e);
    }

    private void OnFiltersMenuClick(object sender, RoutedEventArgs e) => ToggleFilters();

    private void ToggleFilters()
    {
        bool visible = FilterPanel.IsVisible;
        if (!visible) ShowRecords();
        _viewModel.IsFilterPanelOpen = !visible;
        if (visible) FilterPanelToggle.Focus();
    }

    private void OnCloseCompactFilters(object sender, RoutedEventArgs e)
    {
        _viewModel.IsFilterPanelOpen = false;
        FilterPanelToggle.Focus();
    }

    private bool ReturnToFiles()
    {
        if (GraphOpen && _workspacePage == WorkspacePage.Files)
        {
            CloseGraph();
            return true;
        }
        if (_workspacePage != WorkspacePage.Files)
        {
            _workspacePage = WorkspacePage.Files;
            ApplyPaneVisibility();
            return true;
        }
        if (_workspaceMode == WorkspaceMode.Compact && _viewModel.IsFilterPanelOpen)
        {
            _viewModel.IsFilterPanelOpen = false;
            return true;
        }
        return false;
    }

    private void OnToggleLeftPaneClick(object sender, RoutedEventArgs e)
    {
        if (_workspaceMode == WorkspaceMode.Wide) _viewModel.IsLeftPaneVisible = !_viewModel.IsLeftPaneVisible;
        else
        {
            _workspacePage = _workspacePage == WorkspacePage.Navigation ? WorkspacePage.Files : WorkspacePage.Navigation;
            ApplyPaneVisibility();
        }
    }

    private void OnToggleRightPaneClick(object sender, RoutedEventArgs e)
    {
        if (_workspaceMode != WorkspaceMode.Compact) _viewModel.IsRightPaneVisible = !_viewModel.IsRightPaneVisible;
        else
        {
            _workspacePage = _workspacePage == WorkspacePage.Details ? WorkspacePage.Files : WorkspacePage.Details;
            ApplyPaneVisibility();
        }
    }

    private void OnPaneDragStarted(object sender, DragStartedEventArgs e)
        => _paneDragStartWidth = ReferenceEquals(sender, LeftPaneSplitter) ? LeftPaneColumn.ActualWidth : RightPaneColumn.ActualWidth;

    private void OnPaneDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!e.Canceled)
        {
            if (ReferenceEquals(sender, LeftPaneSplitter))
            {
                if (LeftPaneColumn.ActualWidth < 150)
                {
                    _leftPreference = _paneDragStartWidth;
                    _viewModel.IsLeftPaneVisible = false;
                }
                else _leftPreference = LeftPaneColumn.ActualWidth;
            }
            else
            {
                if (RightPaneColumn.ActualWidth < 250)
                {
                    _rightPreference = _paneDragStartWidth;
                    _viewModel.IsRightPaneVisible = false;
                }
                else _rightPreference = RightPaneColumn.ActualWidth;
            }
        }
        ApplyPaneVisibility();
    }
}
