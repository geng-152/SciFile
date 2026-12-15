using System.Windows;
using SciFile.App.Presentation;
using SciFile.App.Services;

namespace SciFile.App.Dialogs;

internal sealed partial class AboutWindow : Window
{
    private readonly HelpActions _actions;

    public AboutWindow() : this(HelpActions.Desktop) { }

    internal AboutWindow(HelpActions actions)
    {
        _actions = actions;
        InitializeComponent();
        MaxHeight = Math.Max(220, SystemParameters.WorkArea.Height - 48);
        Build.Text = $"{ReleaseInfo.Version}  ·  公开测试版  ·  Windows {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}";
        Build.ToolTip = ReleaseInfo.Platform;
        Home.ToolTip = HomeAddress.Text = ReleaseInfo.Home;
        SourceLink.ToolTip = ReleaseInfo.Source;
    }

    private void CopyHome(object sender, RoutedEventArgs e)
    {
        HomeAddress.Text = ReleaseInfo.Home;
        Status.Text = _actions.Copy(ReleaseInfo.Home, out bool copied);
        HomeAddress.Visibility = copied ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenHome(object sender, RoutedEventArgs e) => OpenLink(ReleaseInfo.Home);
    private void OpenSource(object sender, RoutedEventArgs e) => OpenLink(ReleaseInfo.Source);

    private void OpenLink(string url)
    {
        Status.Text = _actions.OpenPage(url);
        HomeAddress.Text = url;
        HomeAddress.Visibility = Status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenLicense(object sender, RoutedEventArgs e) => ShowLicense("GPL-3.0.txt");
    private void OpenNotices(object sender, RoutedEventArgs e) => ShowLicense("ThirdPartyNotices.txt");

    private void ShowLicense(string file)
    {
        HomeAddress.Visibility = Visibility.Collapsed;
        Status.Text = _actions.TryOpenFile(file) ? "" : "无法打开本地许可文件。请检查安装文件和文本阅读器。";
    }
}
