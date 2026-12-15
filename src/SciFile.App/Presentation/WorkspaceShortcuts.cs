using System.Windows.Input;

namespace SciFile.App.Presentation;

public enum ShortcutAction
{
    Search, Filters, Refresh, Back, Forward, LeftPane, RightPane,
    SelectAll, OpenRecord, CopyPaths, Favorite, AddTag, AddRelation, BatchEdit,
    ManageProjects, NewProject, Trash, Undo, OpenGlobalRelationGraph,
    SplitSideBySide, SplitStacked
}

public readonly record struct ShortcutGesture(Key Key, ModifierKeys Modifiers = ModifierKeys.None)
{
    public bool IsAssignable
    {
        get
        {
            const ModifierKeys supported = ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt;
            if ((Modifiers & ~supported) != 0 || !Enum.IsDefined(Key)) return false;
            if (Key is >= Key.F1 and <= Key.F24)
                return Key != Key.F10 && !(Key == Key.F4 && Modifiers.HasFlag(ModifierKeys.Alt));
            if (Key is >= Key.Left and <= Key.Down) return Modifiers != ModifierKeys.None;
            if (Key is Key.Enter or Key.Delete)
                return !(Key == Key.Delete && Modifiers.HasFlag(ModifierKeys.Control) && Modifiers.HasFlag(ModifierKeys.Alt));
            return Modifiers != ModifierKeys.None &&
                   (Key is >= Key.D0 and <= Key.Z or >= Key.NumPad0 and <= Key.Divide
                    or Key.OemTilde or Key.OemMinus or Key.OemPlus or Key.OemOpenBrackets or Key.OemCloseBrackets
                    or Key.OemPipe or Key.OemSemicolon or Key.OemQuotes or Key.OemComma or Key.OemPeriod or Key.OemQuestion);
        }
    }

    public override string ToString()
    {
        string key = Key switch
        {
            Key.Left => "←", Key.Right => "→", Key.Up => "↑", Key.Down => "↓", Key.Enter => "Enter",
            Key.OemOpenBrackets => "[", Key.OemCloseBrackets => "]",
            Key.OemMinus => "-", Key.OemPlus => "=", Key.OemTilde => "`",
            Key.OemSemicolon => ";", Key.OemQuotes => "'", Key.OemPipe => "\\",
            Key.OemComma => ",", Key.OemPeriod => ".", Key.OemQuestion => "/",
            >= Key.D0 and <= Key.D9 => (Key - Key.D0).ToString(),
            _ => Key.ToString()
        };
        return (Modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") +
               (Modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") +
               (Modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") + key;
    }
}

public sealed record ShortcutDefinition(ShortcutAction Action, string Label, ShortcutGesture Default);

public static class WorkspaceShortcuts
{
    private const ModifierKeys Ctrl = ModifierKeys.Control;
    private const ModifierKeys CtrlShift = ModifierKeys.Control | ModifierKeys.Shift;

    public static IReadOnlyList<ShortcutDefinition> Definitions { get; } = Array.AsReadOnly(new ShortcutDefinition[]
    {
        new(ShortcutAction.Search, "搜索", new(Key.F, Ctrl)),
        new(ShortcutAction.Filters, "打开筛选", new(Key.F, CtrlShift)),
        new(ShortcutAction.Refresh, "刷新当前列表", new(Key.F5)),
        new(ShortcutAction.Back, "返回上一页", new(Key.Left, ModifierKeys.Alt)),
        new(ShortcutAction.Forward, "前往下一页", new(Key.Right, ModifierKeys.Alt)),
        new(ShortcutAction.OpenGlobalRelationGraph, "全局关系图", new(Key.G, CtrlShift)),
        new(ShortcutAction.LeftPane, "展开或收起左栏", new(Key.OemOpenBrackets, CtrlShift)),
        new(ShortcutAction.RightPane, "展开或收起右栏", new(Key.OemCloseBrackets, CtrlShift)),
        new(ShortcutAction.SplitSideBySide, "左右分栏", new(Key.OemPipe, Ctrl)),
        new(ShortcutAction.SplitStacked, "上下分栏", new(Key.OemPipe, CtrlShift)),
        new(ShortcutAction.SelectAll, "选中已加载的记录", new(Key.A, Ctrl)),
        new(ShortcutAction.OpenRecord, "打开文件或编辑记录", new(Key.Enter)),
        new(ShortcutAction.CopyPaths, "复制文件路径", new(Key.C, CtrlShift)),
        new(ShortcutAction.Favorite, "切换收藏", new(Key.D, Ctrl)),
        new(ShortcutAction.AddTag, "添加标签", new(Key.T, CtrlShift)),
        new(ShortcutAction.AddRelation, "添加关系", new(Key.L, CtrlShift)),
        new(ShortcutAction.BatchEdit, "批量编辑", new(Key.E, CtrlShift)),
        new(ShortcutAction.ManageProjects, "打开项目管理", new(Key.O, Ctrl)),
        new(ShortcutAction.NewProject, "新建项目", new(Key.N, CtrlShift)),
        new(ShortcutAction.Trash, "将记录移入回收站", new(Key.Delete)),
        new(ShortcutAction.Undo, "撤销", new(Key.Z, Ctrl))
    });

    public static Dictionary<ShortcutAction, ShortcutGesture?> Defaults() =>
        Definitions.ToDictionary(d => d.Action, d => (ShortcutGesture?)d.Default);

    public static bool TryResolve(IReadOnlyDictionary<ShortcutAction, ShortcutGesture?> bindings,
        ShortcutGesture gesture, out ShortcutAction action)
    {
        foreach (var (candidate, bound) in bindings)
        {
            if (bound == gesture)
            {
                action = candidate;
                return true;
            }
        }

        action = default;
        return false;
    }
}
