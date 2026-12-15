using SciFile.App.Controls;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using SciFile.Core.Domain;
using SciFile.Core.Services;

namespace SciFile.App.Dialogs;

public sealed partial class MetadataManagementWindow
{
    private static void ConfigureDialog(Window window, StackPanel form, FrameworkElement actions)
    {
        window.Height = double.NaN;
        window.SizeToContent = SizeToContent.Height;
        window.MaxHeight = Math.Max(300, SystemParameters.WorkArea.Height - 80);
        var root = new DockPanel { Margin = new Thickness(16) };
        actions.Margin = new Thickness(0, 14, 0, 0);
        DockPanel.SetDock(actions, Dock.Bottom); root.Children.Add(actions);
        form.Margin = new Thickness(0);
        root.Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        window.Content = root;
    }
    private readonly TextBlock _operationStatus = new() { TextWrapping = TextWrapping.Wrap };
    private FrameworkElement? _choicesSection;
    private bool _operationRunning;
    private TextBox? _fieldName;
    private ComboBox? _fieldType;
    private TextBlock? _lockedType;
    private TextBox? _fieldUnit;
    private StackPanel? _fieldEditor;
    private bool _syncingFieldEditor;
    private bool _fieldEditorDirty;
    private long? _editingFieldId;

    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };
    private static Button ActionButton(string text) => new() { Content = text, Margin = new Thickness(0, 0, 6, 4), MinHeight = 30, Padding = new Thickness(10, 4, 10, 4) };
    private static void InRow(Grid grid, UIElement element, int row) { Grid.SetRow(element, row); grid.Children.Add(element); }

    private ListBox MultiList(System.Collections.IEnumerable source)
    {
        var list = new ListBox { ItemsSource = source, SelectionMode = SelectionMode.Extended, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        list.SetResourceReference(BackgroundProperty, "App.Card.Background");
        list.SetResourceReference(ForegroundProperty, "App.Button.Foreground");
        list.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "App.MetadataListItem");
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        return list;
    }

    private static DataTemplate SelectionTemplate<T>(Func<T, string> name, Func<T, string>? description = null)
    {
        var row = new FrameworkElementFactory(typeof(DockPanel));
        row.SetValue(FrameworkElement.MarginProperty, new Thickness(4));
        var check = new FrameworkElementFactory(typeof(CheckBox));
        check.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        check.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        check.SetBinding(ToggleButton.IsCheckedProperty, new Binding("IsSelected") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ListBoxItem), 1), Mode = BindingMode.TwoWay });
        check.SetValue(FrameworkElement.ToolTipProperty, "选中此项，可批量操作");
        row.AppendChild(check);
        var stack = new FrameworkElementFactory(typeof(StackPanel));
        var title = CreateTextFactory(name);
        title.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        stack.AppendChild(title);
        if (description is not null)
        {
            var caption = CreateTextFactory(description);
            caption.SetValue(TextBlock.FontSizeProperty, 11.0);
            caption.SetValue(UIElement.OpacityProperty, 0.7);
            caption.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
            stack.AppendChild(caption);
        }
        row.AppendChild(stack);
        return new DataTemplate { VisualTree = row };
    }

    private (ListBox, ListBox, TextBlock) BuildFieldsTab(out TabItem tab)
    {
        var grid = new Grid { Margin = new Thickness(8) };
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var toolbar = new WrapPanel();
        var create = ActionButton("＋ 新建属性…"); var delete = ActionButton("删除所选…"); var all = ActionButton("全选");
        var search = new TextBox { Width = 190, MinHeight = 30, Tag = "搜索属性…", Margin = new Thickness(0, 0, 8, 4) };
        toolbar.Children.Add(search); toolbar.Children.Add(create); toolbar.Children.Add(delete); toolbar.Children.Add(all);
        InRow(grid, toolbar, 0);
        var body = new Grid { Margin = new Thickness(0, 8, 0, 8) };
        body.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new() { Width = new GridLength(16) });
        body.ColumnDefinitions.Add(new() { Width = new GridLength(1.1, GridUnitType.Star) });
        var list = MultiList(_fields);
        list.Name = "ManagedFieldsList";
        search.TextChanged += (_, _) => { list.UnselectAll(); list.Items.Filter = item => item is FieldUsageStats f && f.Name.Contains(search.Text.Trim(), StringComparison.OrdinalIgnoreCase); };
        list.ItemTemplate = SelectionTemplate<FieldUsageStats>(f => f.Name,
            f => $"{FieldDataTypeHelper.ToDisplayLabel(f.DataType)} · {f.ObjectCount} 条记录 · {f.TemplateCount} 个模板");
        body.Children.Add(list);

        var detail = new StackPanel();
        detail.Children.Add(new TextBlock { Text = "编辑属性设置", FontWeight = FontWeights.SemiBold, FontSize = 15 });
        var selectionHint = Label(string.Empty); selectionHint.Opacity = 0.7; detail.Children.Add(selectionHint);
        _fieldEditor = new StackPanel();
        _fieldEditor.Children.Add(Label("属性名称")); _fieldName = new TextBox { MinHeight = 32 }; _fieldEditor.Children.Add(_fieldName);
        _fieldEditor.Children.Add(Label("属性类型")); _fieldType = new OptionComboBox { DisplayMemberPath = nameof(FieldTypeOption.Label), MinHeight = 32 }; _fieldEditor.Children.Add(_fieldType);
        _lockedType = Label(""); _fieldEditor.Children.Add(_lockedType);
        var unitLabel = Label("默认单位"); _fieldEditor.Children.Add(unitLabel);
        _fieldUnit = new TextBox { MinHeight = 32, ToolTip = "填写新值时使用此单位" }; _fieldEditor.Children.Add(_fieldUnit);
        _fieldType.SelectionChanged += (_, _) =>
        {
            bool numeric = _fieldType.SelectedItem is FieldTypeOption t && t.Type is FieldDataType.Number or FieldDataType.NumberWithUnit or FieldDataType.NumberRange;
            unitLabel.Visibility = _fieldUnit.Visibility = numeric ? Visibility.Visible : Visibility.Collapsed;
        };
        var editActions = new WrapPanel { Margin = new Thickness(0, 12, 0, 12) };
        var save = ActionButton("保存修改"); var cancel = ActionButton("取消修改"); editActions.Children.Add(save); editActions.Children.Add(cancel); _fieldEditor.Children.Add(editActions);
        detail.Children.Add(_fieldEditor);

        var choiceSection = new StackPanel(); _choicesSection = choiceSection;
        var choiceHeader = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        choiceSection.Children.Add(choiceHeader);
        var choiceActions = new WrapPanel { Margin = new Thickness(0, 6, 0, 4) };
        var addChoice = ActionButton("新增选项…"); var renameChoice = ActionButton("重命名…"); var deleteChoice = ActionButton("删除选项…");
        choiceActions.Children.Add(addChoice); choiceActions.Children.Add(renameChoice); choiceActions.Children.Add(deleteChoice); choiceSection.Children.Add(choiceActions);
        var choices = MultiList(_choices); choices.MinHeight = 100; choices.MaxHeight = 200;
        choices.ItemTemplate = SelectionTemplate<FieldChoiceDto>(c => c.Label); choiceSection.Children.Add(choices); detail.Children.Add(choiceSection);
        var scroll = new ScrollViewer { Content = detail, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 8, 0) };
        Grid.SetColumn(scroll, 2); body.Children.Add(scroll); InRow(grid, body, 1);
        InRow(grid, _operationStatus, 2);

        void SyncEditor()
        {
            _syncingFieldEditor = true;
            try
            {
            var selected = list.SelectedItems.Cast<FieldUsageStats>().ToArray();
            delete.IsEnabled = selected.Length > 0;
            bool single = selected.Length == 1;
            _fieldEditor.IsEnabled = single;
            _fieldEditor.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
            selectionHint.Text = selected.Length > 1 ? $"已选 {selected.Length} 项" : string.Empty;
            selectionHint.Visibility = selected.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (single)
            {
                FieldUsageStats f = selected[0]; _fieldName.Text = f.Name;
                _editingFieldId = f.FieldId;
                _fieldType.ItemsSource = EditableFieldTypes.Append(f.DataType).Distinct().Select(t => new FieldTypeOption(t, FieldDataTypeHelper.ToDisplayLabel(t))).ToArray();
                _fieldType.SelectedItem = _fieldType.Items.Cast<FieldTypeOption>().First(t => t.Type == f.DataType);
                _fieldType.IsEnabled = f.ObjectCount == 0;
                _fieldType.Visibility = f.ObjectCount == 0 ? Visibility.Visible : Visibility.Collapsed;
                _lockedType.Text = $"{FieldDataTypeHelper.ToDisplayLabel(f.DataType)} · 不能更改类型";
                _lockedType.Visibility = f.ObjectCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                _lockedType.ToolTip = $"已有 {f.ObjectCount} 条记录使用此属性";
                _fieldUnit.Text = MetadataService.ParseDefaultUnit(f.FormatConfigJson) ?? "";
            }
            SyncChoicesForSelectedField();
            }
            finally { _syncingFieldEditor = false; }
        }
        void MarkDirty()
        {
            if (_syncingFieldEditor || _fieldEditor?.IsEnabled != true) return;
            _fieldEditorDirty = true; search.IsEnabled = false; all.IsEnabled = false;
            create.IsEnabled = delete.IsEnabled = choiceActions.IsEnabled = false;
            _operationStatus.Text = "有未保存的修改";
        }
        _fieldName.TextChanged += (_, _) => MarkDirty(); _fieldUnit.TextChanged += (_, _) => MarkDirty(); _fieldType.SelectionChanged += (_, _) => MarkDirty();
        list.SelectionChanged += (_, _) =>
        {
            if (_syncingFieldEditor) return;
            if (_fieldEditorDirty)
            {
                _syncingFieldEditor = true;
                list.UnselectAll(); list.SelectedItem = _fields.FirstOrDefault(f => f.FieldId == _editingFieldId);
                _syncingFieldEditor = false; return;
            }
            SyncEditor();
        };
        cancel.Click += (_, _) => { _fieldEditorDirty = false; search.IsEnabled = all.IsEnabled = create.IsEnabled = choiceActions.IsEnabled = true; SyncEditor(); _operationStatus.Text = string.Empty; };
        all.Click += (_, _) => list.SelectAll();
        create.Click += async (_, _) =>
        {
            var result = PromptFieldEditor("新建属性", "", FieldDataType.Text, null, true, null); if (result is null) return;
            await RunOperationAsync(async () =>
            {
                long id = result.InitialChoices.Count > 0
                    ? await _metadata.CreateFieldDefinitionWithChoicesAsync(result.Name, result.DataType, result.InitialChoices)
                    : await _metadata.CreateFieldDefinitionAsync(result.Name, result.DataType, MetadataService.SerializeDefaultUnitConfig(null, result.DefaultUnit));
                Changed = true;
                await ReloadAllAsync(selectFieldId: id);
            });
        };
        save.Click += async (_, _) =>
        {
            if (list.SelectedItems.Count != 1 || list.SelectedItem is not FieldUsageStats f || _fieldType.SelectedItem is not FieldTypeOption t) return;
            await RunOperationAsync(async () => { await _metadata.UpdateFieldDefinitionAsync(f.FieldId, _fieldName.Text.Trim(), t.Type, MetadataService.SerializeDefaultUnitConfig(f.FormatConfigJson, _fieldUnit.Text)); _fieldEditorDirty = false; search.IsEnabled = all.IsEnabled = create.IsEnabled = choiceActions.IsEnabled = true; Changed = true; await ReloadAllAsync(selectFieldId: f.FieldId); });
        };
        delete.Click += async (_, _) =>
        {
            var selected = list.SelectedItems.Cast<FieldUsageStats>().ToArray();
            if (!ConfirmDelete("属性", selected.Select(f => f.Name), $"整个项目都会删除这些属性，包括已填写的内容和模板中的设置。\n共影响记录中的 {selected.Sum(f => f.ObjectCount)} 处属性和模板中的 {selected.Sum(f => f.TemplateCount)} 处设置。")) return;
            await RunOperationAsync(async () => { await _metadata.DeleteFieldDefinitionsAsync(selected.Select(f => f.FieldId)); Changed = true; await ReloadAllAsync(); });
        };
        addChoice.Click += async (_, _) =>
        {
            if (list.SelectedItem is not FieldUsageStats f) return;
            string? name = PromptName("新增选项", $"为“{f.Name}”添加公共选项：", ""); if (string.IsNullOrWhiteSpace(name)) return;
            await RunOperationAsync(async () => { await _metadata.AddFieldChoiceAsync(f.FieldId, name); Changed = true; await ReloadAllAsync(selectFieldId: f.FieldId); });
        };
        renameChoice.Click += async (_, _) =>
        {
            if (list.SelectedItem is not FieldUsageStats f || choices.SelectedItems.Count != 1 || choices.SelectedItem is not FieldChoiceDto c) return;
            string? name = PromptName("重命名选项", "输入新名称：", c.Label); if (string.IsNullOrWhiteSpace(name)) return;
            await RunOperationAsync(async () => { await _metadata.RenameFieldChoiceAsync(c.Id, name); Changed = true; await ReloadAllAsync(selectFieldId: f.FieldId); });
        };
        deleteChoice.Click += async (_, _) =>
        {
            if (list.SelectedItem is not FieldUsageStats f || choices.SelectedItem is not FieldChoiceDto c) return;
            if (!ConfirmDelete("选项", [c.Label], "记录中对此选项的选择也将移除。")) return;
            await RunOperationAsync(async () => { await _metadata.DeleteFieldChoiceAsync(c.Id); Changed = true; await ReloadAllAsync(selectFieldId: f.FieldId); });
        };
        tab = new TabItem { Header = "属性", Content = grid }; return (list, choices, choiceHeader);
    }

    private TreeView BuildTagsTab(out TabItem tab)
    {
        var grid = new Grid { Margin = new Thickness(8) };
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) }); grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var toolbar = new WrapPanel(); var create = ActionButton("＋ 新建顶层标签…"); var child = ActionButton("新建子标签…");
        var more = ActionButton("更多 ▾"); var delete = ActionButton("删除所选…"); var all = ActionButton("全选"); var clear = ActionButton("清除选择");
        foreach (var b in new[] { create, child, delete, all, clear, more }) toolbar.Children.Add(b);
        InRow(grid, toolbar, 0);
        var tree = new TreeView { ItemsSource = _tagRoots, AllowDrop = true, Padding = new Thickness(6) };
        tree.SetResourceReference(BackgroundProperty, "App.Card.Background"); tree.SetResourceReference(ForegroundProperty, "App.Button.Foreground");
        tree.ItemContainerStyle = (Style)FindResource("App.MetadataTreeItem");
        var status = Label(string.Empty); InRow(grid, status, 2);
        var template = new HierarchicalDataTemplate(typeof(TagTreeNode)) { ItemsSource = new Binding(nameof(TagTreeNode.Children)), ItemContainerStyle = tree.ItemContainerStyle };
        var row = new FrameworkElementFactory(typeof(StackPanel)); row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        var check = new FrameworkElementFactory(typeof(CheckBox)); check.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(TagTreeNode.IsChecked)) { Mode = BindingMode.TwoWay });
        check.AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler((_, _) => UpdateCount())); check.AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler((_, _) => UpdateCount()));
        row.AppendChild(check); var text = new FrameworkElementFactory(typeof(TextBlock)); text.SetBinding(TextBlock.TextProperty, new Binding(nameof(TagTreeNode.DisplayText))); text.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 4, 8, 4));
        text.SetValue(ToolTipProperty, "拖动名称可调整标签层级");
        row.AppendChild(text); template.VisualTree = row; tree.ItemTemplate = template;
        InRow(grid, tree, 1);
        TagTreeNode[] Nodes() => FlattenTags(_tagRoots).ToArray();
        void UpdateCount()
        {
            int count = Nodes().Count(n => n.IsChecked);
            delete.IsEnabled = count > 0;
            status.Text = $"已选 {count} 项";
            status.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        all.Click += (_, _) => { foreach (var n in Nodes()) n.IsChecked = true; UpdateCount(); }; clear.Click += (_, _) => { foreach (var n in Nodes()) n.IsChecked = false; UpdateCount(); };
        async Task CreateAsync(long? parent)
        {
            string? name = PromptName(parent is null ? "新建顶层标签" : "新建子标签", "输入标签名称：", ""); if (string.IsNullOrWhiteSpace(name)) return;
            await RunOperationAsync(async () => { long id = await _metadata.CreateTagAsync(name, parentId: parent); Changed = true; await ReloadAllAsync(selectTagId: id); });
        }
        create.Click += async (_, _) => await CreateAsync(null); child.Click += async (_, _) => { if (tree.SelectedItem is TagTreeNode n) await CreateAsync(n.Tag.TagId); };
        tree.SelectedItemChanged += (_, _) => child.IsEnabled = tree.SelectedItem is TagTreeNode; child.IsEnabled = false;
        var menu = new ContextMenu(); var rename = new MenuItem { Header = "重命名…" }; var move = new MenuItem { Header = "移动到…" }; var merge = new MenuItem { Header = "合并到…" }; menu.Items.Add(rename); menu.Items.Add(move); menu.Items.Add(merge);
        more.Click += (_, _) => { bool selected = tree.SelectedItem is TagTreeNode; rename.IsEnabled = move.IsEnabled = merge.IsEnabled = selected; menu.PlacementTarget = more; menu.IsOpen = true; };
        rename.Click += async (_, _) =>
        {
            if (tree.SelectedItem is not TagTreeNode n) return; string? name = PromptName("重命名标签", "输入新名称：", n.Tag.Name); if (string.IsNullOrWhiteSpace(name)) return;
            await RunOperationAsync(async () => { await _metadata.RenameTagAsync(n.Tag.TagId, name); Changed = true; await ReloadAllAsync(selectTagId: n.Tag.TagId); });
        };
        move.Click += async (_, _) =>
        {
            if (tree.SelectedItem is not TagTreeNode n) return;
            var options = new List<(long? Id, string Label)> { (null, "顶层标签") }; options.AddRange(_tags.Where(t => t.TagId != n.Tag.TagId && !IsDescendant(n, t.TagId)).Select(t => ((long?)t.TagId, t.HierarchyPath)));
            long? id = PromptPickTagOption("移动标签", "将这个标签放到哪里？", options, n.Tag.ParentId); if (id == long.MinValue) return;
            await RunOperationAsync(async () => { await _metadata.SetTagParentAsync(n.Tag.TagId, id); Changed = true; await ReloadAllAsync(selectTagId: n.Tag.TagId); });
        };
        merge.Click += async (_, _) =>
        {
            if (tree.SelectedItem is not TagTreeNode n) return;
            var options = _tags.Where(t => t.TagId != n.Tag.TagId && !IsDescendant(n, t.TagId)).Select(t => ((long?)t.TagId, t.HierarchyPath)).ToArray(); if (options.Length == 0) return;
            long? id = PromptPickTagOption("合并标签", $"将“{n.Tag.HierarchyPath}”合并到：", options, null); if (id is null or long.MinValue) return;
            await RunOperationAsync(async () =>
            {
                var preview = await _metadata.PreviewTagMergeAsync(n.Tag.TagId, id.Value);
                if (AppDialog.Show(this, $"将为 {preview.Item1} 条记录换上新标签，把 {preview.Item3} 个子标签移到新标签下，再删除原标签。继续吗？", "合并标签", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, "合并标签", "取消") != MessageBoxResult.Yes) return;
                await _metadata.MergeTagsAsync(n.Tag.TagId, id.Value); Changed = true; await ReloadAllAsync(selectTagId: id.Value);
            });
        };
        delete.Click += async (_, _) =>
        {
            var nodes = Nodes().Where(n => n.IsChecked).ToArray();
            int removedLinks = nodes.Sum(n => n.Tag.ObjectCount);
            TagTreeNode[] promoted = nodes.SelectMany(UncheckedDescendants).Distinct().ToArray();
            int keptLinks = promoted.Sum(n => n.Tag.ObjectCount);
            string consequence = promoted.Length == 0
                ? $"将在记录中移除所选标签，共 {removedLinks} 处。未选的子标签和记录都会保留。"
                : $"将在记录中移除所选标签，共 {removedLinks} 处。未勾选的 {promoted.Length} 个子标签会移到最外层，仍保留在原来的 {keptLinks} 处。不会删除记录。";
            if (!ConfirmDelete("标签", nodes.Select(n => n.Tag.HierarchyPath), consequence)) return;
            await RunOperationAsync(async () => { await _metadata.DeleteTagsAsync(nodes.Select(n => n.Tag.TagId)); Changed = true; await ReloadAllAsync(); UpdateCount(); });
        };
        tree.PreviewMouseLeftButtonDown += (_, e) => { _dragStartPoint = e.GetPosition(tree); _dragCandidate = FindAncestor<CheckBox>(e.OriginalSource as DependencyObject) is null && FindAncestor<ToggleButton>(e.OriginalSource as DependencyObject) is null ? FindTreeNodeFromSource(e.OriginalSource as DependencyObject) : null; };
        TagTreeNode? draggedTag = null;
        DropCueAdorner? dropCue = null;
        FrameworkElement? highlighted = null;
        const string tagFormat = "SciFile.TagHierarchy";
        void ClearCue()
        {
            dropCue?.Remove();
            dropCue = null;
            highlighted = null;
        }
        bool CanReparent(TagTreeNode source, TagTreeNode? target)
        {
            if (source.Tag.ParentId == target?.Tag.TagId ||
                target is not null && (target == source || IsDescendant(source, target.Tag.TagId))) return false;
            return !(target?.Children ?? _tagRoots).Any(sibling =>
                sibling.Tag.TagId != source.Tag.TagId &&
                string.Equals(sibling.Tag.Name, source.Tag.Name, StringComparison.OrdinalIgnoreCase));
        }
        tree.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate is null) return; Point p = e.GetPosition(tree);
            if (Math.Abs(p.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(p.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            draggedTag = _dragCandidate;
            _dragCandidate = null;
            try { DragDrop.DoDragDrop(tree, new DataObject(tagFormat, "tag"), DragDropEffects.Move); }
            finally { draggedTag = null; ClearCue(); }
        };
        tree.DragOver += (_, e) =>
        {
            var hit = e.OriginalSource as DependencyObject;
            var target = FindTreeNodeFromSource(hit);
            bool allowed = draggedTag is { } source && e.Data.GetDataPresent(tagFormat, false) && CanReparent(source, target);
            var anchor = allowed ? FindAncestor<TreeViewItem>(hit) as FrameworkElement ?? tree : null;
            if (anchor != highlighted)
            {
                ClearCue();
                highlighted = anchor;
                if (anchor is not null) dropCue = DropCueAdorner.Show(anchor, target is null ? "移到最外层" : "移到此标签下");
            }
            dropCue?.Move(tree, e.GetPosition(tree));
            e.Effects = allowed ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        };
        tree.DragLeave += (_, _) => ClearCue();
        tree.Drop += async (_, e) =>
        {
            ClearCue();
            e.Handled = true;
            e.Effects = DragDropEffects.None;
            if (draggedTag is not { } source || !e.Data.GetDataPresent(tagFormat, false)) return;
            var target = FindTreeNodeFromSource(e.OriginalSource as DependencyObject);
            if (!CanReparent(source, target)) return;
            e.Effects = DragDropEffects.Move;
            await RunOperationAsync(async () =>
            {
                await _metadata.SetTagParentAsync(source.Tag.TagId, target?.Tag.TagId);
                Changed = true;
                await ReloadAllAsync(selectTagId: source.Tag.TagId);
            });
        };
        UpdateCount(); tab = new TabItem { Header = "标签", Content = grid }; return tree;
    }

    private (ListBox, ListBox) BuildTemplatesTab(out TabItem tab)
    {
        var grid = new Grid { Margin = new Thickness(8) };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(16) }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1.5, GridUnitType.Star) });
        var left = new DockPanel(); var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) }; DockPanel.SetDock(toolbar, Dock.Top);
        var create = ActionButton("＋ 新建…"); var rename = ActionButton("重命名…"); var delete = ActionButton("删除所选…"); var all = ActionButton("全选"); foreach (var b in new[] { create, rename, delete, all }) toolbar.Children.Add(b); left.Children.Add(toolbar);
        var list = MultiList(_templates); list.Name = "ManagedTemplatesList"; list.ItemTemplate = SelectionTemplate<TemplateDto>(t => t.Name, t => $"{t.FieldIds.Count} 个属性"); left.Children.Add(list); grid.Children.Add(left);
        var right = new DockPanel(); Grid.SetColumn(right, 2); grid.Children.Add(right);
        var heading = new StackPanel(); DockPanel.SetDock(heading, Dock.Top); heading.Children.Add(new TextBlock { Text = "模板包含的属性", FontSize = 15, FontWeight = FontWeights.SemiBold });
        var actions = new WrapPanel(); var add = ActionButton("＋ 添加属性…"); var remove = ActionButton("移除所选属性"); var selectAll = ActionButton("全选属性"); foreach (var b in new[] { add, remove, selectAll }) actions.Children.Add(b); heading.Children.Add(actions); right.Children.Add(heading);
        remove.ToolTip = "仅从当前模板移除";
        var fields = MultiList(Array.Empty<TemplateFieldRow>()); fields.Name = "TemplateFieldsList";
        var template = SelectionTemplate<TemplateFieldRow>(r => r.Field.Name, r => $"{FieldDataTypeHelper.ToDisplayLabel(r.Field.DataType)} · {r.Summary}");
        // Default editor is a separate action on the focused row, not a checkbox with a second meaning.
        fields.ItemTemplate = template; right.Children.Add(fields);
        var editDefault = ActionButton("设置所选属性默认值…"); actions.Children.Add(editDefault);
        list.SelectionChanged += (_, _) => { rename.IsEnabled = list.SelectedItems.Count == 1; delete.IsEnabled = list.SelectedItems.Count > 0; add.IsEnabled = list.SelectedItems.Count == 1; RebuildTemplateFieldChecks(); };
        fields.SelectionChanged += (_, _) => { remove.IsEnabled = fields.SelectedItems.Count > 0; editDefault.IsEnabled = fields.SelectedItems.Count == 1; };
        all.Click += (_, _) => list.SelectAll(); selectAll.Click += (_, _) => fields.SelectAll();
        create.Click += async (_, _) => { string? name = PromptName("新建模板", "模板名称：", ""); if (string.IsNullOrWhiteSpace(name)) return; await RunOperationAsync(async () => { long id = await _metadata.SaveAsTemplateAsync(name, Array.Empty<long>()); Changed = true; await ReloadAllAsync(selectTemplateId: id); }); };
        rename.Click += async (_, _) => { if (list.SelectedItems.Count != 1 || list.SelectedItem is not TemplateDto t) return; string? name = PromptName("重命名模板", "模板名称：", t.Name); if (string.IsNullOrWhiteSpace(name)) return; await RunOperationAsync(async () => { await _metadata.RenameTemplateAsync(t.Id, name); Changed = true; await ReloadAllAsync(selectTemplateId: t.Id); }); };
        delete.Click += async (_, _) => { var selected = list.SelectedItems.Cast<TemplateDto>().ToArray(); if (!ConfirmDelete("模板", selected.Select(t => t.Name), "只删除模板。项目中的属性和已填写的内容都会保留。")) return; await RunOperationAsync(async () => { await _metadata.DeleteTemplatesAsync(selected.Select(t => t.Id)); Changed = true; await ReloadAllAsync(); }); };
        add.Click += async (_, _) =>
        {
            if (list.SelectedItems.Count != 1 || list.SelectedItem is not TemplateDto t) return;
            var available = _fields.Where(f => !t.FieldIds.Contains(f.FieldId)).ToArray();
            var picker = MultiList(available); picker.ItemTemplate = SelectionTemplate<FieldUsageStats>(f => f.Name, f => FieldDataTypeHelper.ToDisplayLabel(f.DataType));
            var win = new Window { Title = "选择要加入模板的属性", Width = 480, Height = 460, MinWidth = 360, MinHeight = 300, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var root = new DockPanel { Margin = new Thickness(14) }; var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) }; DockPanel.SetDock(footer, Dock.Bottom);
            var ok = ActionButton("添加所选属性"); var cancel = ActionButton("取消"); cancel.IsCancel = true; footer.Children.Add(ok); footer.Children.Add(cancel); root.Children.Add(footer); root.Children.Add(picker); win.Content = root; ok.Click += (_, _) => { win.DialogResult = true; };
            if (win.ShowDialog() != true || picker.SelectedItems.Count == 0) return;
            long[] ids = t.FieldIds.Concat(picker.SelectedItems.Cast<FieldUsageStats>().Select(f => f.FieldId)).Distinct().ToArray();
            await RunOperationAsync(async () => { await _metadata.UpdateTemplateAsync(t.Id, t.Name, t.Description, ids); Changed = true; await ReloadTemplatesOnlyAsync(t.Id); });
        };
        remove.Click += async (_, _) => { if (list.SelectedItems.Count != 1 || list.SelectedItem is not TemplateDto t) return; var ids = fields.SelectedItems.Cast<TemplateFieldRow>().Select(r => r.Field.FieldId).ToHashSet(); if (ids.Count == 0) return; await RunOperationAsync(async () => { await _metadata.UpdateTemplateAsync(t.Id, t.Name, t.Description, t.FieldIds.Where(id => !ids.Contains(id)).ToArray()); Changed = true; await ReloadTemplatesOnlyAsync(t.Id); }); };
        editDefault.Click += async (_, _) => { if (list.SelectedItems.Count != 1 || list.SelectedItem is not TemplateDto t || fields.SelectedItems.Count != 1 || fields.SelectedItem is not TemplateFieldRow row) return; var value = PromptTemplateFieldDefault(row.Field, row.Default); if (value is null) return; await RunOperationAsync(async () => { await _metadata.UpdateTemplateFieldDefaultAsync(t.Id, row.Field.FieldId, value); Changed = true; await ReloadTemplatesOnlyAsync(t.Id); }); };
        tab = new TabItem { Header = "模板", Content = grid }; return (list, fields);
    }

    private void RebuildTemplateFieldChecks()
    {
        if (_templateFieldsPanel is null) return;
        var rows = new List<TemplateFieldRow>();
        if (_templatesList.SelectedItems.Count == 1 && _templatesList.SelectedItem is TemplateDto t)
            foreach (long id in t.FieldIds)
                if (_fields.FirstOrDefault(f => f.FieldId == id) is FieldUsageStats f)
                {
                    var value = t.FieldSpecs?.FirstOrDefault(s => s.FieldId == id)?.DefaultValue;
                    string summary = FormatTemplateDefaultSummary(f, value);
                    rows.Add(new(f, value, string.IsNullOrWhiteSpace(summary) ? "无默认值" : $"默认值：{summary}"));
                }
        _templateFieldsPanel.ItemsSource = rows;
    }

    private sealed record TemplateFieldRow(FieldUsageStats Field, TemplateFieldDefaultDto? Default, string Summary);
    private static IEnumerable<TagTreeNode> UncheckedDescendants(TagTreeNode node)
    {
        foreach (TagTreeNode child in node.Children)
        {
            if (!child.IsChecked)
            {
                yield return child;
            }

            foreach (TagTreeNode nested in UncheckedDescendants(child))
            {
                yield return nested;
            }
        }
    }

    private static IEnumerable<TagTreeNode> FlattenTags(IEnumerable<TagTreeNode> roots) { foreach (var n in roots) { yield return n; foreach (var c in FlattenTags(n.Children)) yield return c; } }
    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject { while (source is not null) { if (source is T t) return t; source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source); } return null; }

    private bool ConfirmDelete(string kind, IEnumerable<string> names, string consequence)
    {
        string[] items = names.ToArray(); if (items.Length == 0) return false;
        string preview = string.Join("\n", items.Take(8).Select(n => $"• {n}")); if (items.Length > 8) preview += $"\n…另 {items.Length - 8} 项";
        return AppDialog.Show(this, $"删除当前项目中的 {items.Length} 个{kind}？\n\n{preview}\n\n{consequence}\n此操作不可撤销。", $"删除{kind}", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No, $"删除{kind}", "取消") == MessageBoxResult.Yes;
    }

    private async Task RunOperationAsync(Func<Task> operation)
    {
        if (_operationRunning) return;
        _operationRunning = true; IsEnabled = false;
        try { await operation(); _operationStatus.Text = string.Empty; }
        catch (Exception ex) { AppDialog.Show(this, Presentation.FailureText.Describe(ex), "操作未完成", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { _operationRunning = false; IsEnabled = true; }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_operationRunning) e.Cancel = true;
        else if (_fieldEditorDirty && AppDialog.Show(this, "属性修改尚未保存。放弃这些修改并关闭？", "未保存的属性", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e) { DataContext = null; base.OnClosed(e); }
}
