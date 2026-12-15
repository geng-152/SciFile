using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using SciFile.App.Presentation;
using SciFile.Core.Domain;
using SciFile.Core.Services;

namespace SciFile.App.ViewModels;

internal enum RecordSplitMode { Single, SideBySide, Stacked }

internal sealed record BrowseNavigationState(
    long? RootId, long? CollectionId, bool Trash, bool Missing, bool Favorites,
    string Query, BrowseFilter Filter, long? SelectedId, AppliedFieldFilter[] AppliedFilters, string RelatedLabel);

public sealed partial class RecordPaneState : ObservableObject
{
    [ObservableProperty] private ObservableCollection<FileItemViewModel> _items = new();
    [ObservableProperty] private bool _isGridView;
    [ObservableProperty] private bool _isListLoading;
    [ObservableProperty] private bool _isListEmpty;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private ObservableCollection<FileItemViewModel>? _detailsRows;
    public ObservableCollection<FileItemViewModel> TableRows => DetailsRows ?? Items;
    partial void OnItemsChanged(ObservableCollection<FileItemViewModel> value) => OnPropertyChanged(nameof(TableRows));
    partial void OnDetailsRowsChanged(ObservableCollection<FileItemViewModel>? value) => OnPropertyChanged(nameof(TableRows));

    internal BrowseNavigationState? Navigation { get; set; }
    internal NavigationHistoryService<BrowseNavigationState> History { get; } = new();
    internal bool RestoringNavigation { get; set; }
    internal CancellationTokenSource? Request { get; private set; }
    internal int Version { get; private set; }
    internal int Offset { get; set; }
    internal int StartOffset { get; set; }
    internal long[] OrderedIds { get; set; } = [];
    internal bool HasMore { get; set; }
    internal bool HasPrevious { get; set; }
    internal long? RefreshAnchor { get; set; }
    internal long? SelectedId { get; set; }
    internal long[] Selection { get; set; } = [];
    internal string ResultSummary { get; set; } = string.Empty;
    internal string Status { get; set; } = string.Empty;
    internal Point GridScroll { get; set; }
    internal Point DetailsScroll { get; set; }
    internal HashSet<string> ManualBranches { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal DetailsSession? Details { get; set; }

    internal CancellationToken BeginRequest(CancellationToken lifetime)
    {
        CancelRequest();
        Request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Version++;
        IsListLoading = true;
        return Request.Token;
    }

    internal void CancelRequest()
    {
        Request?.Cancel();
        Request?.Dispose();
        Request = null;
    }
}

internal sealed class DetailsSession(DetailsTree tree, bool autoExpand, HashSet<string> toggled)
{
    public DetailsTree Tree { get; } = tree;
    public bool AutoExpand { get; } = autoExpand;
    public HashSet<string> Toggled { get; } = toggled;
    public required DetailsIndex Index { get; init; }
    public List<DetailsEntry> Entries => Index.Rows;
    public int MaxDepth { get; set; }
    public Dictionary<DetailsBranch, FileItemViewModel> LoadedFolders { get; } = [];
    public Dictionary<long, FileItemViewModel> LoadedRecords { get; } = [];
    public int Start { get; set; }
    public int End { get; set; }
}
