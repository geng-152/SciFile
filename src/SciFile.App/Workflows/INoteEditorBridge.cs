namespace SciFile.App.Workflows;

/// <summary>
/// 宿主对笔记编辑器的最小能力需求：切换记录、切项目、关闭窗口前必须能取到编辑器里的最新文本。
/// 只有 WebView2 路径需要实现；WPF 纯文本回退时绑定值本身就是最新文本。
/// </summary>
internal interface INoteEditorBridge
{
    /// <summary>编辑器已就绪并接管文本（WebView2 可用）。</summary>
    bool IsActive { get; }

    /// <summary>请求编辑器快照；<paramref name="cancellationToken"/> 用于窗口关闭时的取消。</summary>
    Task<NoteEditorSnapshot> CaptureSnapshotAsync(CancellationToken cancellationToken);
}

/// <summary>编辑器快照：<see cref="Confirmed"/> 为缓存/回退路径，<see cref="TimedOut"/> 表示重试后仍未应答。</summary>
internal readonly record struct NoteEditorSnapshot(string Text, bool Confirmed, bool TimedOut)
{
    public static NoteEditorSnapshot Unavailable(string text) => new(text ?? string.Empty, false, false);

    public static NoteEditorSnapshot Timeout(string text) => new(text ?? string.Empty, false, true);
}
