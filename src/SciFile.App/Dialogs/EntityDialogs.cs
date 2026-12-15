using SciFile.App.Controls;
using System.Windows;
using System.Windows.Controls;
using SciFile.Core.Domain;
using SciFile.Core.Services;

namespace SciFile.App.Dialogs;

public sealed record EntityDialogInput(ObjectKind Kind, string Title, string Code, string Summary);

/// <summary>
/// 新建或编辑科研虚拟实体对话框。
/// </summary>
public sealed class CreateOrEditEntityWindow : Window
{
    private readonly ComboBox _kindCombo;
    private readonly TextBox _titleBox;
    private readonly TextBox _codeBox;
    private readonly TextBox _summaryBox;

    public EntityDialogInput? Result { get; private set; }

    public CreateOrEditEntityWindow(
        ObjectKind initialKind = ObjectKind.Sample,
        EntitySummaryDto? existing = null,
        IReadOnlyList<ObjectKind>? allowedKinds = null)
    {
        bool isEdit = existing is not null;
        Title = isEdit ? $"编辑{ObjectKindHelper.ToDisplayLabel(existing!.Kind)}" : "新建科研记录";
        Width = 440;
        MinWidth = 440;
        MaxWidth = 620;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new DockPanel { Margin = new Thickness(14) };

        var btnPanel = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        Button okBtn = DialogActionButtons.Create(isEdit ? "保存" : "创建", isDefault: true);
        Button cancelBtn = DialogActionButtons.Create("取消", isCancel: true);
        btnPanel.Children.Add(okBtn);
        btnPanel.Children.Add(cancelBtn);
        root.Children.Add(btnPanel);

        var body = new StackPanel();
        if (!isEdit) body.Children.Add(new TextBlock { Text = "没有对应的文件，也可以记录样品、仪器、表征、测试或制备信息。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        body.Children.Add(new TextBlock { Text = "记录类型", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        _kindCombo = new OptionComboBox
        {
            ItemsSource = (allowedKinds ?? ObjectKindHelper.VirtualEntityKinds.Where(k => isEdit || k != ObjectKind.Project).ToArray())
                .Select(k => new KindItem(k, ObjectKindHelper.ToDisplayLabel(k))).ToArray(),
            DisplayMemberPath = nameof(KindItem.Label),
            IsEnabled = !isEdit,
            Margin = new Thickness(0, 0, 0, 8)
        };
        ObjectKind targetKind = existing?.Kind ?? (initialKind == ObjectKind.File ? ObjectKind.Sample : initialKind);
        _kindCombo.SelectedItem = ((KindItem[])_kindCombo.ItemsSource).FirstOrDefault(x => x.Kind == targetKind)
            ?? ((KindItem[])_kindCombo.ItemsSource)[0];
        body.Children.Add(_kindCombo);

        body.Children.Add(new TextBlock { Text = "名称", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        _titleBox = new TextBox { Text = existing?.Title ?? string.Empty, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 8) };
        body.Children.Add(_titleBox);

        body.Children.Add(new TextBlock { Text = "编号 / 代号", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        _codeBox = new TextBox { Text = existing?.Code ?? string.Empty, ToolTip = "如 S-01 或 EXP-2026-01", Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 8) };
        body.Children.Add(_codeBox);

        body.Children.Add(new TextBlock { Text = "笔记", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        _summaryBox = new TextBox
        {
            Text = existing?.Summary ?? string.Empty,
            ToolTip = "与表格中的笔记同步",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 96,
            MaxHeight = 200,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(6, 4, 6, 4)
        };
        body.Children.Add(_summaryBox);

        okBtn.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_titleBox.Text))
            {
                AppDialog.Show(this, "名称不能为空。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ObjectKind kind = (_kindCombo.SelectedItem as KindItem)?.Kind ?? targetKind;
            Result = new EntityDialogInput(kind, _titleBox.Text.Trim(), _codeBox.Text.Trim(), _summaryBox.Text);
            DialogResult = true;
        };

        // 小屏或长笔记时整体可滚动，笔记输入框不再被窗口高度裁掉。
        root.Children.Add(new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Max(240, SystemParameters.WorkArea.Height - 240)
        });
        Content = root;
    }

    private sealed record KindItem(ObjectKind Kind, string Label);
}

/// <summary>
/// 配置 ObjectRef 字段的多选与目标类型限制对话框。
/// </summary>
public sealed class ObjectRefFieldConfigWindow : Window
{
    public ObjectRefFieldConfig Result { get; private set; }

    public ObjectRefFieldConfigWindow(ObjectRefFieldConfig initial, string fieldName)
    {
        Result = initial;
        Title = $"引用记录设置：{fieldName}";
        Width = 380;
        Height = 290;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new DockPanel { Margin = new Thickness(14) };
        var btnPanel = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(btnPanel, Dock.Bottom);
        Button okBtn = DialogActionButtons.Create("确定", isDefault: true);
        Button cancelBtn = DialogActionButtons.Create("取消", isCancel: true);
        btnPanel.Children.Add(okBtn);
        btnPanel.Children.Add(cancelBtn);
        root.Children.Add(btnPanel);

        var body = new StackPanel();
        var allowMultipleCheck = new CheckBox
        {
            Content = "可以同时引用多条记录",
            IsChecked = initial.AllowMultiple,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 10)
        };
        body.Children.Add(allowMultipleCheck);

        body.Children.Add(new TextBlock
        {
            Text = "允许引用的类型",
            ToolTip = "全部留空时可引用任意类型",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        });

        HashSet<ObjectKind> allowedSet = initial.AllowedKinds?.ToHashSet() ?? new HashSet<ObjectKind>();
        var checks = new List<(ObjectKind Kind, CheckBox Box)>();
        foreach (ObjectKind k in ObjectKindHelper.VirtualEntityKinds.Prepend(ObjectKind.File))
        {
            var cb = new CheckBox
            {
                Content = ObjectKindHelper.ToDisplayLabel(k),
                IsChecked = allowedSet.Contains(k),
                Margin = new Thickness(6, 2, 0, 4)
            };
            body.Children.Add(cb);
            checks.Add((k, cb));
        }

        okBtn.Click += (_, _) =>
        {
            ObjectKind[] selected = checks.Where(x => x.Box.IsChecked == true).Select(x => x.Kind).ToArray();
            Result = new ObjectRefFieldConfig(
                allowMultipleCheck.IsChecked == true,
                selected.Length > 0 ? selected : null);
            DialogResult = true;
        };

        root.Children.Add(body);
        Content = root;
    }
}
