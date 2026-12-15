using SciFile.App.Controls;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SciFile.Core.Projects;

namespace SciFile.App.Dialogs;

/// <summary>完整项目备份进度：阶段、当前条目、字节数、可取消；取消后由服务删除未完成的包。</summary>
internal sealed class ProjectBackupProgressWindow : Window
{
    private readonly TextBlock _headline;
    private readonly TextBlock _detail;
    private readonly ProgressBar _bar;
    private readonly Button _cancel;
    private readonly Stopwatch _clock = new();
    private readonly DispatcherTimer _ticker;
    private bool _cancelRequested;
    private bool _finished;

    public ProjectBackupProgressWindow(string projectName, string title = "正在备份项目")
    {
        Title = title;
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new StackPanel { Margin = new Thickness(20, 18, 20, 16), MinWidth = 520 };
        _headline = new TextBlock { Text = $"{title}：{projectName}", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        _detail = new TextBlock { Text = "准备中…", TextWrapping = TextWrapping.Wrap, Opacity = 0.85, Margin = new Thickness(0, 0, 0, 10) };
        _bar = new ProgressBar { Height = 4, Minimum = 0, Maximum = 1, Margin = new Thickness(0, 0, 0, 10) };
        _cancel = DialogActionButtons.Create("取消", isCancel: true);
        _cancel.Click += (_, _) =>
        {
            if (_cancelRequested || !_cancel.IsEnabled) return;
            _cancelRequested = true;
            _cancel.IsEnabled = false;
            _cancel.Content = "正在取消…";
            CancelRequested?.Invoke();
        };
        var footer = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        footer.Children.Add(_cancel);
        root.Children.Add(_headline); root.Children.Add(_detail); root.Children.Add(_bar); root.Children.Add(footer);
        Content = root;
        Closing += (_, args) =>
        {
            if (_finished) return;
            args.Cancel = true;
            if (_cancel.IsEnabled) _cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        _clock.Start();
        _ticker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _ticker.Tick += (_, _) => RefreshDetail();
        _ticker.Start();
    }

    public event Action? CancelRequested;

    public bool CancelWasRequested => _cancelRequested;

    public void Update(ProjectBackupProgress progress)
    {
        double? ratio = progress.TotalBytes > 0 ? Math.Clamp((double)progress.ProcessedBytes / progress.TotalBytes, 0, 1) : null;
        _bar.IsIndeterminate = ratio is null;
        if (ratio is double value) _bar.Value = value;
        // 长路径没有可换行空格，直接截断并用工具提示保留全文，避免把窗口撑出屏幕。
        string operation = progress.Operation.Length > 70
            ? "…" + progress.Operation[^67..]
            : progress.Operation;
        _detail.ToolTip = progress.Operation;
        string bytes = progress.TotalBytes > 0
            ? $" · {FormatBytes(progress.ProcessedBytes)} / {FormatBytes(progress.TotalBytes)}"
            : string.Empty;
        _detail.Text = $"{operation}\n已完成 {progress.CompletedEntries:N0} / {progress.TotalEntries:N0} 个条目{bytes} · 用时 {_clock.Elapsed:mm\\:ss}";
        if (progress.Phase == ProjectBackupPhase.Finishing)
        {
            _cancel.IsEnabled = false;
            _cancel.Content = "正在收尾，请勿关闭";
        }
    }

    public void ShowProgress(Window owner)
    {
        Owner = owner;
        Show();
        if (owner.IsVisible)
        {
            Left = owner.Left + Math.Max(0, (owner.ActualWidth - Width) / 2);
            Top = owner.Top + Math.Max(40, (owner.ActualHeight - Height) / 3);
        }
    }

    public void Finish()
    {
        _finished = true;
        _ticker.Stop();
        _clock.Stop();
    }

    private void RefreshDetail()
    {
        // 计时器只刷新耗时；没有新进度时不改文字，避免闪动。
        string[] lines = _detail.Text.Split('\n');
        if (lines.Length >= 2 && lines[1].Contains("用时", StringComparison.Ordinal))
        {
            _detail.Text = lines[0] + "\n" + System.Text.RegularExpressions.Regex.Replace(lines[1], @"用时 .*$", $"用时 {_clock.Elapsed:mm\\:ss}");
        }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };
}
