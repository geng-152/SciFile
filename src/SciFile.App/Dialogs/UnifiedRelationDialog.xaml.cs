using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SciFile.App.Presentation;
using SciFile.Core.Domain;
using SciFile.Core.Services;

namespace SciFile.App.Dialogs;

internal enum UnifiedRelationKind
{
    Bidirectional,
    Upstream,
    Downstream
}

internal sealed record RelationDraft(UnifiedRelationKind Kind, IReadOnlyList<long> TargetIds);

internal sealed partial class UnifiedRelationDialog : Window
{
    private sealed record KindChoice(ObjectKind? Kind, string Label);
    private sealed record Endpoint(long Id, string Name, string Context)
    {
        public string AccessibleLabel => $"{Name} · {Context}";
        public string RemoveLabel => $"移除 {AccessibleLabel}";
    }

    private readonly EntityService _entities;
    private readonly Func<RelationDraft, Task> _submit;
    private readonly string? _projectRoot;
    private readonly Endpoint _current;
    private readonly ObservableCollection<Endpoint> _chosen = [];
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private CancellationTokenSource? _searchCancellation;
    private UnifiedRelationKind _kind;
    private bool _syncingSelection;
    private bool _working;

    internal UnifiedRelationDialog(EntityService entities, ObjectRefTargetDto current,
        IReadOnlyList<ObjectRefTargetDto> peers, Func<RelationDraft, Task> submit, string? projectRoot = null)
    {
        _entities = entities;
        _submit = submit;
        _projectRoot = projectRoot;
        _current = ToEndpoint(current);
        foreach (ObjectRefTargetDto peer in peers.DistinctBy(peer => peer.ObjectId))
            _chosen.Add(ToEndpoint(peer));

        InitializeComponent();
        CurrentRecord.Content = _current;
        SelectedTargets.ItemsSource = _chosen;
        KindFilter.ItemsSource = new[] { new KindChoice(null, "全部类型"), new KindChoice(ObjectKind.File, "文件") }
            .Concat(ObjectKindHelper.VirtualEntityKinds.Select(kind => new KindChoice(kind, ObjectKindHelper.ToDisplayLabel(kind))))
            .ToArray();
        KindFilter.SelectedIndex = 0;

        Ordinary.Checked += (_, _) => SetRelationKind(UnifiedRelationKind.Bidirectional);
        Source.Checked += (_, _) => SetRelationKind(UnifiedRelationKind.Upstream);
        Output.Checked += (_, _) => SetRelationKind(UnifiedRelationKind.Downstream);
        SaveButton.Click += async (_, _) => await SaveAsync();
        Closing += (_, e) => e.Cancel = _working;
        Closed += (_, _) => StopSearch();
        Loaded += (_, _) =>
        {
            if (_chosen.Count == 0)
                SearchBox.Focus();
            else
                Ordinary.Focus();
            ScheduleSearch();
        };
        SearchBox.TextChanged += (_, _) => ScheduleSearch();
        SearchBox.PreviewKeyDown += OnSearchKeyDown;
        KindFilter.SelectionChanged += (_, _) => ScheduleSearch();
        CandidateList.SelectionChanged += (_, e) =>
        {
            if (_syncingSelection) return;
            foreach (Endpoint row in e.RemovedItems.OfType<Endpoint>())
            {
                if (_chosen.FirstOrDefault(peer => peer.Id == row.Id) is { } chosen)
                    _chosen.Remove(chosen);
            }
            foreach (Endpoint row in e.AddedItems.OfType<Endpoint>())
                _chosen.Add(row);
            UpdateSelection();
        };
        _searchDelay.Tick += async (_, _) =>
        {
            _searchDelay.Stop();
            await SearchAsync();
        };
        SetRelationKind(UnifiedRelationKind.Bidirectional);
    }

    private Endpoint ToEndpoint(ObjectRefTargetDto record)
    {
        string kind = ObjectKindHelper.ToDisplayLabel(record.Kind);
        string? location = record.Kind == ObjectKind.File && !string.IsNullOrWhiteSpace(record.SubText)
            ? ProjectPathDisplay.Format(Path.GetDirectoryName(record.SubText), _projectRoot)
            : record.SubText;
        string context = string.IsNullOrWhiteSpace(location) ? kind : $"{kind} · {location}";
        if (record.RecordStatus == RecordStatus.Archived) context += " · 已归档";
        return new Endpoint(record.ObjectId, record.DisplayName, context);
    }

    private void SetRelationKind(UnifiedRelationKind kind)
    {
        _kind = kind;
        CurrentRole.Text = "当前记录";
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        SelectedRole.Text = $"已选 {_chosen.Count} 项";
        RelationHint.Text = RelationRowText.Explain(_kind, _current.Name, _chosen.Count, _chosen.FirstOrDefault()?.Name);
        SaveButton.IsEnabled = !_working && _chosen.Count != 0;
    }

    private void OnRemoveTarget(object sender, RoutedEventArgs e)
    {
        if (_working || sender is not Button { Tag: Endpoint target } button) return;
        bool wasFocused = button.IsKeyboardFocused;
        if (CandidateList.SelectedItems.OfType<Endpoint>().FirstOrDefault(row => row.Id == target.Id) is { } matching)
            CandidateList.SelectedItems.Remove(matching);
        else
        {
            _chosen.Remove(target);
            UpdateSelection();
        }
        if (wasFocused) SearchBox.Focus();
    }

    private async void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _working) return;
        e.Handled = true;
        ScheduleSearch();
        _searchDelay.Stop();
        await SearchAsync();
    }

    private void ScheduleSearch()
    {
        if (!IsLoaded || _working) return;
        StopSearch();
        SetSearchFeedback(null);
        CandidateList.IsEnabled = false;
        _searchDelay.Start();
    }

    private void StopSearch()
    {
        _searchDelay.Stop();
        _searchCancellation?.Cancel();
        _searchCancellation = null;
    }

    private async Task SearchAsync()
    {
        using var request = new CancellationTokenSource();
        _searchCancellation = request;
        ObjectKind? kind = (KindFilter.SelectedItem as KindChoice)?.Kind;
        IReadOnlyList<ObjectKind>? kinds = kind is { } chosen ? [chosen] : null;
        const int visibleLimit = 200;
        try
        {
            var results = await _entities.QuerySelectableObjectsAsync(kinds, SearchBox.Text, _current.Id,
                limit: visibleLimit + 1, cancellationToken: request.Token);
            if (_searchCancellation != request || !IsVisible) return;

            SetCandidates(results.Take(visibleLimit).Select(ToEndpoint).ToArray());
            SetSearchFeedback(results.Count switch
            {
                0 => "无匹配记录",
                > visibleLimit => $"仅显示前 {visibleLimit} 条",
                _ => null
            });
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_searchCancellation != request || !IsVisible) return;
            SetCandidates([]);
            SetSearchFeedback($"搜索失败：{FailureText.Describe(ex)}");
        }
        finally
        {
            if (_searchCancellation == request)
            {
                _searchCancellation = null;
                CandidateList.IsEnabled = true;
            }
        }
    }

    private void SetCandidates(Endpoint[] candidates)
    {
        _syncingSelection = true;
        try
        {
            HashSet<long> selectedIds = _chosen.Select(row => row.Id).ToHashSet();
            CandidateList.ItemsSource = candidates;
            foreach (Endpoint row in candidates.Where(row => selectedIds.Contains(row.Id)))
                CandidateList.SelectedItems.Add(row);
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private void SetSearchFeedback(string? text)
    {
        SearchFeedback.Text = text;
        SearchFeedback.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task SaveAsync()
    {
        if (_working || _chosen.Count == 0) return;
        var draft = new RelationDraft(_kind, _chosen.Select(row => row.Id).ToArray());
        _working = true;
        StopSearch();
        Editor.IsEnabled = CancelButton.IsEnabled = SaveButton.IsEnabled = false;
        SaveFeedback.Visibility = Visibility.Collapsed;
        try
        {
            await _submit(draft);
        }
        catch (Exception ex)
        {
            _working = false;
            Editor.IsEnabled = CancelButton.IsEnabled = true;
            UpdateSelection();
            ScheduleSearch();
            SaveFeedback.Text = $"无法建立关系：{FailureText.Describe(ex)}";
            SaveFeedback.Visibility = Visibility.Visible;
            return;
        }
        _working = false;
        DialogResult = true;
    }
}
