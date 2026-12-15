using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SciFile.Core.Domain;

namespace SciFile.App;

public partial class MainWindow
{
    private bool _suppressSuggestionFocus;

    private (TextBox Input, ListBox List)? GetMetadataPicker(object sender)
    {
        if ((ReferenceEquals(sender, FieldInputBox) || ReferenceEquals(sender, FieldSuggestionsList)) &&
            FieldInputBox is not null && FieldSuggestionsList is not null) return (FieldInputBox, FieldSuggestionsList);
        if ((ReferenceEquals(sender, TagInputBox) || ReferenceEquals(sender, TagSuggestionsList)) &&
            TagInputBox is not null && TagSuggestionsList is not null) return (TagInputBox, TagSuggestionsList);
        return null;
    }

    private void CloseMetadataSuggestions()
    {
        if (FieldSuggestionsList is not null) FieldSuggestionsList.Visibility = Visibility.Collapsed;
        if (TagSuggestionsList is not null) TagSuggestionsList.Visibility = Visibility.Collapsed;
    }

    private void OpenMetadataSuggestions(object sender)
    {
        if (_suppressSuggestionFocus || GetMetadataPicker(sender) is not { } picker) return;
        CloseMetadataSuggestions();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_viewModel.IsSelectedDetailReady || !ReferenceEquals(DataContext, _viewModel) ||
                (!picker.Input.IsKeyboardFocusWithin && !picker.List.IsKeyboardFocusWithin)) return;
            picker.List.Visibility = picker.List.HasItems ? Visibility.Visible : Visibility.Collapsed;
            picker.List.SelectedIndex = string.IsNullOrWhiteSpace(picker.Input.Text) || !picker.List.HasItems ? -1 : 0;
            if (picker.List.Visibility == Visibility.Visible) picker.List.BringIntoView();
        }));
    }

    private void OnMetadataInputGotFocus(object sender, KeyboardFocusChangedEventArgs e) => OpenMetadataSuggestions(sender);
    private void OnMetadataInputMouseDown(object sender, MouseButtonEventArgs e) => OpenMetadataSuggestions(sender);
    private void OnMetadataInputTextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox { IsKeyboardFocusWithin: true }) OpenMetadataSuggestions(sender);
    }

    private void OnMetadataPickerLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (GetMetadataPicker(sender) is not { } picker) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!picker.Input.IsKeyboardFocusWithin && !picker.List.IsKeyboardFocusWithin)
                picker.List.Visibility = Visibility.Collapsed;
        }));
    }

    private void OnMetadataPickerWindowMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject hit) return;
        var input = FindAncestor<TextBox>(hit);
        var list = FindAncestor<ListBox>(hit);
        if (ReferenceEquals(input, FieldInputBox) || ReferenceEquals(input, TagInputBox) ||
            ReferenceEquals(list, FieldSuggestionsList) || ReferenceEquals(list, TagSuggestionsList)) return;
        CloseMetadataSuggestions();
    }

    private async Task HandleMetadataPickerKeyAsync(object sender, KeyEventArgs e)
    {
        // IME uses this key event to accept composition; it must not also attach metadata.
        if (e.Key == Key.ImeProcessed || GetMetadataPicker(sender) is not { } picker) return;
        if (e.Key is Key.Up or Key.Down)
        {
            e.Handled = true;
            picker.List.Visibility = picker.List.HasItems ? Visibility.Visible : Visibility.Collapsed;
            if (!picker.List.HasItems) return;
            int index = picker.List.SelectedIndex;
            picker.List.SelectedIndex = index < 0 ? (e.Key == Key.Down ? 0 : picker.List.Items.Count - 1)
                : Math.Clamp(index + (e.Key == Key.Down ? 1 : -1), 0, picker.List.Items.Count - 1);
            picker.List.ScrollIntoView(picker.List.SelectedItem);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            picker.List.Visibility = Visibility.Collapsed;
            if (!e.IsRepeat && ReferenceEquals(sender, TagInputBox) &&
                (string.IsNullOrWhiteSpace(picker.Input.Text) || _viewModel.AddTagCommand.IsRunning))
                await _viewModel.CancelNewTagAsync();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (e.IsRepeat) return;
            object? target = picker.List.Visibility == Visibility.Visible ? picker.List.SelectedItem : null;
            if (target is null && !string.IsNullOrWhiteSpace(picker.Input.Text) && picker.List.HasItems)
                target = picker.List.Items[0];
            await ConfirmMetadataSuggestionAsync(picker.Input, picker.List, target);
        }
    }

    private async void OnMetadataSuggestionKeyDown(object sender, KeyEventArgs e) => await HandleMetadataPickerKeyAsync(sender, e);

    private async void OnMetadataSuggestionMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (GetMetadataPicker(sender) is not { } picker || e.OriginalSource is not DependencyObject hit ||
            ItemsControl.ContainerFromElement(picker.List, hit) is not ListBoxItem row) return;
        e.Handled = true;
        await ConfirmMetadataSuggestionAsync(picker.Input, picker.List, row.DataContext);
    }

    private async Task ConfirmMetadataSuggestionAsync(TextBox input, ListBox list, object? target)
    {
        if (_suppressSuggestionFocus || (target is null && string.IsNullOrWhiteSpace(input.Text))) return;
        list.Visibility = Visibility.Collapsed;
        _suppressSuggestionFocus = true;
        try
        {
            input.Focus();
            if (ReferenceEquals(input, FieldInputBox))
            {
                var field = target as FieldDefinitionDto;
                if (_viewModel.AddFieldCommand.CanExecute(field)) await _viewModel.AddFieldCommand.ExecuteAsync(field);
            }
            else
            {
                var tag = target as TagDto;
                if (_viewModel.AddTagCommand.CanExecute(tag)) await _viewModel.AddTagCommand.ExecuteAsync(tag);
            }
        }
        catch (Exception ex) { _viewModel.StatusText = $"添加失败：{Presentation.FailureText.Describe(ex)}"; }
        finally { _suppressSuggestionFocus = false; }
    }
}
