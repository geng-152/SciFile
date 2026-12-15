using System.Windows;
using System.Windows.Media.Animation;
using SciFile.App.Presentation;
using SciFile.App.Services;

namespace SciFile.App.Dialogs;

internal sealed partial class SupportWindow : Window
{
    private readonly string _summary;
    private readonly HelpActions _actions;

    public SupportWindow(CrashReport? report = null, HelpActions? actions = null)
    {
        InitializeComponent();
        MaxHeight = Math.Max(220, SystemParameters.WorkArea.Height - 48);
        _summary = report?.Summary ?? $"SciFile {ReleaseInfo.Version}\n{ReleaseInfo.Platform}";
        _actions = actions ?? HelpActions.Desktop;
        Title = report is null ? "反馈问题" : "SciFile 遇到问题";
        Visit.ToolTip = Address.Text = ReleaseInfo.Issues;
        Email.Text = ReleaseInfo.FeedbackEmail;
        Preview.Text = _summary;
        if (report is not null)
        {
            Intro.Text = "关闭后程序将退出。" + report.LogStatus;
            Logo.Visibility = Visibility.Collapsed;
        }
        else Intro.Visibility = Visibility.Collapsed;
        string fullLabel = report is null ? "复制版本信息" : "复制完整摘要";
        CopySummary.Content = fullLabel;
        Preview.SelectionChanged += (_, _) => CopySummary.Content =
            Preview.SelectionLength > 0 ? "复制选中内容" : fullLabel;
    }

    private void CopyError(object sender, RoutedEventArgs e)
    {
        // Only content from the displayed, allowlisted summary can reach the clipboard.
        string text = Preview.SelectionLength == 0 ? _summary : Preview.SelectedText.ReplaceLineEndings("\n");
        if (Preview.Text.ReplaceLineEndings("\n") != _summary || !_summary.Contains(text, StringComparison.Ordinal))
        {
            Status.Text = "预览内容已变化，请重新打开窗口。";
            return;
        }
        CopyText(text);
    }

    private void CopyEmailAddress(object sender, RoutedEventArgs e) => CopyText(ReleaseInfo.FeedbackEmail);

    private void CopyPage(object sender, RoutedEventArgs e)
    {
        Address.Visibility = CopyText(ReleaseInfo.Issues) ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool CopyText(string text)
    {
        var message = _actions.Copy(text, out bool copied);
        Status.Text = copied ? string.Empty : message;
        Copied.BeginAnimation(OpacityProperty, copied
            ? new DoubleAnimation(1, 0, TimeSpan.FromSeconds(1.8)) { AccelerationRatio = 1, FillBehavior = FillBehavior.Stop }
            : null);
        return copied;
    }

    private void OpenPage(object sender, RoutedEventArgs e) => Status.Text = _actions.OpenPage(ReleaseInfo.Issues);
    private void OpenLogs(object sender, RoutedEventArgs e) =>
        Status.Text = _actions.OpenLogs(((App)Application.Current).LogDirectory);
}
