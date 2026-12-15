using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SciFile.App.ViewModels;

namespace SciFile.App;

/// <summary>
/// 右栏属性行的展示/编辑交互：点击或 F2 进入编辑，Enter 或真正离开行保存，Esc 取消。
/// 草稿一律留在 ViewModel，视图层只负责焦点、按键与「是否离开当前行」的判断。
/// 「是否离开」统一交给 <see cref="ScheduleFieldEditCommitCheck"/>：延迟一轮再检查焦点与行内弹层，
/// 避免下拉弹出层、输入法、后台自动保存等瞬时状态被误判成用户离开。
/// </summary>
public partial class MainWindow
{
    private bool _inspectorTabSyncing;

    /// <summary>只保留最新一次离行检查；后续点击/焦点变化会取消较早的检查。</summary>
    private int _fieldCommitCheckVersion;

    private static bool IsFieldRowFocus(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is Border { Name: "FieldRow" })
            {
                return true;
            }

            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }

        return false;
    }

    /// <summary>行内的按钮、输入框、下拉和日期弹层都属于当前属性的编辑范围。</summary>
    private static bool IsRowInteractiveChild(DependencyObject? source) =>
        FindAncestor<ButtonBase>(source) is not null ||
        FindAncestor<TextBoxBase>(source) is not null ||
        FindAncestor<ComboBox>(source) is not null ||
        FindAncestor<DatePicker>(source) is not null ||
        FindAncestor<ScrollBar>(source) is not null;

    private static bool IsRowPopupOpen(FrameworkElement row) =>
        Descendants(row).OfType<Popup>().Any(popup => popup.IsOpen) ||
        Descendants(row).OfType<ComboBox>().Any(box => box.IsDropDownOpen) ||
        Descendants(row).OfType<DatePicker>().Any(picker => picker.IsDropDownOpen);

    /// <summary>日期行的日历按钮：在同组的 Panel 里找到行内 Popup 并切换。</summary>
    private void OnDateFieldCalendarClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement button || FindDateFieldPopup(button) is not { } popup)
        {
            return;
        }

        popup.IsOpen = !popup.IsOpen;
    }

    /// <summary>选中日期后收起日历弹层；与按钮/弹层同属当前行的编辑范围。</summary>
    private void OnDateFieldCalendarSelected(object sender, SelectionChangedEventArgs e)
    {
        if (sender is Calendar calendar && FindPopupAncestor(calendar) is { } popup)
        {
            popup.IsOpen = false;
        }
    }

    /// <summary>日历弹层里按 Esc 先收起弹层，再按一次才取消整行草稿。</summary>
    private void OnDateFieldCalendarKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not Key.Escape || sender is not Calendar calendar || FindPopupAncestor(calendar) is not { } popup)
        {
            return;
        }

        e.Handled = true;
        popup.IsOpen = false;
    }

    private static Popup? FindDateFieldPopup(DependencyObject start)
    {
        for (DependencyObject? cur = start; cur is not null; cur = NextParent(cur))
        {
            if (cur is Panel panel)
            {
                foreach (UIElement child in panel.Children)
                {
                    if (child is Popup popup)
                    {
                        return popup;
                    }
                }
            }
        }

        return null;
    }

    private static Popup? FindPopupAncestor(DependencyObject start)
    {
        for (DependencyObject? cur = NextParent(start); cur is not null; cur = NextParent(cur))
        {
            if (cur is Popup popup)
            {
                return popup;
            }
        }

        return null;
    }

    private FrameworkElement? FindFieldRow(EditableFieldViewModel editor) =>
        Descendants(FieldEditorsHost).OfType<Border>()
            .FirstOrDefault(row => row.Name == "FieldRow" && ReferenceEquals(row.DataContext, editor));

    /// <summary>点击/焦点是否仍属于这一行的弹层（下拉列表不在行的视觉树里，但逻辑父链能回到行内的 Popup）。</summary>
    private static bool IsInsideRowPopup(FrameworkElement row, DependencyObject? element)
    {
        for (DependencyObject? cur = element; cur is not null; cur = NextParent(cur))
        {
            if (cur is Popup popup && popup.IsOpen && row.IsAncestorOf(popup))
            {
                return true;
            }
        }

        return false;
    }

    private static DependencyObject? NextParent(DependencyObject element) =>
        System.Windows.LogicalTreeHelper.GetParent(element) ??
        (element is Visual visual ? VisualTreeHelper.GetParent(visual) : null);

    /// <summary>单次离行判定：延迟一轮后重新检查焦点与弹层，任一仍在行内就不提交。</summary>
    private void ScheduleFieldEditCommitCheck(FrameworkElement row, EditableFieldViewModel editor, string reason)
    {
        int version = ++_fieldCommitCheckVersion;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(async () =>
        {
            if (version != _fieldCommitCheckVersion ||
                !editor.IsEditing ||
                !ReferenceEquals(_viewModel.ActiveFieldEditor, editor))
            {
                return;
            }

            if (row.IsKeyboardFocusWithin)
            {
                TraceFieldCommit($"keep:{reason}:focus-in-row");
                return;
            }

            if (IsRowPopupOpen(row))
            {
                TraceFieldCommit($"keep:{reason}:popup-open");
                return;
            }

            if (Keyboard.FocusedElement is DependencyObject focused && IsInsideRowPopup(row, focused))
            {
                TraceFieldCommit($"keep:{reason}:focus-in-popup");
                return;
            }

            TraceFieldCommit($"commit:{reason}");
            await CommitFieldEditFromRowAsync(row, editor);
        }));
    }

    [System.Diagnostics.Conditional("DEBUG")]
    private static void TraceFieldCommit(string message) => Console.WriteLine($"ui-trace: field-edit {message}");

    private static Control? FirstEditorControl(FrameworkElement row)
    {
        foreach (DependencyObject element in Descendants(row))
        {
            if (element is not Control { IsVisible: true, IsEnabled: true, Focusable: true } visible)
            {
                continue;
            }

            // 可编辑下拉内部也有 TextBox；进入编辑时焦点必须落在「值」编辑器，而不是单位下拉里。
            if (visible is TextBoxBase textBox && FindAncestor<ComboBox>(textBox) is null &&
                FindAncestor<DatePicker>(textBox) is null)
            {
                return textBox;
            }

            if (visible is ComboBox comboBox && (comboBox.IsEditable || comboBox.HasItems)) return comboBox;
            if (visible is DatePicker datePicker) return datePicker;
        }

        return null;
    }

    private async void OnFieldRowPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { DataContext: EditableFieldViewModel editor } row || editor.IsEditing)
        {
            return;
        }

        if (IsRowInteractiveChild(e.OriginalSource as DependencyObject))
        {
            return;
        }

        e.Handled = true;
        row.Focus();
        await BeginFieldEditFromUiAsync(editor);
    }

    private async Task BeginFieldEditFromUiAsync(EditableFieldViewModel editor)
    {
        if (!await _viewModel.BeginFieldEditAsync(editor))
        {
            return;
        }

        // 等编辑器模板真正可见后再把焦点送进输入框。
        await Dispatcher.InvokeAsync(
            () => FocusFirstEditorInput(editor),
            DispatcherPriority.Input);
    }

    private void FocusFirstEditorInput(EditableFieldViewModel editor)
    {
        if (FindFieldRow(editor) is not { } row)
        {
            return;
        }

        FirstEditorControl(row)?.Focus();
    }

    private async void OnFieldRowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not Border { DataContext: EditableFieldViewModel editor } row)
        {
            return;
        }

        // 中文输入法组字期间的 Enter 只确认组字，不能提交属性。
        if (e.Key == Key.ImeProcessed)
        {
            return;
        }

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.F2)
        {
            if (editor.IsEditing)
            {
                return;
            }

            e.Handled = true;
            await BeginFieldEditFromUiAsync(editor);
            return;
        }

        if (key == Key.Enter)
        {
            // 打开的下拉框先确认候选；收起时，值框、单位和勾选框的 Enter 都确认属性。
            if (IsRowPopupOpen(row) ||
                e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) is not null)
            {
                return;
            }

            e.Handled = true;
            if (e.IsRepeat) return;
            if (editor.IsEditing)
            {
                await CommitFieldEditFromRowAsync(row, editor);
            }
            else
            {
                await BeginFieldEditFromUiAsync(editor);
            }

            return;
        }

        if (key == Key.Escape && (editor.IsEditing || editor.IsNewlyCreated) && !IsRowPopupOpen(row))
        {
            e.Handled = true;
            await _viewModel.CancelFieldEditAsync(editor);
            if (editor.IsNewlyCreated) FieldInputBox.Focus();
            else row.Focus();
        }
    }

    private async Task CommitFieldEditFromRowAsync(FrameworkElement row, EditableFieldViewModel editor)
    {
        if (!await _viewModel.CommitActiveFieldEditAsync())
        {
            FirstEditorControl(row)?.Focus();
            return;
        }

        row.Focus();
    }

    private void OnFieldRowLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not Border { DataContext: EditableFieldViewModel editor } row || !editor.IsEditing)
        {
            return;
        }

        // 焦点在行内或本行弹层里移动（含下拉列表接管焦点）不算离开。
        if (e.NewFocus is DependencyObject next &&
            (ReferenceEquals(next, row) || row.IsAncestorOf(next) || IsInsideRowPopup(row, next)))
        {
            return;
        }

        ScheduleFieldEditCommitCheck(row, editor, "lost-keyboard-focus");
    }

    /// <summary>点击属性行之外的位置：排队保存当前行；行内与行内弹层的点击交给该行自己的处理。</summary>
    private void OnWindowFieldEditPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.ActiveFieldEditor is not { } editor || FindFieldRow(editor) is not { } row)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source &&
            (IsFieldRowFocus(source) || IsInsideRowPopup(row, source)))
        {
            return;
        }

        ScheduleFieldEditCommitCheck(row, editor, "click-outside-row");
    }

    private async void OnInspectorTabsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // SelectionChanged 是冒泡事件：页签内的下拉框、列表每次选中都会把它冒泡到 TabControl。
        // 只有页签自身切换才需要离开属性行；否则单位/单选下拉一选中就会把输入中的行提交并收起。
        if (!ReferenceEquals(e.OriginalSource, RightInspectorTabs))
        {
            return;
        }

        if (IsLoaded) _viewModel.SetInspectorVisibility(RightPane.IsVisible, RightInspectorTabs.SelectedIndex == 0);
        if (!IsLoaded || _inspectorTabSyncing || !_viewModel.HasUncommittedFieldDraft)
        {
            return;
        }

        if (await _viewModel.TryLeaveFieldEditAsync())
        {
            return;
        }

        _inspectorTabSyncing = true;
        try
        {
            RightInspectorTabs.SelectedItem = PropertiesInspectorTab;
        }
        finally
        {
            _inspectorTabSyncing = false;
        }

        _viewModel.StatusText = "属性输入有误，已停留在属性页；改正或按 Esc 取消后才能切换";
    }
}
