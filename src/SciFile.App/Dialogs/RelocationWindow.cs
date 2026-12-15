using SciFile.App.Controls;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SciFile.App.Presentation;
using SciFile.Core.Services;

namespace SciFile.App.Dialogs;

/// <summary>
/// 失联文件候选重定位对话框：自动展示体积/时间/同名推荐路径，也支持手动浏览目标文件。
/// </summary>
public sealed class RelocationWindow : Window
{
    private sealed record CandidateRow(RelocationCandidate Candidate, string PathLabel)
    {
        public string Line => $"{Candidate.MatchReason}\n{PathLabel}";
    }

    public string? SelectedTargetPath { get; private set; }

    public RelocationWindow(
        string missingDisplayPath,
        IReadOnlyList<RelocationCandidate> candidates,
        string? projectRoot = null)
    {
        Title = "重新指定文件位置";
        Width = 720;
        Height = 460;
        MinWidth = 540;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new DockPanel { Margin = new Thickness(14) };

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(header, Dock.Top);
        header.Children.Add(new TextBlock
        {
            Text = $"原文件位置：{ProjectPathDisplay.Format(missingDisplayPath, projectRoot)}",
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        });
        header.Children.Add(new TextBlock
        {
            Text = candidates.Count > 0
                ? $"{candidates.Count} 个可能匹配的文件"
                : "没找到匹配的文件，请手动选择。",
            ToolTip = candidates.Count > 0 ? "请核对文件名、大小和修改时间，确认是同一个文件。" : null,
            Opacity = 0.85
        });
        root.Children.Add(header);

        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        var browseBtn = new Button { Content = "手动选择文件…", Padding = new Thickness(10, 5, 10, 5) };
        DockPanel.SetDock(browseBtn, Dock.Left);

        var rightBtns = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right };
        Button okBtn = DialogActionButtons.Create("使用选中的文件", isDefault: true);
        Button cancelBtn = DialogActionButtons.Create("取消", isCancel: true);
        rightBtns.Children.Add(okBtn);
        rightBtns.Children.Add(cancelBtn);
        footer.Children.Add(browseBtn);
        footer.Children.Add(rightBtns);
        root.Children.Add(footer);

        var rows = new ObservableCollection<CandidateRow>(
            candidates.Select(c => new CandidateRow(c, ProjectPathDisplay.Format(c.DisplayPath, projectRoot))));
        var list = new ListBox
        {
            ItemsSource = rows,
            DisplayMemberPath = nameof(CandidateRow.Line)
        };
        if (rows.Count > 0)
        {
            list.SelectedIndex = 0;
        }
        else
        {
            okBtn.IsEnabled = false;
        }

        list.MouseDoubleClick += (_, _) =>
        {
            if (list.SelectedItem is CandidateRow row)
            {
                SelectedTargetPath = row.Candidate.DisplayPath;
                DialogResult = true;
                Close();
            }
        };

        okBtn.Click += (_, _) =>
        {
            if (list.SelectedItem is not CandidateRow row) return;
            SelectedTargetPath = row.Candidate.DisplayPath;
            DialogResult = true;
            Close();
        };

        browseBtn.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog { Multiselect = false, Title = "在项目文件夹中选择文件的新位置" };
            if (dlg.ShowDialog(this) == true)
            {
                SelectedTargetPath = dlg.FileName;
                DialogResult = true;
                Close();
            }
        };

        root.Children.Add(list);
        Content = root;
    }
}
