using CommunityToolkit.Mvvm.ComponentModel;

namespace SciFile.App.ViewModels;

/// <summary>右栏预览状态：占位、加载中、图像/表格/文本内容与失败入口由显式状态驱动。</summary>
public sealed partial class MainViewModel : ObservableObject
{
    [ObservableProperty]
    private PreviewState _previewStateKind = PreviewState.Empty;

    [ObservableProperty]
    private string _previewStateTitle = "未选择记录";

    [ObservableProperty]
    private string _previewStateHint = string.Empty;

    [ObservableProperty]
    private string _previewCaption = string.Empty;

    [ObservableProperty]
    private bool _previewDisplayAtNativeSize;

    public bool IsPreviewLoading => PreviewStateKind == PreviewState.Loading;

    public bool ShowPreviewPlaceholder => PreviewStateKind is PreviewState.Empty or PreviewState.Unsupported
        or PreviewState.Missing or PreviewState.ReadFailed or PreviewState.Entity;

    public bool ShowPreviewContent => PreviewStateKind is PreviewState.Image or PreviewState.Table or PreviewState.Text;

    public bool HasPreviewImage => PreviewStateKind == PreviewState.Image;

    public bool ShowPreviewOpen => (PreviewStateKind is PreviewState.Image or PreviewState.Table or PreviewState.Text
        or PreviewState.Unsupported) && SelectedItem?.CanOpenPhysicalFile == true;

    public bool ShowPreviewRetry => PreviewStateKind == PreviewState.ReadFailed;

    public bool ShowPreviewRelocate => PreviewStateKind == PreviewState.Missing;

    partial void OnPreviewStateKindChanged(PreviewState value)
    {
        OnPropertyChanged(nameof(IsPreviewLoading));
        OnPropertyChanged(nameof(ShowPreviewPlaceholder));
        OnPropertyChanged(nameof(ShowPreviewContent));
        OnPropertyChanged(nameof(HasPreviewImage));
        OnPropertyChanged(nameof(ShowPreviewOpen));
        OnPropertyChanged(nameof(ShowPreviewRetry));
        OnPropertyChanged(nameof(ShowPreviewRelocate));
    }

    private void SetPreviewState(PreviewState state, string title, string hint)
    {
        PreviewStateKind = state;
        PreviewStateTitle = title;
        PreviewStateHint = hint;
    }

    private void SetPreviewPlaceholder(PreviewState state, string title, string hint)
    {
        PreviewImage = null;
        PreviewDisplayAtNativeSize = false;
        PreviewText = string.Empty;
        HasTextPreview = false;
        PreviewTable = null;
        HasTablePreview = false;
        PreviewCaption = string.Empty;
        PreviewMessage = hint;
        SetPreviewState(state, title, hint);
    }

    private void BeginPreviewLoad()
    {
        PreviewImage = null;
        PreviewDisplayAtNativeSize = false;
        PreviewText = string.Empty;
        HasTextPreview = false;
        PreviewTable = null;
        HasTablePreview = false;
        PreviewCaption = string.Empty;
        SetPreviewState(PreviewState.Loading, "正在准备预览…", string.Empty);
    }
}
