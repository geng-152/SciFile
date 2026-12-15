using SciFile.App.Presentation;
using SciFile.App.Workflows;
using SciFile.Core.Domain;

namespace SciFile.App.ViewModels;

public sealed partial class MainViewModel
{
    internal WorkspaceGraphSession GraphSession { get; private set; } = new();
    internal WorkspaceGraphReader? GraphReader { get; private set; }
    internal CancellationToken ProjectToken => _projectLifetime.Token;

    // 保留记录页的选择和滚动位置，浏览全局图时它们不参与详情、概览或批量操作。
    internal bool IsGlobalGraphOpen => GraphSession.OpenScope is GraphScope { Center: null };

    internal void SetGraphScope(GraphScope? scope)
    {
        GraphSession.OpenScope = scope;
        NotifySelectionChanged();
    }

    internal GraphScope SelectedGraph
    {
        get
        {
            var selection = ActiveSelection;
            if (selection.Count != 1 || IsTrashView) return default;
            var item = selection[0];
            return GraphScope.FromSelection(selection.Count,
                item.ObjectId, item.Guid, item.IsPersistedRecord, item.RecordStatus);
        }
    }

    internal void BindGraph(Func<long> committedRevision,
        Func<CancellationToken, RelationGraphSnapshot?, Task<RelationGraphSnapshot>> readSnapshot)
    {
        GraphReader = new(committedRevision, ReadAsync, TimeProvider.System);

        async Task<RelationGraphSnapshot> ReadAsync()
        {
            using var request = _requests.TryStart();
            if (request is null) throw new OperationCanceledException();
            return await readSnapshot(_projectLifetime.Token, GraphSession.Snapshot);
        }
    }

    private void StopGraph()
    {
        GraphReader = null;
        GraphSession = new();
    }
}
