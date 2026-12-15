using System.Reflection;
using System.Runtime.InteropServices;

namespace SciFile.App.Presentation;

internal static class ReleaseInfo
{
    private const string Repository = "geng-152/SciFile";
    public const string Home = "https://scifile.cn/";
    public const string Guide = Home + "guide/";
    public const string Source = "https://github.com/" + Repository;
    public const string Releases = Source + "/releases";
    public const string Api = "https://api.github.com/repos/" + Repository + "/releases";
    public const string TagPrefix = Releases + "/tag/";
    public const string Issues = Source + "/issues";
    public const string FeedbackEmail = "confusion_geng@protonmail.com";

    public static string Version => typeof(ReleaseInfo).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    public static string Platform => $"Windows {Environment.OSVersion.Version} · {RuntimeInformation.ProcessArchitecture}";

    // Show plain text only. Never interpret remote Markdown as UI, HTML, images or links.
    public static string NotesPreview(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        string text = body.Trim();
        if (text.Length > 2000)
        {
            int end = char.IsHighSurrogate(text[1999]) ? 1999 : 2000;
            text = text[..end] + "…";
        }
        return string.Join("\n", text.ReplaceLineEndings("\n").Split('\n').Select(line =>
        {
            string value = line.Trim().TrimStart('#').TrimStart();
            return value.StartsWith("- ") || value.StartsWith("* ") ? "• " + value[2..] : value;
        })).Trim();
    }

    public static string Summary(Guid id, DateTimeOffset time, Exception error)
    {
        // Only framework-defined types. Even custom exception names and messages can contain private data.
        string type = error.GetType().Assembly == typeof(Exception).Assembly
            ? error.GetType().Name : "Exception";
        return FormattableString.Invariant($"故障编号 {id:N}\n时间 {time:yyyy-MM-dd HH:mm:ss zzz}\nSciFile {Version}\n{Platform}\n异常类型 {type}");
    }
}
