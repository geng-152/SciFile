using System.IO;

namespace SciFile.App.Services;

// A machine preference. Neither reading nor toggling it opens a project database.
internal sealed class GraphPreferences(string root)
{
    private readonly string _path = Path.Combine(root, "graph-acceleration.txt");

    internal bool Read()
    {
        try { return !File.Exists(_path) || File.ReadAllText(_path).Trim() != "0"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"graph preference: {e.Message}");
            return false;
        }
    }

    internal void Save(bool enabled)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, enabled ? "1" : "0");
            File.Move(temp, _path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
