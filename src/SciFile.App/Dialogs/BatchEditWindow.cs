using SciFile.App.Controls;
using System.Windows;
using System.Windows.Controls;
using SciFile.Core.Domain;
using SciFile.Core.Services;

namespace SciFile.App.Dialogs;

public sealed record BatchEditDialogResult(
    bool UpdateSummary,
    string SummaryText,
    IReadOnlyList<BatchFieldEditItem> FieldEdits);

/// <summary>
/// 批量编辑多文件属性对话窗口：区分“保持原值”“设为指定值”“清空”与“多个值”，提交前预览覆盖范围。
/// </summary>
public sealed class BatchEditWindow : Window
{
    private readonly CheckBox _updateSummaryCheck;
    private readonly TextBox _summaryBox;
    private readonly List<FieldRowControls> _fieldRows = new();

    private sealed class FieldRowControls
    {
        public required BatchFieldInspection Inspection { get; init; }
        public required ComboBox ModeCombo { get; init; }
        public required TextBox ValueBox { get; init; }
        public TextBox? RangeMinBox { get; init; }
        public TextBox? RangeMaxBox { get; init; }
        public DatePicker? DatePicker { get; init; }
        public required ComboBox UnitBox { get; init; }
        public required ComboBox SingleChoiceCombo { get; init; }
    }

    public BatchEditDialogResult? Result { get; private set; }

    public BatchEditWindow(
        BatchEditInspection inspection,
        IReadOnlyList<string> unitSuggestions,
        EntityService? entityService = null,
        IReadOnlyDictionary<long, string?>? fieldFormatConfigs = null,
        IReadOnlyList<string>? targetNames = null)
    {
        Title = "批量编辑属性";
        Width = 680;
        Height = 560;
        MinWidth = 540;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new DockPanel { Margin = new Thickness(14) };

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        var btnPanel = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(btnPanel, Dock.Right);
        Button cancelBtn = DialogActionButtons.Create("取消", isCancel: true);
        Button okBtn = DialogActionButtons.Create("预览修改", isDefault: true);
        okBtn.Click += (_, _) => OnConfirm(inspection);
        btnPanel.Children.Add(okBtn);
        btnPanel.Children.Add(cancelBtn);
        footer.Children.Add(btnPanel);
        root.Children.Add(footer);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var body = new StackPanel();

        var targetCount = new TextBlock { Text = $"共 {inspection.TargetCount} 条记录", Margin = new Thickness(0, 0, 0, 10) };
        if (targetNames is { Count: > 0 })
            targetCount.ToolTip = string.Join('\n', targetNames.Take(8)) + (targetNames.Count > 8 ? $"\n另有 {targetNames.Count - 8} 条" : string.Empty);
        body.Children.Add(targetCount);

        // 简介行
        var summaryHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        _updateSummaryCheck = new CheckBox
        {
            Content = "修改笔记",
            ToolTip = inspection.SummaryHasMultipleValues ? "选中记录的笔记不同，更新时会覆盖各自的笔记" : null,
            FontWeight = FontWeights.SemiBold
        };
        summaryHeader.Children.Add(_updateSummaryCheck);
        body.Children.Add(summaryHeader);

        _summaryBox = new TextBox
        {
            Text = inspection.SummaryHasMultipleValues ? string.Empty : inspection.CommonSummary,
            AcceptsReturn = true,
            Height = 54,
            TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 0, 0, 12),
            IsEnabled = false
        };
        _updateSummaryCheck.Checked += (_, _) => _summaryBox.IsEnabled = true;
        _updateSummaryCheck.Unchecked += (_, _) => _summaryBox.IsEnabled = false;
        body.Children.Add(_summaryBox);

        body.Children.Add(new TextBlock
        {
            Text = "自定义属性",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8)
        });

        foreach (BatchFieldInspection f in inspection.Fields)
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });

            string stateHint = f.HasMultipleValues
                ? "多个不同值"
                : (string.IsNullOrEmpty(f.CommonDisplayText) ? "未填写" : f.CommonDisplayText);
            var label = new TextBlock
            {
                Text = f.FieldName,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = $"{f.FieldName} · 当前值：{stateHint}"
            };
            Grid.SetColumn(label, 0);
            grid.Children.Add(label);

            var modeCombo = new OptionComboBox
            {
                ItemsSource = f.DataType == FieldDataType.ObjectRef
                    ? new[] { "保持不变", "清空" }
                    : new[] { "保持不变", "统一设置为", "清空" },
                SelectedIndex = 0,
                Margin = new Thickness(6, 0, 6, 0)
            };
            Grid.SetColumn(modeCombo, 1);
            grid.Children.Add(modeCombo);

            var valueBox = new TextBox
            {
                Text = f.HasMultipleValues ? string.Empty : f.CommonDisplayText,
                ToolTip = f.DataType is FieldDataType.Number or FieldDataType.NumberWithUnit
                    ? "可输入科学计数法，如 1.5e-3"
                    : f.HasMultipleValues ? "多个不同值" : "多个选项用分号隔开。是或否只需填写「是」或「否」。",
                Padding = new Thickness(6, 3, 6, 3),
                IsEnabled = false
            };

            var singleCombo = new OptionComboBox
            {
                ItemsSource = f.Choices,
                DisplayMemberPath = nameof(FieldChoiceDto.Label),
                Visibility = f.DataType == FieldDataType.SingleSelect ? Visibility.Visible : Visibility.Collapsed,
                IsEnabled = false
            };
            if (f.DataType == FieldDataType.SingleSelect)
            {
                valueBox.Visibility = Visibility.Collapsed;
                if (!f.HasMultipleValues && f.CommonValue?.ChoiceId is long cid)
                {
                    singleCombo.SelectedItem = f.Choices.FirstOrDefault(c => c.Id == cid);
                }
            }
            Grid.SetColumn(valueBox, 2);
            Grid.SetColumn(singleCombo, 2);
            grid.Children.Add(valueBox);
            grid.Children.Add(singleCombo);

            TextBox? rangeMinBox = null;
            TextBox? rangeMaxBox = null;
            if (f.DataType == FieldDataType.NumberRange)
            {
                valueBox.Visibility = Visibility.Collapsed;
                var rangeGrid = new Grid();
                rangeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rangeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rangeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rangeMinBox = new TextBox
                {
                    Text = !f.HasMultipleValues && f.CommonValue?.NumberValue is double minV
                        ? minV.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : string.Empty,
                    Tag = "最小值",
                    Padding = new Thickness(6, 3, 6, 3),
                    IsEnabled = false
                };
                var tilde = new TextBlock { Text = "~", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) };
                rangeMaxBox = new TextBox
                {
                    Text = !f.HasMultipleValues && f.CommonValue?.NumberMaxValue is double maxV
                        ? maxV.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : string.Empty,
                    Tag = "最大值",
                    Padding = new Thickness(6, 3, 6, 3),
                    IsEnabled = false
                };
                Grid.SetColumn(rangeMinBox, 0);
                Grid.SetColumn(tilde, 1);
                Grid.SetColumn(rangeMaxBox, 2);
                rangeGrid.Children.Add(rangeMinBox);
                rangeGrid.Children.Add(tilde);
                rangeGrid.Children.Add(rangeMaxBox);
                Grid.SetColumn(rangeGrid, 2);
                grid.Children.Add(rangeGrid);
            }

            DatePicker? datePicker = null;
            if (f.DataType is FieldDataType.Date or FieldDataType.DateTime)
            {
                valueBox.Visibility = Visibility.Collapsed;
                datePicker = new DatePicker { IsEnabled = false };
                if (!f.HasMultipleValues &&
                    DateTime.TryParseExact(f.CommonValue?.DateValue, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime parsed))
                {
                    datePicker.SelectedDate = parsed;
                }
                Grid.SetColumn(datePicker, 2);
                grid.Children.Add(datePicker);
            }

            var unitBox = new OptionComboBox
            {
                ItemsSource = unitSuggestions,
                Text = !f.HasMultipleValues ? (f.CommonValue?.UnitText ?? string.Empty) : string.Empty,
                IsEditable = true,
                Margin = new Thickness(6, 0, 0, 0),
                Visibility = f.DataType is FieldDataType.NumberWithUnit or FieldDataType.NumberRange ? Visibility.Visible : Visibility.Collapsed,
                IsEnabled = false
            };
            Grid.SetColumn(unitBox, 3);
            grid.Children.Add(unitBox);

            if (f.DataType == FieldDataType.ObjectRef)
            {
                valueBox.IsReadOnly = true;
            }

            var rowControl = new FieldRowControls
            {
                Inspection = f,
                ModeCombo = modeCombo,
                ValueBox = valueBox,
                RangeMinBox = rangeMinBox,
                RangeMaxBox = rangeMaxBox,
                DatePicker = datePicker,
                UnitBox = unitBox,
                SingleChoiceCombo = singleCombo
            };

            modeCombo.SelectionChanged += (_, _) =>
            {
                bool isSet = f.DataType != FieldDataType.ObjectRef && modeCombo.SelectedIndex == 1;
                valueBox.IsEnabled = isSet;
                if (rangeMinBox is not null) rangeMinBox.IsEnabled = isSet;
                if (rangeMaxBox is not null) rangeMaxBox.IsEnabled = isSet;
                if (datePicker is not null) datePicker.IsEnabled = isSet;
                singleCombo.IsEnabled = isSet;
                unitBox.IsEnabled = isSet;
            };

            body.Children.Add(grid);
            _fieldRows.Add(rowControl);
        }

        scroll.Content = body;
        root.Children.Add(scroll);
        Content = root;
    }

    private void OnConfirm(BatchEditInspection inspection)
    {
        var edits = new List<BatchFieldEditItem>();
        var previewLines = new List<string>();
        if (_updateSummaryCheck.IsChecked == true)
        {
            previewLines.Add($"• 笔记 → {(_summaryBox.Text.Length == 0 ? "<清空>" : _summaryBox.Text)}");
        }

        try
        {
            foreach (FieldRowControls row in _fieldRows)
            {
                int modeIdx = row.ModeCombo.SelectedIndex;
                if (modeIdx == 0)
                {
                    continue;
                }

                bool isClear = row.Inspection.DataType == FieldDataType.ObjectRef ? modeIdx == 1 : modeIdx == 2;
                if (isClear)
                {
                    edits.Add(new BatchFieldEditItem(row.Inspection.FieldId, BatchFieldEditMode.Clear));
                    previewLines.Add($"• {row.Inspection.FieldName} → <清空已有值>");
                    continue;
                }

                var def = new FieldDefinitionDto(
                    row.Inspection.FieldId,
                    string.Empty,
                    row.Inspection.FieldName,
                    row.Inspection.DataType,
                    row.Inspection.Choices);

                FieldValueSaveInput input;
                if (row.Inspection.DataType == FieldDataType.SingleSelect)
                {
                    if (row.SingleChoiceCombo.SelectedItem is not FieldChoiceDto chosen)
                    {
                        throw new InvalidOperationException($"请为“{row.Inspection.FieldName}”选择一个选项。");
                    }
                    input = new FieldValueSaveInput(def.Id, ChoiceId: chosen.Id);
                    previewLines.Add($"• {def.Name} → {chosen.Label}");
                }
                else if (row.Inspection.DataType is FieldDataType.Number or FieldDataType.NumberWithUnit)
                {
                    string numText = row.ValueBox.Text.Trim();
                    if (!StrictNumericParser.TryParseDouble(numText, out double parsedNum))
                    {
                        throw new InvalidOperationException($"请输入有效数值：{def.Name}");
                    }
                    string? unit = string.IsNullOrWhiteSpace(row.UnitBox.Text) ? null : row.UnitBox.Text.Trim();
                    input = new FieldValueSaveInput(def.Id, RawText: numText, NumberValue: parsedNum, UnitText: unit);
                    previewLines.Add($"• {def.Name} → {numText} {unit}".Trim());
                }
                else if (row.Inspection.DataType == FieldDataType.NumberRange)
                {
                    string minText = row.RangeMinBox?.Text.Trim() ?? string.Empty;
                    string maxText = row.RangeMaxBox?.Text.Trim() ?? string.Empty;
                    if (!StrictNumericParser.TryParseDouble(minText, out double minV) ||
                        !StrictNumericParser.TryParseDouble(maxText, out double maxV))
                    {
                        throw new InvalidOperationException($"请输入有效的最小值和最大值：{def.Name}");
                    }
                    if (maxV < minV)
                    {
                        throw new InvalidOperationException($"“{def.Name}”的最大值不能小于最小值。");
                    }
                    string? unit = string.IsNullOrWhiteSpace(row.UnitBox.Text) ? null : row.UnitBox.Text.Trim();
                    input = new FieldValueSaveInput(def.Id, NumberValue: minV, NumberMaxValue: maxV, UnitText: unit);
                    previewLines.Add($"• {def.Name} → {minText} ~ {maxText} {unit}".Trim());
                }
                else if (row.Inspection.DataType is FieldDataType.Date or FieldDataType.DateTime)
                {
                    if (row.DatePicker?.SelectedDate is not DateTime chosenDate)
                    {
                        throw new InvalidOperationException($"请为“{def.Name}”选择一个日期。");
                    }
                    string iso = chosenDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                    input = new FieldValueSaveInput(def.Id, DateValue: iso);
                    previewLines.Add($"• {def.Name} → {iso}");
                }
                else
                {
                    input = MetadataService.ParseCellInput(def, row.ValueBox.Text);
                    previewLines.Add($"• {def.Name} → {row.ValueBox.Text.Trim()}");
                }

                edits.Add(new BatchFieldEditItem(def.Id, BatchFieldEditMode.Set, input));
            }
        }
        catch (Exception ex)
        {
            AppDialog.Show(this, Presentation.FailureText.Describe(ex), "请检查输入内容", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (previewLines.Count == 0)
        {
            AppDialog.Show(this, "请选择要修改的属性或勾选「修改笔记」。", "未选择更改内容", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string previewMsg = $"以下修改会覆盖 {inspection.TargetCount} 条记录中对应的内容。请确认：\n\n" +
                            string.Join("\n", previewLines.Take(12)) +
                            (previewLines.Count > 12 ? $"\n…等共 {previewLines.Count} 项更改" : string.Empty);

        if (inspection.TargetCount > 500)
            previewMsg += "\n\n超过 500 条记录，保存后无法撤销。保存过程中若中断，已完成的修改会保留。";

        if (AppDialog.Show(this, previewMsg, "确认批量修改", MessageBoxButton.OKCancel, MessageBoxImage.Question, confirmLabel: "保存修改") != MessageBoxResult.OK)
        {
            return;
        }

        Result = new BatchEditDialogResult(_updateSummaryCheck.IsChecked == true, _summaryBox.Text, edits);
        DialogResult = true;
        Close();
    }
}
