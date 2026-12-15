using SciFile.App.Controls;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SciFile.App.Presentation;
using SciFile.Core.Domain;
using SciFile.Core.Services;

namespace SciFile.App.Dialogs;

/// <summary>
/// 自定义属性（含选项）、树状标签与属性模板综合管理窗口。
/// </summary>
public sealed partial class MetadataManagementWindow : Window
{
    private static readonly FieldDataType[] EditableFieldTypes =
    [
        FieldDataType.Text,
        FieldDataType.NumberWithUnit,
        FieldDataType.Date,
        FieldDataType.Boolean,
        FieldDataType.SingleSelect,
        FieldDataType.MultiSelect,
        FieldDataType.NumberRange
    ];

    private readonly MetadataService _metadata;
    private readonly ObservableCollection<FieldUsageStats> _fields = new();
    private readonly ObservableCollection<FieldChoiceDto> _choices = new();
    private readonly ObservableCollection<TagUsageStats> _tags = new();
    private readonly ObservableCollection<TagTreeNode> _tagRoots = new();
    private readonly ObservableCollection<TemplateDto> _templates = new();

    private readonly ListBox _fieldsList;
    private readonly ListBox _choicesList;
    private readonly TextBlock _choicesHeader;
    private readonly TreeView _tagsTree;
    private readonly ListBox _templatesList;
    private readonly ListBox _templateFieldsPanel;

    private Point _dragStartPoint;
    private TagTreeNode? _dragCandidate;

    public bool Changed { get; private set; }

    public MetadataManagementWindow(MetadataService metadata, int initialTabIndex = 0, long? initialFieldId = null)
    {
        _metadata = metadata;
        Title = "SciFile — 管理本项目的属性、标签和模板";
        Width = 1000;
        Height = 680;
        MinWidth = 760;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(FontFamilyProperty, "App.Font.Ui");
        FontSize = 13;
        SetResourceReference(ForegroundProperty, "App.Button.Foreground");
        SetResourceReference(BackgroundProperty, "App.Card.Background");

        var root = new DockPanel { Margin = new Thickness(12) };
        root.SetResourceReference(Panel.BackgroundProperty, "App.Card.Background");
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        Button closeBtn = DialogActionButtons.Create("关闭", isCancel: true);
        footer.Children.Add(closeBtn);
        root.Children.Add(footer);

        var tabs = new TabControl { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0) };
        tabs.ItemContainerStyle = (Style)FindResource("App.DetailTab");

        (_fieldsList, _choicesList, _choicesHeader) = BuildFieldsTab(out TabItem fieldsTab);
        tabs.Items.Add(fieldsTab);

        _tagsTree = BuildTagsTab(out TabItem tagsTab);
        tabs.Items.Add(tagsTab);

        (_templatesList, _templateFieldsPanel) = BuildTemplatesTab(out TabItem templatesTab);
        tabs.Items.Add(templatesTab);

        tabs.SelectedIndex = Math.Clamp(initialTabIndex, 0, 2);
        tabs.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, tabs) && _fieldEditorDirty && tabs.SelectedIndex != 0)
                tabs.SelectedIndex = 0;
        };
        root.Children.Add(tabs);
        Content = root;

        Loaded += async (_, _) => await RunOperationAsync(() => ReloadAllAsync(selectFieldId: initialFieldId));
    }

    private async Task ReloadAllAsync(long? selectFieldId = null, long? selectTagId = null, long? selectTemplateId = null)
    {
        IReadOnlyList<FieldUsageStats> fields = await _metadata.GetAllFieldsWithUsageAsync();
        _fields.Clear();
        foreach (FieldUsageStats f in fields) _fields.Add(f);
        _fieldsList.SelectedItem = selectFieldId is long fid
            ? _fields.FirstOrDefault(x => x.FieldId == fid)
            : _fields.FirstOrDefault();
        SyncChoicesForSelectedField();

        Dictionary<long, bool> expandedState = CollectExpandedState(_tagRoots);
        IReadOnlyList<TagUsageStats> tags = await _metadata.GetAllTagsWithUsageAsync();
        _tags.Clear();
        foreach (TagUsageStats t in tags) _tags.Add(t);
        RebuildTagTree(tags, expandedState, selectTagId);

        await ReloadTemplatesOnlyAsync(selectTemplateId);
    }

    private async Task ReloadTemplatesOnlyAsync(long? selectTemplateId = null)
    {
        long? fallbackId = selectTemplateId ?? (_templatesList.SelectedItem as TemplateDto)?.Id;
        IReadOnlyList<TemplateDto> templates = await _metadata.GetTemplatesAsync();
        _templates.Clear();
        foreach (TemplateDto tpl in templates) _templates.Add(tpl);
        _templatesList.SelectedItem = fallbackId is long tpid
            ? _templates.FirstOrDefault(x => x.Id == tpid)
            : _templates.FirstOrDefault();
        RebuildTemplateFieldChecks();
    }

    private void RebuildTagTree(
        IReadOnlyList<TagUsageStats> tags,
        Dictionary<long, bool> expandedState,
        long? selectTagId)
    {
        _tagRoots.Clear();
        // 父标签显示"自身直挂 + 全部子孙"，与点击父标签筛选返回的记录数同一口径。
        IReadOnlyDictionary<long, int> totals = TagCountRollup.Compute(
            tags.Select(t => (t.TagId, t.ParentId, t.ObjectCount)));
        var nodeMap = tags.ToDictionary(
            t => t.TagId,
            t => new TagTreeNode(t, totals.GetValueOrDefault(t.TagId, t.ObjectCount))
            {
                IsExpanded = !expandedState.TryGetValue(t.TagId, out bool exp) || exp,
                IsSelected = selectTagId is long sid && sid == t.TagId
            });

        foreach (TagUsageStats t in tags)
        {
            TagTreeNode node = nodeMap[t.TagId];
            if (t.ParentId is long pid && nodeMap.TryGetValue(pid, out TagTreeNode? parent))
            {
                parent.Children.Add(node);
            }
            else
            {
                _tagRoots.Add(node);
            }
        }
    }

    private static Dictionary<long, bool> CollectExpandedState(IEnumerable<TagTreeNode> nodes)
    {
        var map = new Dictionary<long, bool>();
        void Walk(TagTreeNode n)
        {
            map[n.Tag.TagId] = n.IsExpanded;
            foreach (TagTreeNode child in n.Children)
            {
                Walk(child);
            }
        }
        foreach (TagTreeNode root in nodes)
        {
            Walk(root);
        }
        return map;
    }

    private static bool IsDescendant(TagTreeNode potentialAncestor, long candidateId)
    {
        foreach (TagTreeNode child in potentialAncestor.Children)
        {
            if (child.Tag.TagId == candidateId || IsDescendant(child, candidateId))
            {
                return true;
            }
        }
        return false;
    }

    private static TagTreeNode? FindTreeNodeFromSource(DependencyObject? source)
    {
        DependencyObject? cur = source;
        while (cur is not null)
        {
            if (cur is TreeViewItem item && item.DataContext is TagTreeNode node)
            {
                return node;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private void SyncChoicesForSelectedField()
    {
        _choices.Clear();
        bool hasChoices = _fieldsList.SelectedItems.Count == 1 && _fieldsList.SelectedItem is FieldUsageStats selected &&
            selected.DataType is FieldDataType.SingleSelect or FieldDataType.MultiSelect;
        if (_choicesSection is not null) _choicesSection.Visibility = hasChoices ? Visibility.Visible : Visibility.Collapsed;
        if (!hasChoices || _fieldsList.SelectedItem is not FieldUsageStats f) return;

        _choicesHeader.Text = "选项";
        foreach (FieldChoiceDto c in f.Choices.Where(x => !x.IsDisabled))
        {
            _choices.Add(c);
        }
    }

    private static string FormatTemplateDefaultSummary(FieldUsageStats field, TemplateFieldDefaultDto? d)
    {
        if (d is null)
        {
            return string.Empty;
        }

        return field.DataType switch
        {
            FieldDataType.SingleSelect when d.ChoiceId is long cid =>
                field.Choices.FirstOrDefault(c => c.Id == cid)?.Label ?? string.Empty,
            FieldDataType.MultiSelect when d.MultiChoiceIds is { Count: > 0 } ids =>
                string.Join("; ", field.Choices.Where(c => ids.Contains(c.Id)).Select(c => c.Label)),
            FieldDataType.Boolean when d.BoolValue is bool b => b ? "是" : "否",
            FieldDataType.Date or FieldDataType.DateTime => d.DateValue ?? string.Empty,
            FieldDataType.NumberRange => FormatRangeSummary(d),
            FieldDataType.Number or FieldDataType.NumberWithUnit =>
                $"{d.RawText ?? d.NumberValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty} {d.UnitText ?? string.Empty}".Trim(),
            _ => d.TextValue ?? string.Empty
        };
    }

    private static string FormatRangeSummary(TemplateFieldDefaultDto d)
    {
        string minStr = d.NumberValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        string maxStr = d.NumberMaxValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        if (minStr.Length == 0 && maxStr.Length == 0)
        {
            return d.UnitText ?? string.Empty;
        }
        return $"{minStr} ~ {maxStr} {d.UnitText ?? string.Empty}".Trim();
    }

    private sealed record FieldTypeOption(FieldDataType Type, string Label);
    private sealed record FieldEditResult(string Name, FieldDataType DataType, string? DefaultUnit, IReadOnlyList<string> InitialChoices);

    private FieldEditResult? PromptFieldEditor(
        string title,
        string initialName,
        FieldDataType initialType,
        string? initialUnit,
        bool allowTypeChange,
        string? typeLockedHint)
    {
        var win = new Window
        {
            Title = title,
            Width = 430,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 600,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this
        };
        var panel = new StackPanel { Margin = new Thickness(14) };

        panel.Children.Add(new TextBlock { Text = "属性名称：", Margin = new Thickness(0, 0, 0, 4) });
        var nameBox = new TextBox { Text = initialName, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 10) };
        nameBox.SelectAll();
        panel.Children.Add(nameBox);

        panel.Children.Add(new TextBlock { Text = "属性类型：", Margin = new Thickness(0, 0, 0, 4) });
        FieldDataType[] choices = EditableFieldTypes.Contains(initialType)
            ? EditableFieldTypes
            : EditableFieldTypes.Append(initialType).ToArray();
        FieldTypeOption[] typeItems = choices.Select(t => new FieldTypeOption(t, FieldDataTypeHelper.ToDisplayLabel(t))).ToArray();
        var typeCombo = new OptionComboBox
        {
            ItemsSource = typeItems,
            DisplayMemberPath = nameof(FieldTypeOption.Label),
            IsEnabled = allowTypeChange,
            Margin = new Thickness(0, 0, 0, 4)
        };
        typeCombo.SelectedItem = typeItems.FirstOrDefault(x => x.Type == initialType) ?? typeItems[0];
        panel.Children.Add(typeCombo);

        if (!string.IsNullOrWhiteSpace(typeLockedHint))
        {
            panel.Children.Add(new TextBlock
            {
                Text = typeLockedHint,
                FontSize = 11,
                Opacity = 0.72,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6)
            });
        }

        var unitLabel = new TextBlock { Text = "默认单位", Margin = new Thickness(0, 6, 0, 4) };
        var unitBox = new TextBox { Text = initialUnit ?? string.Empty, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(unitLabel);
        panel.Children.Add(unitBox);
        var choicesLabel = new TextBlock { Text = "选项", Margin = new Thickness(0, 6, 0, 4) };
        var choicesBox = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 100, ToolTip = "每行输入一个选项",
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(choicesLabel);
        panel.Children.Add(choicesBox);

        void SyncUnitVisibility()
        {
            FieldDataType curType = typeCombo.SelectedItem is FieldTypeOption sel ? sel.Type : initialType;
            Visibility vis = curType is FieldDataType.Number or FieldDataType.NumberWithUnit or FieldDataType.NumberRange
                ? Visibility.Visible
                : Visibility.Collapsed;
            unitLabel.Visibility = vis;
            unitBox.Visibility = vis;
            choicesLabel.Visibility = choicesBox.Visibility = curType is FieldDataType.SingleSelect or FieldDataType.MultiSelect
                ? Visibility.Visible : Visibility.Collapsed;
        }
        SyncUnitVisibility();
        typeCombo.SelectionChanged += (_, _) => SyncUnitVisibility();

        var btns = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right };
        Button ok = DialogActionButtons.Create("确定", isDefault: true);
        Button cancel = DialogActionButtons.Create("取消", isCancel: true);
        ok.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text))
            {
                AppDialog.Show(win, "请输入属性名称。", "名称为空", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            win.DialogResult = true;
            win.Close();
        };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        ConfigureDialog(win, panel, btns);
        win.Loaded += (_, _) => nameBox.Focus();
        if (win.ShowDialog() != true)
        {
            return null;
        }

        FieldDataType finalType = typeCombo.SelectedItem is FieldTypeOption picked ? picked.Type : initialType;
        string? unit = finalType is FieldDataType.Number or FieldDataType.NumberWithUnit or FieldDataType.NumberRange
            ? (string.IsNullOrWhiteSpace(unitBox.Text) ? null : unitBox.Text.Trim())
            : null;
        string[] initialChoices = finalType is FieldDataType.SingleSelect or FieldDataType.MultiSelect
            ? choicesBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        return new FieldEditResult(nameBox.Text.Trim(), finalType, unit, initialChoices);
    }

    private TemplateFieldDefaultDto? PromptTemplateFieldDefault(FieldUsageStats field, TemplateFieldDefaultDto? current)
    {
        var win = new Window
        {
            Title = $"设置默认值：{field.Name}",
            Width = 420,
            Height = field.DataType == FieldDataType.MultiSelect ? 320 : 230,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock
        {
            Text = FieldDataTypeHelper.ToDisplayLabel(field.DataType),
            ToolTip = "留空可清除默认值",
            Opacity = 0.78,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 10)
        });

        TextBox? textBox = null;
        TextBox? minBox = null;
        TextBox? maxBox = null;
        TextBox? unitBox = null;
        DatePicker? datePicker = null;
        CheckBox? boolCheck = null;
        ComboBox? singleCombo = null;
        List<(long Id, CheckBox Box)>? multiChecks = null;

        switch (field.DataType)
        {
            case FieldDataType.Number or FieldDataType.NumberWithUnit:
                panel.Children.Add(new TextBlock { Text = "默认数值与单位：", Margin = new Thickness(0, 0, 0, 4) });
                var numGrid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
                numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
                numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
                numGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                textBox = new TextBox
                {
                    Text = current?.RawText ?? current?.NumberValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    Tag = "数值", ToolTip = "支持科学计数法，如 1.5e-3",
                    Padding = new Thickness(6, 4, 6, 4)
                };
                unitBox = new TextBox
                {
                    Text = current?.UnitText ?? MetadataService.ParseDefaultUnit(field.FormatConfigJson) ?? string.Empty,
                    Tag = "单位",
                    Padding = new Thickness(6, 4, 6, 4)
                };
                Grid.SetColumn(textBox, 0);
                Grid.SetColumn(unitBox, 2);
                numGrid.Children.Add(textBox);
                numGrid.Children.Add(unitBox);
                panel.Children.Add(numGrid);
                break;

            case FieldDataType.NumberRange:
                panel.Children.Add(new TextBlock { Text = "默认数值范围与单位：", Margin = new Thickness(0, 0, 0, 4) });
                var rangeGrid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
                rangeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rangeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rangeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rangeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
                rangeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
                minBox = new TextBox
                {
                    Text = current?.NumberValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    Tag = "最小值",
                    Padding = new Thickness(6, 4, 6, 4)
                };
                var tilde = new TextBlock { Text = "~", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) };
                maxBox = new TextBox
                {
                    Text = current?.NumberMaxValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    Tag = "最大值",
                    Padding = new Thickness(6, 4, 6, 4)
                };
                unitBox = new TextBox
                {
                    Text = current?.UnitText ?? MetadataService.ParseDefaultUnit(field.FormatConfigJson) ?? string.Empty,
                    Tag = "单位",
                    Padding = new Thickness(6, 4, 6, 4)
                };
                Grid.SetColumn(minBox, 0);
                Grid.SetColumn(tilde, 1);
                Grid.SetColumn(maxBox, 2);
                Grid.SetColumn(unitBox, 4);
                rangeGrid.Children.Add(minBox);
                rangeGrid.Children.Add(tilde);
                rangeGrid.Children.Add(maxBox);
                rangeGrid.Children.Add(unitBox);
                panel.Children.Add(rangeGrid);
                break;

            case FieldDataType.Date or FieldDataType.DateTime:
                panel.Children.Add(new TextBlock { Text = "默认日期：", Margin = new Thickness(0, 0, 0, 4) });
                datePicker = new DatePicker { Margin = new Thickness(0, 0, 0, 12) };
                if (!string.IsNullOrWhiteSpace(current?.DateValue) &&
                    DateTime.TryParseExact(current.DateValue, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt))
                {
                    datePicker.SelectedDate = dt;
                }
                panel.Children.Add(datePicker);
                break;

            case FieldDataType.Boolean:
                boolCheck = new CheckBox
                {
                    IsThreeState = true,
                    IsChecked = current?.BoolValue,
                    Content = current?.BoolValue is true ? "是" : current?.BoolValue is false ? "否" : "未设定",
                    Margin = new Thickness(0, 4, 0, 16)
                };
                boolCheck.Checked += (_, _) => boolCheck.Content = "是";
                boolCheck.Unchecked += (_, _) => boolCheck.Content = "否";
                boolCheck.Indeterminate += (_, _) => boolCheck.Content = "未设定";
                panel.Children.Add(boolCheck);
                break;

            case FieldDataType.SingleSelect:
                panel.Children.Add(new TextBlock { Text = "默认选项：", Margin = new Thickness(0, 0, 0, 4) });
                var singleItems = new List<FieldChoiceDto> { new(-1, string.Empty, field.FieldId, "无默认值", -1, false) };
                singleItems.AddRange(field.Choices.Where(c => !c.IsDisabled));
                singleCombo = new OptionComboBox
                {
                    ItemsSource = singleItems,
                    DisplayMemberPath = nameof(FieldChoiceDto.Label),
                    SelectedItem = current?.ChoiceId is long cid
                        ? singleItems.FirstOrDefault(c => c.Id == cid) ?? singleItems[0]
                        : singleItems[0],
                    Margin = new Thickness(0, 0, 0, 12)
                };
                panel.Children.Add(singleCombo);
                break;

            case FieldDataType.MultiSelect:
                panel.Children.Add(new TextBlock { Text = "默认勾选选项：", Margin = new Thickness(0, 0, 0, 4) });
                var multiScroll = new ScrollViewer { Height = 150, Margin = new Thickness(0, 0, 0, 10) };
                var multiStack = new StackPanel();
                HashSet<long> curIds = current?.MultiChoiceIds?.ToHashSet() ?? [];
                multiChecks = new List<(long Id, CheckBox Box)>();
                foreach (FieldChoiceDto c in field.Choices.Where(x => !x.IsDisabled))
                {
                    var cb = new CheckBox { Content = c.Label, IsChecked = curIds.Contains(c.Id), Margin = new Thickness(0, 0, 0, 4) };
                    multiStack.Children.Add(cb);
                    multiChecks.Add((c.Id, cb));
                }
                multiScroll.Content = multiStack;
                panel.Children.Add(multiScroll);
                break;

            default:
                panel.Children.Add(new TextBlock { Text = "默认文本值：", Margin = new Thickness(0, 0, 0, 4) });
                textBox = new TextBox { Text = current?.TextValue ?? string.Empty, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 12) };
                panel.Children.Add(textBox);
                break;
        }

        TemplateFieldDefaultDto? resultDto = null;
        var btns = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right };
        Button ok = DialogActionButtons.Create("确定", isDefault: true);
        Button cancel = DialogActionButtons.Create("取消", isCancel: true);
        ok.Click += (_, _) =>
        {
            switch (field.DataType)
            {
                case FieldDataType.Number or FieldDataType.NumberWithUnit:
                {
                    string raw = textBox?.Text.Trim() ?? string.Empty;
                    double? num = null;
                    if (raw.Length > 0)
                    {
                        if (!StrictNumericParser.TryParseDouble(raw, out double v))
                        {
                            AppDialog.Show(win, "请输入有效数值。", "输入错误", MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }
                        num = v;
                    }
                    string? unit = string.IsNullOrWhiteSpace(unitBox?.Text) ? null : unitBox.Text.Trim();
                    resultDto = new TemplateFieldDefaultDto(
                        RawText: raw.Length == 0 ? null : raw,
                        NumberValue: num,
                        UnitText: unit);
                    break;
                }
                case FieldDataType.NumberRange:
                {
                    string minRaw = minBox?.Text.Trim() ?? string.Empty;
                    string maxRaw = maxBox?.Text.Trim() ?? string.Empty;
                    double? minV = null;
                    double? maxV = null;
                    if (minRaw.Length > 0)
                    {
                        if (!StrictNumericParser.TryParseDouble(minRaw, out double v))
                        {
                            AppDialog.Show(win, "最小值格式无效，仅支持数字与科学计数法。", "输入错误", MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }
                        minV = v;
                    }
                    if (maxRaw.Length > 0)
                    {
                        if (!StrictNumericParser.TryParseDouble(maxRaw, out double v))
                        {
                            AppDialog.Show(win, "最大值格式无效，仅支持数字与科学计数法。", "输入错误", MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }
                        maxV = v;
                    }
                    if (minV.HasValue && maxV.HasValue && maxV.Value < minV.Value)
                    {
                        AppDialog.Show(win, "最大值不能小于最小值。", "输入错误", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    string? unit = string.IsNullOrWhiteSpace(unitBox?.Text) ? null : unitBox.Text.Trim();
                    resultDto = new TemplateFieldDefaultDto(
                        NumberValue: minV,
                        NumberMaxValue: maxV,
                        UnitText: unit);
                    break;
                }
                case FieldDataType.Date or FieldDataType.DateTime:
                    resultDto = new TemplateFieldDefaultDto(DateValue: datePicker?.SelectedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    break;
                case FieldDataType.Boolean:
                    resultDto = new TemplateFieldDefaultDto(BoolValue: boolCheck?.IsChecked);
                    break;
                case FieldDataType.SingleSelect:
                    long? cid = singleCombo?.SelectedItem is FieldChoiceDto chosen && chosen.Id > 0 ? chosen.Id : null;
                    resultDto = new TemplateFieldDefaultDto(ChoiceId: cid);
                    break;
                case FieldDataType.MultiSelect:
                    long[] ids = multiChecks?.Where(x => x.Box.IsChecked == true).Select(x => x.Id).ToArray() ?? [];
                    resultDto = new TemplateFieldDefaultDto(MultiChoiceIds: ids);
                    break;
                default:
                    string? t = string.IsNullOrWhiteSpace(textBox?.Text) ? null : textBox.Text.Trim();
                    resultDto = new TemplateFieldDefaultDto(TextValue: t);
                    break;
            }

            win.DialogResult = true;
            win.Close();
        };

        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        ConfigureDialog(win, panel, btns);
        return win.ShowDialog() == true ? resultDto : null;
    }

    private string? PromptName(string title, string message, string initial)
    {
        var win = new Window
        {
            Title = title,
            Width = 380,
            Height = 165,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = message, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
        var box = new TextBox { Text = initial, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 12) };
        box.SelectAll();
        panel.Children.Add(box);
        var btns = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right };
        Button ok = DialogActionButtons.Create("确定", isDefault: true);
        Button cancel = DialogActionButtons.Create("取消", isCancel: true);
        ok.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        ConfigureDialog(win, panel, btns);
        win.Loaded += (_, _) => box.Focus();
        return win.ShowDialog() == true ? box.Text : null;
    }

    private long? PromptPickTagOption(
        string title,
        string message,
        IReadOnlyList<(long? Id, string Label)> options,
        long? initialId)
    {
        var win = new Window
        {
            Title = title,
            Width = 420,
            Height = 190,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = message, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
        var combo = new OptionComboBox
        {
            ItemsSource = options.Select(o => new TagOptionItem(o.Id, o.Label)).ToArray(),
            DisplayMemberPath = nameof(TagOptionItem.Label),
            Margin = new Thickness(0, 0, 0, 14)
        };
        var items = (TagOptionItem[])combo.ItemsSource;
        combo.SelectedItem = items.FirstOrDefault(x => x.Id == initialId) ?? items.FirstOrDefault();
        panel.Children.Add(combo);
        var btns = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right };
        Button ok = DialogActionButtons.Create("确定", isDefault: true);
        Button cancel = DialogActionButtons.Create("取消", isCancel: true);
        ok.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        ConfigureDialog(win, panel, btns);
        return win.ShowDialog() == true && combo.SelectedItem is TagOptionItem chosen ? chosen.Id : long.MinValue;
    }

    private sealed class TagTreeNode : INotifyPropertyChanged
    {
        private bool _isExpanded = true;
        private bool _isSelected;
        private bool _isChecked;

        public TagTreeNode(TagUsageStats tag, int totalObjectCount)
        {
            Tag = tag;
            TotalObjectCount = totalObjectCount;
        }

        public TagUsageStats Tag { get; }

        /// <summary>自身直挂记录加全部子孙记录；用于标签树显示，删除确认仍用直挂计数。</summary>
        public int TotalObjectCount { get; }

        public ObservableCollection<TagTreeNode> Children { get; } = new();
        public string DisplayText => $"{Tag.Name} · {TotalObjectCount} 条";
        public bool IsChecked
        {
            get => _isChecked;
            set { if (_isChecked == value) return; _isChecked = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked))); }
        }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded != value)
                {
                    _isExpanded = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
                }
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed record TagOptionItem(long? Id, string Label);

    private static FrameworkElementFactory CreateTextFactory<T>(Func<T, string> formatter)
    {
        var f = new FrameworkElementFactory(typeof(TextBlock));
        f.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding
        {
            Converter = new SimpleFuncConverter<T>(formatter)
        });
        return f;
    }

    private sealed class SimpleFuncConverter<T> : System.Windows.Data.IValueConverter
    {
        private readonly Func<T, string> _fn;
        public SimpleFuncConverter(Func<T, string> fn) => _fn = fn;
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is T typed ? _fn(typed) : string.Empty;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
