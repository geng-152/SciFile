using SciFile.App.Controls;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using SciFile.App.Presentation;
using SciFile.Core.Projects;

namespace SciFile.App.Dialogs;

/// <summary>选择项目文件夹。新建时额外收集项目名称；只做输入与本地校验，真正创建由 App 层执行。</summary>
internal static class ProjectFolderDialog
{
    public static string? PickFolder(Window owner, string title)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = title,
            Multiselect = false,
        };
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }

    public static bool TryPickNewProject(Window owner, ProjectCatalog catalog, out string name, out string folder)
    {
        var dialog = new NewProjectFolderDialog(catalog) { Owner = owner };
        bool? result = dialog.ShowDialog();
        name = dialog.ProjectName;
        folder = dialog.FolderPath;
        return result == true;
    }

    private sealed class NewProjectFolderDialog : Window
    {
        private readonly ProjectCatalog _catalog;
        private readonly TextBox _folder = new() { IsReadOnly = true };
        private readonly TextBox _name = new() { MaxLength = 100 };
        private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        private readonly Button _ok;

        public NewProjectFolderDialog(ProjectCatalog catalog)
        {
            _catalog = catalog;
            Title = "新建项目";
            Width = 560;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;

            var root = new StackPanel { Margin = new Thickness(20) };
            root.Children.Add(new TextBlock { Text = "项目文件夹", ToolTip = ProjectPresentationRules.NewProjectHint, Margin = new Thickness(0, 0, 0, 4) });
            var folderRow = new DockPanel { LastChildFill = true };
            var browse = new Button { Content = "浏览…", MinWidth = 76, Margin = new Thickness(6, 0, 0, 0) };
            browse.Click += async (_, _) =>
            {
                string? picked = ProjectFolderDialog.PickFolder(this, "选择项目文件夹");
                if (picked is not null)
                {
                    _folder.Text = picked;
                    if (string.IsNullOrWhiteSpace(_name.Text) || _name.Text == "项目")
                    {
                        _name.Text = new DirectoryInfo(picked).Name;
                    }
                }

                await ValidateAsync();
            };
            DockPanel.SetDock(browse, Dock.Right);
            folderRow.Children.Add(browse);
            folderRow.Children.Add(_folder);
            root.Children.Add(folderRow);
            root.Children.Add(new TextBlock
            {
                Text = ProjectPresentationRules.NewProjectHint + "\n笔记、标签等保存在项目内的 .scifile 文件夹中，请勿删除。",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0)
            });

            root.Children.Add(new TextBlock { Text = "项目名称", Margin = new Thickness(0, 12, 0, 4) });
            root.Children.Add(_name);
            root.Children.Add(_error);

            var buttons = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            _ok = DialogActionButtons.Create("创建并打开", isDefault: true);
            _ok.IsEnabled = false;
            _ok.Click += (_, _) =>
            {
                if (!_ok.IsEnabled) return;
                var location = ProjectCreationLocation.Inspect(FolderPath);
                if (location.Error is not null) { _error.Text = location.Error; return; }
                if (location.Warning is not null && AppDialog.Show(this, location.Warning, "确认项目位置",
                        MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel, "仍然创建") != MessageBoxResult.OK)
                    return;
                DialogResult = true;
            };
            buttons.Children.Add(_ok);
            buttons.Children.Add(DialogActionButtons.Create("取消", isCancel: true));
            root.Children.Add(buttons);
            Content = root;
            _folder.TextChanged += async (_, _) => await ValidateAsync();
            _name.TextChanged += async (_, _) => await ValidateAsync();
            Loaded += async (_, _) => { _name.Focus(); _name.SelectAll(); await ValidateAsync(); };
        }

        public string FolderPath => _folder.Text.Trim();
        public string ProjectName => _name.Text.Trim();

        private async Task ValidateAsync()
        {
            string folder = FolderPath;
            string name = ProjectName;
            string? error = null;
            if (folder.Length == 0) error = "请选择一个项目文件夹。";
            else if (!Directory.Exists(folder)) error = "所选文件夹不存在或不可访问。";
            else if (name.Length == 0) error = "请填写项目名称。";
            else
            {
                try { ProjectManifest.NormalizeName(name); }
                catch (ArgumentException ex) { error = FailureText.Describe(ex); }
                if (error is null)
                {
                    error = ProjectNestingRules.ValidateCreateRoot(folder, _catalog.Projects);
                }

                if (error is null && (Directory.Exists(Path.Combine(folder, ProjectLayout.ManagementDirectoryName)) ||
                                      File.Exists(Path.Combine(folder, ProjectLayout.ManagementDirectoryName))))
                {
                    error = "这里已经有 .scifile。请用「打开已有项目」打开，或另选文件夹新建。请勿删除 .scifile。";
                }
            }

            _error.Text = error ?? string.Empty;
            _ok.IsEnabled = error is null;
            await Task.CompletedTask;
        }
    }
}
