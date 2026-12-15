using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SciFile.App.Controls;
using SciFile.App.Presentation;
using SciFile.App.Services;

namespace SciFile.App.Dialogs;

internal static class AppDialog
{
    public static void OpenGuide(Window owner, HelpActions actions)
    {
        string message = actions.OpenPage(ReleaseInfo.Guide);
        if (message.Length == 0) return;
        while (Show(owner, message, "使用指南", MessageBoxButton.OKCancel, MessageBoxImage.Warning,
                   MessageBoxResult.Cancel, "复制网址", address: ReleaseInfo.Guide) == MessageBoxResult.OK)
        {
            message = actions.Copy(ReleaseInfo.Guide, out bool copied);
            if (copied) return;
        }
    }

    public static MessageBoxResult Show(string message, string title, MessageBoxButton buttons, MessageBoxImage image,
        MessageBoxResult defaultResult = MessageBoxResult.None)
        => Show(null, message, title, buttons, image, defaultResult);

    public static MessageBoxResult Show(Window? owner, string message, string title, MessageBoxButton buttons, MessageBoxImage image,
        MessageBoxResult defaultResult = MessageBoxResult.None, string? confirmLabel = null, string? declineLabel = null,
        string? address = null)
    {
        var application = Application.Current;
        owner = owner is { IsVisible: true } ? owner : application.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive);
        var previousMainWindow = application.MainWindow;
        var previousShutdownMode = application.ShutdownMode;
        if (owner is null) application.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        try
        {
            var window = new Window
            {
                Title = title,
                Owner = owner,
                ShowInTaskbar = false,
                Width = Math.Min(420, SystemParameters.WorkArea.Width),
                MaxHeight = Math.Max(180, SystemParameters.WorkArea.Height - 48),
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
                UseLayoutRounding = true
            };
            window.SetResourceReference(FrameworkElement.StyleProperty, "App.Window");
            var body = new DockPanel();
            var actions = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right };
            var footer = new Border
            {
                Child = actions,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(16, 12, 16, 12)
            };
            footer.SetResourceReference(Border.BorderBrushProperty, "App.Card.Border");
            DockPanel.SetDock(footer, Dock.Bottom);
            body.Children.Add(footer);
            var content = new StackPanel { Margin = new Thickness(16) };
            var messageText = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
            if (image is MessageBoxImage.Error or MessageBoxImage.Warning)
            {
                AutomationProperties.SetLiveSetting(messageText, AutomationLiveSetting.Assertive);
            }
            content.Children.Add(messageText);
            if (address != null)
            {
                var url = new TextBox { Text = address, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 8, 0, 0) };
                AutomationProperties.SetName(url, "网址");
                content.Children.Add(url);
            }
            body.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            window.Content = body;

            MessageBoxResult[] choices = buttons switch
            {
                MessageBoxButton.OKCancel => [MessageBoxResult.OK, MessageBoxResult.Cancel],
                MessageBoxButton.YesNo => [MessageBoxResult.Yes, MessageBoxResult.No],
                MessageBoxButton.YesNoCancel => [MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel],
                _ => [MessageBoxResult.OK]
            };
            if (!choices.Contains(defaultResult)) defaultResult = choices[0];
            var result = MessageBoxResult.None;
            foreach (var choice in choices)
            {
                string label = choice switch
                {
                    MessageBoxResult.Yes => confirmLabel ?? "是",
                    MessageBoxResult.No => declineLabel ?? "否",
                    MessageBoxResult.Cancel => "取消",
                    _ => confirmLabel ?? "确定"
                };
                var button = DialogActionButtons.Create(label, choice == defaultResult, choice == MessageBoxResult.Cancel);
                button.Click += (_, _) => { result = choice; window.DialogResult = true; };
                actions.Children.Add(button);
            }
            if (buttons == MessageBoxButton.YesNo)
                window.Closing += (_, args) => args.Cancel = result == MessageBoxResult.None;
            window.ShowDialog();
            return result == MessageBoxResult.None
                ? buttons == MessageBoxButton.OK ? MessageBoxResult.OK : MessageBoxResult.Cancel
                : result;
        }
        finally
        {
            if (owner is null)
            {
                application.MainWindow = previousMainWindow;
                application.ShutdownMode = previousShutdownMode;
            }
        }
    }
}
