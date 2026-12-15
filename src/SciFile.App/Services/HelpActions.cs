using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Windows;
using SciFile.App.Presentation;

namespace SciFile.App.Services;

// Call only in response to an explicit action. Web destinations come from ReleaseInfo.
internal sealed class HelpActions(Action<string> launch, Action<string> copy, Func<bool>? networkAvailable = null)
{
    private readonly ClipboardText _clipboard = new(copy);
    public static HelpActions Desktop { get; } = new(target =>
    {
        using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }, Clipboard.SetText, NetworkInterface.GetIsNetworkAvailable);

    private bool TryOpen(string target)
    {
        try { launch(target); return true; }
        catch { return false; }
    }

    public string OpenPage(string address)
    {
        if (address is not (ReleaseInfo.Home or ReleaseInfo.Guide or ReleaseInfo.Source or ReleaseInfo.Releases or ReleaseInfo.Issues) &&
            (!address.StartsWith(ReleaseInfo.TagPrefix, StringComparison.Ordinal) ||
             ReleaseVersion.ParseTag(address[ReleaseInfo.TagPrefix.Length..]) is null))
            return "无法识别此网址。";
        try
        {
            if (networkAvailable?.Invoke() == false)
                return "当前没有可用网络。请复制网址，联网后再打开。";
        }
        catch (NetworkInformationException) { } // A failed local check cannot tell whether the page is reachable.
        return TryOpen(address)
            ? string.Empty
            : "无法启动浏览器。请复制网址后手动打开。";
    }

    public string OpenLogs(string directory) => Directory.Exists(directory) && TryOpen(directory)
        ? string.Empty : "无法打开日志文件夹，请检查目录是否存在及访问权限。";

    public bool TryOpenFile(string name)
    {
        string file = Path.Combine(AppContext.BaseDirectory, "Help", name);
        return File.Exists(file) && TryOpen(file);
    }

    public string Copy(string text) => Copy(text, out _);

    public string Copy(string text, out bool copied)
    {
        copied = _clipboard.TryCopy(text);
        return copied ? "已复制到剪贴板。" : "剪贴板暂时不可用。请重试，或选中文字手动复制。";
    }
}
