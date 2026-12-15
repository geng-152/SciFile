using CommunityToolkit.Mvvm.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SciFile.App.Presentation;
using SciFile.App.Services;

namespace SciFile.App.Dialogs;

public sealed partial class ShortcutsWindow : Window
{
    private sealed partial class ShortcutRow(ShortcutDefinition definition, ShortcutGesture? gesture) : ObservableObject
    {
        public ShortcutDefinition Definition { get; } = definition;
        public string DisplayText => Gesture?.ToString() ?? "未设置";
        public bool CanRestore => Gesture != Definition.Default;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(DisplayText), nameof(CanRestore))]
        private ShortcutGesture? _gesture = gesture;
    }

    private readonly ShortcutPreferences _preferences;
    private readonly ShortcutRow[] _rows;
    private bool _saving;

    public ShortcutsWindow()
    {
        _preferences = (Application.Current as App)?.Shortcuts ?? new();
        var snapshot = _preferences.Snapshot();
        _rows = WorkspaceShortcuts.Definitions.Select(d => new ShortcutRow(d, snapshot[d.Action])).ToArray();
        InitializeComponent();
        Rows.ItemsSource = _rows;
        Status.Text = _preferences.LoadWarning ?? "";
        Closing += (_, e) => e.Cancel = _saving;
    }

    private void CaptureShortcut(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: ShortcutRow row } || e.Key == Key.Tab) return;
        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            SaveButton.Focus();
            Status.Text = "";
            return;
        }
        if (e.IsRepeat || key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift) return;

        if (key == Key.Back && Keyboard.Modifiers == ModifierKeys.None)
        {
            SetGesture(row, null);
            return;
        }
        var gesture = new ShortcutGesture(key, Keyboard.Modifiers);
        if (!gesture.IsAssignable || Keyboard.IsKeyDown(Key.RightAlt))
        {
            Status.Text = "请按一个可用的快捷键。";
            return;
        }
        SetGesture(row, gesture);
    }

    private void RestoreItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ShortcutRow row }) SetGesture(row, row.Definition.Default);
    }

    private void RestoreAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows) row.Gesture = row.Definition.Default;
        Status.Text = "";
    }

    private void SetGesture(ShortcutRow row, ShortcutGesture? gesture)
    {
        if (gesture is not null && _rows.FirstOrDefault(other => other != row && other.Gesture == gesture) is { } occupied)
        {
            Status.Text = $"{gesture} 已用于「{occupied.Definition.Label}」。请先修改该项。";
            return;
        }
        row.Gesture = gesture;
        Status.Text = "";
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving) return;
        _saving = true;
        ShortcutLayout.IsEnabled = false;
        try
        {
            await _preferences.SaveAsync(_rows.ToDictionary(row => row.Definition.Action, row => row.Gesture));
            _saving = false;
            Close();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Status.Text = $"无法保存快捷键：{FailureText.Describe(ex)}";
        }
        finally
        {
            _saving = false;
            ShortcutLayout.IsEnabled = true;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
