using SciFile.App.Controls;
using System.Windows;
using System.Windows.Controls;
using SciFile.App.Presentation;
using SciFile.App.ViewModels;
using SciFile.Core.Domain;

namespace SciFile.App.Dialogs;

internal sealed class PermanentDeleteDialog : Window
{
    private readonly CheckBox _ignorePaths;

    private PermanentDeleteDialog(IReadOnlyList<FileItemViewModel> targets, AffectedRelationsPreview preview, string? projectRoot)
    {
        Title = "永久删除记录";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var body = new StackPanel { Margin = new Thickness(18) };
        body.Children.Add(new TextBlock
        {
            Text = $"确定永久删除 {targets.Count} 条记录吗？属性、标签和笔记将一起删除，无法撤销。\n\n还会解除 {preview.FileLinkCount} 条普通关联、" +
                $"其他记录中的 {preview.ReverseRefCount} 处引用和 {preview.DerivationCount} 条来源与产出关系。",
            TextWrapping = TextWrapping.Wrap
        });
        string names = string.Join(Environment.NewLine, targets.Take(8).Select(item =>
            item.IsVirtualEntity ? $"[{ObjectKindHelper.ToDisplayLabel(item.Kind)}] {item.Name}" : ProjectPathDisplay.Format(item.DisplayPath, projectRoot)));
        if (targets.Count > 8) names += $"\n另有 {targets.Count - 8} 条记录";
        body.Children.Add(new ScrollViewer
        {
            Content = new TextBlock { Text = names, TextWrapping = TextWrapping.Wrap },
            MaxHeight = 130,
            Margin = new Thickness(0, 10, 0, 10),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });

        bool hasFilePaths = targets.Any(item => item.IsPhysicalFile && !string.IsNullOrWhiteSpace(item.DisplayPath));
        var consequence = new TextBlock { TextWrapping = TextWrapping.Wrap };
        _ignorePaths = new CheckBox
        {
            Content = "以后扫描时忽略这些位置的文件",
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = hasFilePaths ? Visibility.Visible : Visibility.Collapsed
        };
        void UpdateConsequence() => consequence.Text = !hasFilePaths
            ? "其他记录和原文件不会被删除。"
            : _ignorePaths.IsChecked == true
                ? "原文件会保留。取消忽略前，这些位置的文件不会重新出现在列表中。"
                : "原文件会保留。下次扫描时文件可能重新出现，但不会找回已删除的整理信息。";
        _ignorePaths.Checked += (_, _) => UpdateConsequence();
        _ignorePaths.Unchecked += (_, _) => UpdateConsequence();
        UpdateConsequence();
        body.Children.Add(consequence);
        body.Children.Add(_ignorePaths);

        var buttons = new ActionButtonPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        Button remove = DialogActionButtons.Create("永久删除记录");
        remove.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(remove);
        buttons.Children.Add(DialogActionButtons.Create("取消", isDefault: true, isCancel: true));
        body.Children.Add(buttons);
        Content = body;
    }

    internal static bool? Confirm(Window owner, IReadOnlyList<FileItemViewModel> targets, AffectedRelationsPreview preview, string? projectRoot)
    {
        var window = new PermanentDeleteDialog(targets, preview, projectRoot) { Owner = owner };
        return window.ShowDialog() == true ? window._ignorePaths.IsChecked == true : null;
    }
}
