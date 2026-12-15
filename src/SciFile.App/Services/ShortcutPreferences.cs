using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SciFile.App.Presentation;

namespace SciFile.App.Services;

public sealed class ShortcutPreferences : INotifyPropertyChanged
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        IgnoreReadOnlyProperties = true,
        WriteIndented = true
    };
    private Dictionary<ShortcutAction, ShortcutGesture?> _bindings = WorkspaceShortcuts.Defaults();
    private string? _filePath;

    public event PropertyChangedEventHandler? PropertyChanged;
    public string? LoadWarning { get; private set; }
    public string this[string action] => Enum.TryParse(action, out ShortcutAction id) &&
        _bindings.TryGetValue(id, out var gesture) ? gesture?.ToString() ?? "" : "";
    public Dictionary<ShortcutAction, ShortcutGesture?> Snapshot() => new(_bindings);
    public bool TryResolve(ShortcutGesture gesture, out ShortcutAction action) =>
        WorkspaceShortcuts.TryResolve(_bindings, gesture, out action);

    public async Task LoadAsync(string dataRoot)
    {
        _filePath = Path.Combine(dataRoot, "shortcuts.json");
        try
        {
            if (!File.Exists(_filePath)) return;
            await using var stream = File.OpenRead(_filePath);
            var overrides = await JsonSerializer.DeserializeAsync<Dictionary<string, ShortcutGesture?>>(stream, JsonOptions)
                            ?? throw new JsonException("快捷键文件为空。");
            var loaded = new Dictionary<ShortcutAction, ShortcutGesture?>();
            foreach (var (name, gesture) in overrides)
                if (Enum.TryParse(name, out ShortcutAction id) && Enum.IsDefined(id)) loaded[id] = gesture;
            // 新增动作的默认键可能已被旧版的自定义绑定占用，优先保留用户设置。
            var occupied = loaded.Values.ToHashSet();
            foreach (var definition in WorkspaceShortcuts.Definitions)
                loaded.TryAdd(definition.Action, occupied.Contains(definition.Default) ? null : definition.Default);
            Validate(loaded);
            Apply(loaded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            LoadWarning = "无法读取快捷键设置，已使用默认方案。保存后将使用新的方案。";
        }
    }

    public async Task SaveAsync(Dictionary<ShortcutAction, ShortcutGesture?> bindings)
    {
        Validate(bindings);
        if (_filePath is { } file)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var overrides = WorkspaceShortcuts.Definitions.Where(d => bindings[d.Action] != d.Default)
                    .ToDictionary(d => d.Action.ToString(), d => bindings[d.Action]);
                await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                    await JsonSerializer.SerializeAsync(stream, overrides, JsonOptions);
                File.Move(temp, file, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        LoadWarning = null;
        Apply(new(bindings));
    }

    private static void Validate(Dictionary<ShortcutAction, ShortcutGesture?> bindings)
    {
        var seen = new HashSet<ShortcutGesture>();
        foreach (var definition in WorkspaceShortcuts.Definitions)
        {
            if (!bindings.TryGetValue(definition.Action, out var gesture) ||
                gesture is { } key && (!key.IsAssignable || !seen.Add(key)))
                throw new InvalidDataException($"快捷键无效或冲突：{definition.Label}。");
        }
    }

    private void Apply(Dictionary<ShortcutAction, ShortcutGesture?> bindings)
    {
        _bindings = bindings;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
    }
}
