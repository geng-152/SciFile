using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SciFile.App.Presentation;
using SciFile.App.Workflows;
using SciFile.App.Services;
using SciFile.Core.Domain;
using SciFile.Core.Scanning;
using SciFile.Core.Search;
using SciFile.Core.Services;


namespace SciFile.App.ViewModels;

public sealed partial class MainViewModel
{
    private async Task LoadSelectedDetailAsync(FileItemViewModel? item)
    {
        using var operation = _requests.TryStart();
        if (operation is null) return;
        if (SelectedItem != item || _projectLifetime.IsCancellationRequested) return;
        int version = ++_detailLoadVersion;
        _detailCts?.Cancel();
        _detailCts?.Dispose();
        _detailCts = CancellationTokenSource.CreateLinkedTokenSource(_projectLifetime.Token);
        var ct = _detailCts.Token;
        var pane = ActiveRecordPane;
        bool Obsolete() => ct.IsCancellationRequested || version != _detailLoadVersion ||
            pane != ActiveRecordPane || SelectedItem != item;
        await _detailEditing.WaitForInFlightAsync();

        if (Obsolete() || _detailEditing.HasPending || HasUncommittedFieldDraft)
        {
            return;
        }

        if (_metadata is null || item is not { IsPersistedRecord: true })
        {
            _detailEditing.MarkClean();
            DetailSaveStateLabel = string.Empty;
            DetailSummary = string.Empty;
            FieldEditors.Clear();
            ObjectTags.Clear();
            ObjectComments.Clear();
            OnPropertyChanged(nameof(HasObjectComments));
            ObjectLinks.Clear();
            OnPropertyChanged(nameof(HasObjectLinks));
            ObjectCollections.Clear();
            OnPropertyChanged(nameof(HasObjectCollections));
            ReverseReferences.Clear();
            OnPropertyChanged(nameof(HasReverseReferences));
            UpstreamDerivations.Clear();
            DownstreamDerivations.Clear();
            OnPropertyChanged(nameof(HasUpstreamDerivations));
            OnPropertyChanged(nameof(HasDownstreamDerivations));
            OnPropertyChanged(nameof(HasRelations));
            NotifyDownstreamReviewSummaryChanged();
            IsReplacementCandidate = false;
            return;
        }

        try
        {
            var loaded = await Task.Run(async () =>
            {
                ObjectDetailDto? detail = await _metadata.GetObjectDetailAsync(item.ObjectId, ct);
                IReadOnlyList<FieldDefinitionDto> defs = await _metadata.GetFieldDefinitionsAsync(includeDisabled: true, cancellationToken: ct);
                IReadOnlyList<CollectionDto> collections = _collections is null ? [] : await _collections.GetCollectionsForObjectAsync(item.ObjectId, ct);
                ObjectLineageDto? lineage = _derivations is null ? null : await _derivations.GetLineageAsync(item.ObjectId, ct);
                bool replaced = _lifecycle is not null && await _lifecycle.IsIdentityChangedAsync(item.ObjectId, ct);
                return (detail, defs, collections, lineage, replaced);
            }, ct);
            ObjectDetailDto? detail = loaded.detail;
            if (detail is null)
            {
                return;
            }

            if (Obsolete() || _detailEditing.HasPending || HasUncommittedFieldDraft)
            {
                return;
            }

            IsReplacementCandidate = loaded.replaced;

            ApplyLoadedDetail(item, detail, loaded.defs, loaded.collections, loaded.lineage);
        }
        catch (Exception ex)
        {
            if (!Obsolete())
            {
                StatusText = $"无法加载当前记录的详情：{FailureText.Describe(ex)}";
            }
        }
    }

    private void ApplyLoadedDetail(
        FileItemViewModel item, ObjectDetailDto detail, IReadOnlyList<FieldDefinitionDto> definitions,
        IReadOnlyList<CollectionDto> collections, ObjectLineageDto? lineage)
    {
        _detailEditing.SuppressAutoSave = true;
        try
        {
            if (_activeFieldEditor is { } staleEditor)
            {
                EndFieldEdit(staleEditor, cancel: true, announce: false);
            }

            _detailEditing.MarkClean();
            DetailSummary = detail.Summary;
            DetailSaveStateLabel = string.Empty;
            Dictionary<long, FieldDefinitionDto> defMap = definitions.ToDictionary(d => d.Id);

            var editors = new ObservableCollection<EditableFieldViewModel>();
            foreach (FieldValueDto val in detail.FieldValues)
            {
                string displayVal = val.RawText ?? val.TextValue ?? val.DateValue ?? val.NumberValue?.ToString("G", CultureInfo.InvariantCulture)
                    ?? (val.BoolValue is bool b ? (b ? "true" : "false") : string.Empty);
                string minText = val.DataType == FieldDataType.NumberRange && val.NumberValue is double minV
                    ? minV.ToString("G", CultureInfo.InvariantCulture)
                    : string.Empty;
                string maxText = val.DataType == FieldDataType.NumberRange && val.NumberMaxValue is double maxV
                    ? maxV.ToString("G", CultureInfo.InvariantCulture)
                    : string.Empty;
                defMap.TryGetValue(val.FieldId, out FieldDefinitionDto? def);
                editors.Add(CreateEditableFieldEditor(
                    val.FieldId,
                    val.FieldName,
                    val.DataType,
                    displayVal,
                    val.UnitText ?? string.Empty,
                    def?.Choices.Where(c => !c.IsDisabled || val.ChoiceId == c.Id || val.MultiChoiceIds.Contains(c.Id)).ToArray(),
                    val.ChoiceId,
                    val.MultiChoiceIds,
                    def?.FormatConfigJson,
                    val.ObjectRefs,
                    minText,
                    maxText));
            }

            FieldEditors = editors;
            _detailEditing.Loaded(detail);
            ObjectTags = new ObservableCollection<TagDto>(detail.Tags);
            ObjectComments = new ObservableCollection<CommentDto>(detail.Comments);
            OnPropertyChanged(nameof(HasObjectComments));
            ObjectLinks = new ObservableCollection<FileLinkView>(detail.Links);
            OnPropertyChanged(nameof(HasObjectLinks));
            ReverseReferences = new ObservableCollection<ReverseReferenceView>(detail.ReverseReferences ?? Array.Empty<ReverseReferenceView>());
            OnPropertyChanged(nameof(HasReverseReferences));
            ObjectCollections = new ObservableCollection<CollectionDto>(collections);
            OnPropertyChanged(nameof(HasObjectCollections));
            UpstreamDerivations = new ObservableCollection<DerivationEdgeView>(lineage?.UpstreamInputs ?? []);
            DownstreamDerivations = new ObservableCollection<DerivationEdgeView>(lineage?.DownstreamOutputs ?? []);
            OnPropertyChanged(nameof(HasUpstreamDerivations));
            OnPropertyChanged(nameof(HasDownstreamDerivations));
            NotifyDownstreamReviewSummaryChanged();
        }
        finally
        {
            _detailEditing.SuppressAutoSave = false;
        }

        _activeDetailItem = item;
        OnPropertyChanged(nameof(IsSelectedDetailReady));
    }

    private Task ReloadCurrentListPreservingSearchAsync(long? restoreSelectedId) => LoadFilesAsync(restoreSelectedId);
}
