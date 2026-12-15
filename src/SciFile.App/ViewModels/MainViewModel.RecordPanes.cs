using SciFile.Core.Domain;

namespace SciFile.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly RecordPaneState _primaryRecordPane = new();
    private RecordPaneState? _secondRecordPane;
    private RecordPaneState? _activeRecordPane;
    internal RecordSplitMode RecordSplit { get; set; }
    internal double StackedRatio { get; set; } = .5;
    internal double SideBySideRatio { get; set; } = .5;
    internal RecordPaneState ActiveRecordPane => _activeRecordPane ?? _primaryRecordPane;
    internal IEnumerable<RecordPaneState> RecordPanes => _secondRecordPane is null
        ? [_primaryRecordPane] : [_primaryRecordPane, _secondRecordPane];

    internal RecordPaneState GetCompanionPane()
    {
        if (_secondRecordPane is not null) return _secondRecordPane;
        _secondRecordPane = new RecordPaneState
        {
            Navigation = CaptureNavigation() with { SelectedId = null },
            IsGridView = IsGridView
        };
        return _secondRecordPane;
    }

    internal Task LoadRecordPaneAsync(RecordPaneState pane) => LoadFilesAsync(pane: pane);

    internal void ActivateRecordPane(RecordPaneState pane)
    {
        RecordPaneState previous = ActiveRecordPane;
        if (ReferenceEquals(previous, pane)) return;
        previous.Navigation = CaptureNavigation();
        previous.SelectedId = SelectedItem?.ObjectId;
        previous.Selection = SelectedItems.Select(r => r.ObjectId).ToArray();

        _activeRecordPane = pane;
        if (pane.Navigation is { } navigation) ApplyNavigation(navigation);
        IsGridView = pane.IsGridView;
        PublishPane(pane);
        StatusText = pane.Status;
        RaiseNavigation();
        RememberNavigation();
        OnPropertyChanged(nameof(ActiveRecordPane));
    }

    private void PublishPane(RecordPaneState pane)
    {
        if (!ReferenceEquals(pane, ActiveRecordPane)) return;
        Items = pane.Items;
        OnPropertyChanged(nameof(TableRows));
        HasMoreItems = pane.HasMore;
        HasPreviousItems = pane.HasPrevious;
        IsListLoading = pane.IsListLoading;
        IsListEmpty = pane.IsListEmpty;
        ResultSummary = pane.ResultSummary;
        SelectedItems.Clear();
        var selected = pane.Selection.ToHashSet();
        if (selected.Count > 0) SelectedItems.AddRange(pane.Items.Where(row => selected.Contains(row.ObjectId)));
        var next = pane.Items.FirstOrDefault(row => row.ObjectId == pane.SelectedId);
        bool unchanged = ReferenceEquals(next, SelectedItem);
        SelectedItem = next;
        SelectionRestorationRequested?.Invoke(pane.Selection);
        if (unchanged) NotifySelectionChanged();
        RaiseEmptyStateChanged();
    }

    private void SetPaneLoading(RecordPaneState pane, bool loading)
    {
        pane.IsListLoading = loading;
        if (ReferenceEquals(pane, ActiveRecordPane)) IsListLoading = loading;
    }
}
