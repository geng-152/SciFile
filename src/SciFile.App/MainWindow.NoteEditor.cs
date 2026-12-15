using System.Windows;
using SciFile.App.Controls;

namespace SciFile.App;

public partial class MainWindow
{
    /// <summary>把纯文本笔记编辑器接入 ViewModel 的保存协调与生命周期清理。</summary>
    private void InitializeNoteEditorBridge()
    {
        _viewModel.NoteEditorBridge = NoteLiveEditor;
    }

    private bool _noteEditorReleased;

    private void ReleaseNoteEditorBridge()
    {
        if (_noteEditorReleased)
        {
            return;
        }

        _noteEditorReleased = true;
        _viewModel.NoteEditorBridge = null;
        NoteLiveEditor.Dispose();
    }

    private void SyncNoteEditorContext()
    {
        if (_viewModel.SelectedItem is { IsPersistedRecord: true } item)
        {
            if (!_viewModel.IsSelectedDetailReady)
            {
                return; // 详情仍在装载：保留上一份文档，等新详情就绪后再切换。
            }

            string project = _viewModel.CurrentProject?.Id ?? string.Empty;
            NoteLiveEditor.LoadDocument(project + ":" + item.ObjectId, _viewModel.DetailSummary);
            return;
        }

        NoteLiveEditor.LoadDocument(string.Empty, string.Empty);
    }
}
