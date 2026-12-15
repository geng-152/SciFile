using System.Windows;
using SciFile.App.Presentation;
using SciFile.App.Services;

namespace SciFile.App.Dialogs;

internal sealed partial class UpdateWindow : Window
{
    private readonly HelpActions _actions;
    private readonly Func<CancellationToken, Task<UpdateResult>> _check;
    private CancellationTokenSource? _pending;
    private string _page = ReleaseInfo.Releases;

    public UpdateWindow() : this(HelpActions.Desktop, UpdateService.CheckCurrentAsync) { }

    internal UpdateWindow(HelpActions actions, Func<CancellationToken, Task<UpdateResult>> check)
    {
        InitializeComponent();
        _actions = actions;
        _check = check;
        MaxHeight = Math.Max(220, SystemParameters.WorkArea.Height - 48);
        Installed.Text = $"当前版本  {ReleaseInfo.Version}";
        ContentRendered += OnFirstRender;
        Closed += (_, _) =>
        {
            ContentRendered -= OnFirstRender;
            _pending?.Cancel();
        };
    }

    private async void OnFirstRender(object? sender, EventArgs e)
    {
        ContentRendered -= OnFirstRender;
        await CheckAsync();
    }

    internal async Task CheckAsync()
    {
        using var request = new CancellationTokenSource();
        _pending = request;
        UpdateResult result;
        try { result = await _check(request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
        catch (Exception) { result = new(UpdateStatus.Failed); }
        finally { _pending = null; }
        if (request.IsCancellationRequested) return;

        Heading.Text = result.Status switch
        {
            UpdateStatus.Available => $"发现新版本  {result.Tag!.TrimStart('v')}",
            UpdateStatus.Current => "已是最新版本",
            UpdateStatus.Offline => "当前没有网络连接",
            UpdateStatus.TimedOut => "检查更新超时",
            UpdateStatus.RateLimited => "请求过于频繁，请稍后重试",
            UpdateStatus.Unavailable => "暂未获取到公开版本",
            _ => "无法获取版本信息"
        };
        if (result.Status == UpdateStatus.Current) return;

        _page = result.Page;
        Visit.ToolTip = Address.Text = _page;
        Visit.Visibility = CopyAddress.Visibility = Visibility.Visible;
        Visit.Content = result.Status == UpdateStatus.Available ? "前往下载" : "打开发布页";
        if (result.Status != UpdateStatus.Available) return;
        Backup.Visibility = Visibility.Visible;
        Notes.Text = ReleaseInfo.NotesPreview(result.Notes);
        if (Notes.Text.Length > 0) NotesPanel.Visibility = Visibility.Visible;
    }

    private void OnVisit(object sender, RoutedEventArgs e)
    {
        Error.Text = _actions.OpenPage(_page);
        Error.Visibility = Error.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        string message = _actions.Copy(_page, out bool copied);
        CopyAddress.Content = copied ? "已复制" : "复制网址";
        Error.Text = copied ? "" : message;
        Error.Visibility = Address.Visibility = copied ? Visibility.Collapsed : Visibility.Visible;
    }
}
