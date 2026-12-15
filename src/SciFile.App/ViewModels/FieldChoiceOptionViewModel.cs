using CommunityToolkit.Mvvm.ComponentModel;

namespace SciFile.App.ViewModels;

public sealed partial class FieldChoiceOptionViewModel : ObservableObject
{
    /// <summary>0 表示行内新增但尚未确认的草稿选项，确认后才写入项目公共选项。</summary>
    public long ChoiceId { get; set; }
    public string Label { get; init; } = string.Empty;

    /// <summary>已提交（数据库）状态。</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>编辑期间的草稿状态，Esc 取消时整体丢弃。</summary>
    [ObservableProperty]
    private bool _isSelectedDraft;
}
