using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using SciFile.App.Workflows;

namespace SciFile.App.Controls;

/// <summary>
/// 右栏笔记编辑区：WPF 原生纯文本连续编辑。
/// 不再渲染 Markdown 或公式；输入法、方向键、删除、撤销全部走 WPF 原生输入栈，
/// 保存与切换隔离仍由 <see cref="INoteEditorBridge"/> 与既有自动保存管线负责。
/// </summary>
public sealed class NoteEditorHost : Border, INoteEditorBridge, IDisposable
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text),
        typeof(string),
        typeof(NoteEditorHost),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnTextPropertyChanged));

    public static readonly DependencyProperty PlaceholderTextProperty = DependencyProperty.Register(
        nameof(PlaceholderText),
        typeof(string),
        typeof(NoteEditorHost),
        new PropertyMetadata("点击此处记录实验条件、结果或结论…"));

    public static readonly DependencyProperty IsReadOnlyProperty = DependencyProperty.Register(
        nameof(IsReadOnly),
        typeof(bool),
        typeof(NoteEditorHost),
        new PropertyMetadata(false, (d, e) =>
        {
            var host = (NoteEditorHost)d;
            host._box.IsReadOnly = (bool)e.NewValue;
            host._box.IsReadOnlyCaretVisible = (bool)e.NewValue;
        }));

    /// <summary>归档项目以只读打开时，笔记只可查看和滚动，不能输入。</summary>
    public bool IsReadOnly
    {
        get => (bool)GetValue(IsReadOnlyProperty);
        set => SetValue(IsReadOnlyProperty, value);
    }

    private readonly TextBox _box;
    private readonly TextBlock _placeholder;
    private bool _textFromEditor;
    private bool _applyingExternal;
    private bool _userEdited;
    private bool _disposed;

    public NoteEditorHost()
    {
        CornerRadius = new CornerRadius(6);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(8, 6, 8, 6);
        MinHeight = 180;
        SetResourceReference(BorderBrushProperty, "App.Card.Border");
        SetResourceReference(BackgroundProperty, "App.Card.Background");

        _box = new TextBox
        {
            AcceptsReturn = true,
            AcceptsTab = false,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(2),
            Height = 320,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FontSize = 13,
            SpellCheck = { IsEnabled = false },
        };
        _box.SetResourceReference(Control.FontFamilyProperty, "App.Font.Ui");
        _box.SetResourceReference(TextElement.ForegroundProperty, "App.Button.Foreground");
        _box.TextChanged += OnEditorTextChanged;
        _box.PreviewKeyDown += OnEditorPreviewKeyDown;
        _box.PreviewMouseWheel += OnEditorPreviewMouseWheel;
        _box.GotKeyboardFocus += (_, _) => UpdatePlaceholder();
        _box.LostKeyboardFocus += (_, _) => UpdatePlaceholder();

        _placeholder = new TextBlock
        {
            IsHitTestVisible = false,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(10, 8, 10, 0),
            FontSize = 13,
            Opacity = 0.6,
        };
        _placeholder.SetResourceReference(TextBlock.FontFamilyProperty, "App.Font.Ui");
        _placeholder.SetResourceReference(TextElement.ForegroundProperty, "App.Text.Secondary");

        var grid = new Grid();
        grid.Children.Add(_box);
        grid.Children.Add(_placeholder);
        Child = grid;
        UpdatePlaceholder();
    }

    public string Text
    {
        get => (string)(GetValue(TextProperty) ?? string.Empty);
        set => SetValue(TextProperty, value);
    }

    public string PlaceholderText
    {
        get => (string)(GetValue(PlaceholderTextProperty) ?? string.Empty);
        set => SetValue(PlaceholderTextProperty, value);
    }

    /// <summary>当前装载的文档标识（项目 + 对象），用于切换记录时判断是否保留撤销历史。</summary>
    public string DocumentKey { get; private set; } = string.Empty;

    /// <summary>纯文本编辑器始终可用，不再有"未初始化/回退"状态。</summary>
    public bool IsEditorReady => true;

    public bool IsFallback => false;

    public string? FallbackReason => null;

    public bool IsActive => true;


    public event EventHandler? StateChanged;

    private static void OnTextPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is NoteEditorHost host && !host._textFromEditor)
        {
            host.ApplyExternalText((string?)e.NewValue ?? string.Empty);
        }
    }

    /// <summary>装载指定记录的文本；光标位置按文档标识缓存，切回时回到原处。</summary>
    public void LoadDocument(string documentKey, string? text)
    {
        string nextKey = documentKey ?? string.Empty;
        string nextText = text ?? string.Empty;
        bool isNewDocument = !string.Equals(nextKey, DocumentKey, StringComparison.Ordinal);

        if (isNewDocument)
        {
            DocumentKey = nextKey;
        }

        ApplyExternalText(nextText);
        UpdatePlaceholder();
    }

    public Task<bool> TryInitializeAsync() => Task.FromResult(true);

    public void ApplyThemePalette() => UpdatePlaceholder();

    /// <summary>
    /// 快照以绑定值（Text）为准：它在每次用户输入时同步更新。
    /// 当前记录还没有任何用户输入时返回"未确认"，让离开序列沿用 ViewModel 里的详情，
    /// 避免记录刚切换、详情尚未落地时把空文本写回正在保存的那条记录。
    /// </summary>
    Task<NoteEditorSnapshot> INoteEditorBridge.CaptureSnapshotAsync(CancellationToken cancellationToken) =>
        Task.FromResult(_userEdited
            ? new NoteEditorSnapshot(Text, Confirmed: true, TimedOut: false)
            : NoteEditorSnapshot.Unavailable(Text));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _box.TextChanged -= OnEditorTextChanged;
        _box.PreviewKeyDown -= OnEditorPreviewKeyDown;
        _box.PreviewMouseWheel -= OnEditorPreviewMouseWheel;
        StateChanged = null;
    }

    private void OnEditorTextChanged(object sender, TextChangedEventArgs e)
    {
        UpdatePlaceholder();
        if (_applyingExternal)
        {
            return;
        }

        _userEdited = true;

        _textFromEditor = true;
        try
        {
            Text = _box.Text ?? string.Empty;
        }
        finally
        {
            _textFromEditor = false;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>外部更新（保存回写、批量编辑、切换记录）不动撤销历史以外的内容：只替换文本并保留光标。</summary>
    private void ApplyExternalText(string text)
    {
        if (string.Equals(_box.Text, text, StringComparison.Ordinal))
        {
            UpdatePlaceholder();
            return;
        }

        int caret = Math.Min(_box.CaretIndex, text.Length);
        _userEdited = false;
        _applyingExternal = true;
        try
        {
            _box.Text = text;
            _box.CaretIndex = caret;
        }
        finally
        {
            _applyingExternal = false;
        }

        UpdatePlaceholder();
    }

    /// <summary>Escape 退出编辑区：焦点交给主窗口，不触发清空选择等全局动作。</summary>
    private void OnEditorPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        e.Handled = true;
        Keyboard.ClearFocus();
        if (Window.GetWindow(this) is { } owner)
        {
            FocusManager.SetFocusedElement(owner, null);
        }
    }

    /// <summary>
    /// 嵌套滚动交接：内层还能滚时滚动笔记自身（一格约 3 行，与普通文本框节奏一致）；
    /// 到达上/下边界或内容不足一屏时，把这一格滚轮转给外层预览页，实现"笔记 → 预览"整页连续滚动。
    /// 手动滚动而不是依赖 TextBox 内层，避免"鼠标已不在编辑区/内层未拿到焦点时滚轮丢失"。
    /// </summary>
    private void OnEditorPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        ScrollViewer? inner = FindInnerScrollViewer(_box);
        if (inner is not null)
        {
            bool scrollUp = e.Delta > 0;
            double offset = inner.VerticalOffset;
            double max = Math.Max(0, inner.ScrollableHeight);
            if (scrollUp ? offset > 0.5 : offset < max - 0.5)
            {
                double target = offset - e.Delta * 0.5;
                inner.ScrollToVerticalOffset(Math.Clamp(target, 0, max));
                e.Handled = true;
                return;
            }
        }

        ScrollViewer? outer = FindOuterScrollViewer();
        if (outer is null)
        {
            return;
        }

        double outerTarget = outer.VerticalOffset - e.Delta * 0.5;
        outer.ScrollToVerticalOffset(Math.Clamp(outerTarget, 0, Math.Max(0, outer.ScrollableHeight)));
        e.Handled = true;
    }

    private ScrollViewer? FindOuterScrollViewer()
    {
        DependencyObject? current = VisualTreeHelper.GetParent(this);
        while (current is not null)
        {
            if (current is ScrollViewer viewer)
            {
                return viewer;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void UpdatePlaceholder()
    {
        bool empty = string.IsNullOrEmpty(_box.Text);
        _placeholder.Text = PlaceholderText;
        _placeholder.Visibility = empty && !_box.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
    }

    private static ScrollViewer? FindInnerScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer)
        {
            return viewer;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            if (FindInnerScrollViewer(VisualTreeHelper.GetChild(root, index)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

}
