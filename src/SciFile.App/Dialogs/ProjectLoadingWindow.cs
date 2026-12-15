using System.Windows;
using SciFile.Core.Scanning;

namespace SciFile.App.Dialogs;

/// <summary>首帧就绪前的非激活加载层，也用于窗口内打开或切换项目。</summary>
internal sealed partial class ProjectLoadingWindow : Window
{
    private bool _ownerWasEnabled;

    public ProjectLoadingWindow(string projectName)
    {
        InitializeComponent();
        ProjectName.Text = projectName;
        ProjectName.ToolTip = projectName;
        Loaded += (_, _) => DialogPlacement.KeepInWorkArea(this);
    }

    public void ShowFor(Window? owner)
    {
        if (owner is not null && owner.IsVisible)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            _ownerWasEnabled = owner.IsEnabled;
            owner.IsEnabled = false;
        }

        Show();
    }

    public void UpdateProgress(ScanProgressReport report)
    {
        LoadingStatus.Text = $"已扫描 {report.ScannedFiles:N0} 个文件 · 新增 {report.AddedCount:N0} · 更新 {report.UpdatedCount:N0} · 读取失败 {report.ReadFailedCount:N0}";
        LoadingStatus.ToolTip = report.CurrentDirectory;
    }

    public void Finish()
    {
        Window? owner = Owner;
        try
        {
            if (IsVisible) Close();
        }
        finally
        {
            if (owner is not null) owner.IsEnabled = _ownerWasEnabled;
        }
    }
}
