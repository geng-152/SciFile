using System.Windows;

namespace SciFile.App.Services;

internal sealed class ClipboardText(Action<string> write)
{
    public static ClipboardText Desktop { get; } = new(Clipboard.SetText);

    public bool TryCopy(string text)
    {
        try { write(text); return true; }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
    }

    public string Copy(string text, string success) =>
        TryCopy(text) ? success : "剪贴板暂时不可用，请重试。";
}
