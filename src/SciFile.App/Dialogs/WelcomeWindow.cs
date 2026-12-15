using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SciFile.App.Presentation;
using SciFile.App.Services;

namespace SciFile.App.Dialogs;

/// <summary>没有当前项目时的欢迎窗口：提供新建和打开已有项目，不列项目。</summary>
internal sealed partial class WelcomeWindow : Window
{
    private sealed record ProjectAction(string Icon, string Title, string Description);

    private readonly App _app;

    internal HelpActions GuideActions { get; set; } = HelpActions.Desktop;
    private void Guide_Click(object sender, RoutedEventArgs e) => AppDialog.OpenGuide(this, GuideActions);

    public WelcomeWindow(App app)
    {
        _app = app;
        InitializeComponent();
        ConfigureAction(CreateProject, new("\uE8F4", "新建项目", "第一次整理？选择存有实验文件的文件夹，也可以选空文件夹。"),
            () => _app.TryCreateProjectFromWelcomeAsync(this), ProjectPresentationRules.NewProjectHint);
        ConfigureAction(OpenProject, new("\uE838", "打开已有项目", "选择用 SciFile 整理过的文件夹，或从备份解压出的项目文件夹。"),
            () => _app.TryOpenProjectFolderFromWelcomeAsync(this));
    }

    /// <summary>用户已通过本窗口打开或新建项目。</summary>
    public bool Started { get; private set; }

    private void ConfigureAction(Button button, ProjectAction content, Func<Task<bool>> action, string? tooltip = null)
    {
        button.Content = content;
        button.ToolTip = tooltip;
        AutomationProperties.SetName(button, content.Title);
        AutomationProperties.SetHelpText(button, tooltip ?? content.Description);
        button.Click += async (_, _) =>
        {
            if (await action()) CloseAfterOpening();
        };
    }

    private void ManageProjects_Click(object sender, RoutedEventArgs e)
    {
        var window = new ProjectManagementWindow { Owner = this };
        window.ShowDialog();
        if (_app.HasOpenProject) CloseAfterOpening();
    }

    private void CloseAfterOpening()
    {
        Started = true;
        Close();
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();
}
