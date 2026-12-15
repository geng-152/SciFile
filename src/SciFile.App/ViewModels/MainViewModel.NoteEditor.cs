using SciFile.App.Workflows;

namespace SciFile.App.ViewModels;

/// <summary>
/// 笔记编辑器的保存协调：记录切换、项目切换、关闭窗口前先取得编辑器快照，
/// 并保证迟到的编辑器消息只会回到它所属的记录。
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>由 MainWindow 注入的笔记编辑器桥接（WPF 纯文本回退时 IsActive 为 false）。</summary>
    internal INoteEditorBridge? NoteEditorBridge { get; set; }

    // A clean WPF editor has no snapshot. A timeout or failure is different: the last input is unknown.
    public async Task CaptureNoteEditorForLeaveAsync(CancellationToken cancellationToken)
    {
        if (NoteEditorBridge is not { IsActive: true } bridge ||
            _activeDetailItem is not { IsPersistedRecord: true } item) return;

        var snapshot = await bridge.CaptureSnapshotAsync(cancellationToken);
        if (!ReferenceEquals(_activeDetailItem, item))
            throw new InvalidOperationException("记录已切换，请重新核对笔记。");
        if (snapshot.TimedOut)
            throw new InvalidOperationException("笔记编辑器未响应，请稍后重试。");
        if (snapshot.Confirmed && snapshot.Text != DetailSummary) DetailSummary = snapshot.Text;
    }

    internal async Task<bool> TryLeaveDetailAsync()
    {
        try
        {
            await CaptureNoteEditorForLeaveAsync(CancellationToken.None);
            return await FlushPendingDetailSaveAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"未保存，已保留当前输入。{Presentation.FailureText.Describe(ex)}";
            return false;
        }
    }
}
