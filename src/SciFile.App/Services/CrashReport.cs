using System.IO;
using SciFile.App.Presentation;

namespace SciFile.App.Services;

internal sealed class CrashReport
{
    private CrashReport(string summary, bool saved) => (Summary, Saved) = (summary, saved);

    public string Summary { get; }
    public bool Saved { get; }
    public string LogStatus => Saved ? "日志已保存在本机。" : "日志写入失败，请记下故障编号。";

    public static CrashReport Write(string directory, string source, Exception error)
    {
        string summary = ReleaseInfo.Summary(Guid.CreateVersion7(), DateTimeOffset.Now, error);
        try
        {
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "crash.log"), $"{summary}\n{source}\n{error}\n\n");
            return new(summary, true);
        }
        catch
        {
            // Reporting must remain available even if the disk is full or exception formatting fails.
            return new(summary, false);
        }
    }
}
