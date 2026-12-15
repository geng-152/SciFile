using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SciFile.App.Presentation;

internal static class FailureText
{
    // 项目本身给出的提示可能包含已完成的操作、文件名和解决办法，不能被通用提示覆盖。
    public static string Describe(Exception error) => error switch
    {
        UnauthorizedAccessException => "系统拒绝了 SciFile 的访问请求。请检查程序是否受限，以及文件夹的读写权限。",
        PathTooLongException => "文件位置太长。请检查所在文件夹的层数和文件名长度。",
        IOException io when (io.HResult & 0xffff) is 32 or 33 =>
            "文件正被其他程序使用。请先保存并关闭该文件，再重试。",
        IOException io when (io.HResult & 0xffff) is 39 or 112 =>
            "磁盘空间不足。请腾出空间后重试。",
        SqliteException { SqliteErrorCode: 5 or 6 } =>
            "项目正在使用中。请检查是否在其他窗口打开了同一项目，稍后再试。",
        SqliteException { SqliteErrorCode: 8 } =>
            "当前只能查看项目。请检查项目文件夹是否允许写入。",
        SqliteException { SqliteErrorCode: 13 } => "磁盘空间不足。请腾出空间后重试。",
        SqliteException { SqliteErrorCode: 11 or 26 } =>
            "项目的整理信息可能已损坏。请保留原项目，尝试打开解压后的备份。",
        SqliteException => "无法读写项目的整理信息。请检查项目文件夹能否正常访问，然后重试。",
        JsonException or System.Xml.XmlException =>
            "无法识别文件内容。请检查文件是否完整，或尝试用原来的程序打开。",
        _ => error.Message
    };
}
