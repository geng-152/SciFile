using System.IO;
using System.Windows;
using SciFile.App.Services;

namespace SciFile.App;

public partial class MainWindow
{
    private readonly GraphPreferences _graphPreferences = new(App.GraphPreferenceRoot);

    private void InitializeGraphAcceleration()
    {
        _mainGraph.CanShowGraph = () => GraphRetry.Visibility != Visibility.Visible && string.IsNullOrEmpty(GraphHint.Text);
        _miniGraph.CanShowGraph = () => GraphOverviewRetry.Visibility != Visibility.Visible && string.IsNullOrEmpty(GraphOverviewHint.Text);
        _mainGraph.HardwareFailed += GraphHardwareFailed;
        _miniGraph.HardwareFailed += GraphHardwareFailed;
        ApplyGraphAcceleration(_graphPreferences.Read());
    }

    private void ApplyGraphAcceleration(bool enabled)
    {
        GraphAcceleration.IsChecked = enabled;
        GraphAcceleration.ToolTip = enabled ? "优先用显卡绘制关系图" : "使用软件绘制关系图";
        _mainGraph.SetHardwareAcceleration(enabled && !GraphRetry.IsVisible);
        _miniGraph.SetHardwareAcceleration(enabled && !GraphOverviewRetry.IsVisible);
    }

    private void GraphHardwareFailed()
    {
        GraphAcceleration.ToolTip = "硬件加速暂不可用，已自动使用软件绘制。关闭再开启可重试。";
    }

    private void OnGraphAccelerationClick(object sender, RoutedEventArgs e)
    {
        bool enabled = GraphAcceleration.IsChecked;
        ApplyGraphAcceleration(enabled);
        try { _graphPreferences.Save(enabled); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "本次设置已生效，但无法保存到本机。", "硬件加速", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
