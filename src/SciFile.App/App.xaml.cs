using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SciFile.App.Controls;
using SciFile.App.Dialogs;
using SciFile.App.Presentation;
using SciFile.App.Services;
using SciFile.App.ViewModels;
using SciFile.Core.Projects;
using SciFile.Core.Scanning;

namespace SciFile.App;

public partial class App : Application
{
    // 在 Application 基类构造之前启动独立的解码和布局准备。
    private readonly Task<BitmapImage> _startupLogo = PrepareStartup();

    public App()
    {
        // Set before InitializeComponent creates Fluent resources or any HWND.
        // 默认软件渲染规避"最大化残影"；笔记编辑区已改为 WPF 纯文本，不再依赖合成宿主。
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        if (Environment.GetCommandLineArgs().Length == 1)
        {
            if (AcquireInstance()) _startupCatalog = ReadStartupCatalogAsync();
        }
    }

    private static Task<BitmapImage> PrepareStartup()
    {
        var logo = Task.Run(DecodeStartupLogo);
        if (Environment.ProcessorCount < 2) return logo;
        var thread = new Thread(WarmLayout) { Name = "SciFile.WarmLayout", IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return logo;
    }

    // WPF 第一次连接父子控件、解析绑定和测量中英文字体较慢。预热树无窗口、不使用
    // 应用样式或数据，不跨线程传递 UI 对象，主线程也不等待预热完成。
    private static void WarmLayout()
    {
        try
        {
            try
            {
                var text = new TextBlock
                {
                    Style = null, FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"), FontSize = 13
                };
                text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding { Source = "欢迎使用 SciFile" });
                var grid = new Grid { Style = null };
                var presenter = new ContentPresenter { Style = null, Content = text };
                grid.Children.Add(new Border { Style = null, Child = presenter });
                _ = Button.IsDefaultProperty;
                grid.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                grid.Arrange(new Rect(grid.DesiredSize));
            }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }
        catch (Exception ex)
        {
            // 辅助线程失败时仍由真实窗口按正常路径初始化。
            System.Diagnostics.Trace.WriteLine($"Layout warm-up skipped: {ex}");
        }
    }

    private Mutex? _singleInstanceMutex;
    private bool _isPrimaryInstance;
    private Task<ProjectCatalog>? _startupCatalog;
    private ShortcutPreferences? _shortcuts;
    public ShortcutPreferences Shortcuts => _shortcuts ??= new();
    private string _themePreference = "System";
    private int _handlingDispatcherCrash;
    private static ScrollBar? _scrollBarDragBar;

    // 不在工作线程访问 WPF 资源字典。解码完成就释放原始流，两个启动窗口共用冻结图像。
    private static BitmapImage DecodeStartupLogo()
    {
        using Stream stream = typeof(App).Assembly.GetManifestResourceStream("SciFile.StartupLogo.png")
            ?? throw new InvalidOperationException("未找到启动图标。");
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 384;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    /// <summary>当前是否落在深色调色板（ApplyThemePalette 解析系统/用户偏好后的结果）。</summary>
    internal bool IsDarkPaletteActive { get; private set; }


    public void SetThemePreference(string? preference)
    {
        string normalized = preference is "Light" or "Dark" ? preference : "System";
        if (_themePreference == normalized && _activePalette is not null) return;
        _themePreference = normalized;
        ApplyThemePalette();
    }

    private void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (!Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(new Action(ApplyThemePalette));
    }

    /// <summary>槽位按下：跳到指针比例位置并抓住鼠标；按在滑块上则保留原生拖拽。</summary>
    private static void OnScrollBarPressed(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ScrollBar bar || e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (e.OriginalSource is Thumb or RepeatButton)
        {
            return;
        }

        _scrollBarDragBar = bar;
        ScrollBarToPointer(bar, e.GetPosition(bar));
        bar.CaptureMouse();
        e.Handled = true;
    }

    private static void OnScrollBarDragged(object sender, MouseEventArgs e)
    {
        if (_scrollBarDragBar is not { } bar || !ReferenceEquals(sender, bar))
        {
            return;
        }

        if (e.LeftButton == MouseButtonState.Released)
        {
            _scrollBarDragBar = null;
            return;
        }

        ScrollBarToPointer(bar, e.GetPosition(bar));
        e.Handled = true;
    }

    private static void OnScrollBarReleased(object sender, MouseButtonEventArgs e)
    {
        if (_scrollBarDragBar is not { } bar || !ReferenceEquals(sender, bar))
        {
            return;
        }

        _scrollBarDragBar = null;
        if (bar.IsMouseCaptured)
        {
            bar.ReleaseMouseCapture();
        }
    }

    /// <summary>把指针在槽位中的比例换算成滚动偏移（指针落在滑块中段），并同步给内部 ScrollViewer。</summary>
    private static void ScrollBarToPointer(ScrollBar bar, Point position)
    {
        bool vertical = bar.Orientation == Orientation.Vertical;
        double track = vertical ? bar.ActualHeight : bar.ActualWidth;
        if (track <= 0)
        {
            return;
        }

        double fraction = Math.Clamp((vertical ? position.Y : position.X) / track, 0d, 1d);
        double viewport = bar.ViewportSize;
        double maximum = bar.Maximum;
        if (double.IsNaN(viewport) || double.IsNaN(maximum) || maximum <= 0)
        {
            return;
        }

        double target = Math.Clamp(fraction * (maximum + viewport) - viewport / 2d, 0d, maximum);
        if (bar.TemplatedParent is ScrollViewer viewer)
        {
            if (vertical)
            {
                viewer.ScrollToVerticalOffset(target);
            }
            else
            {
                viewer.ScrollToHorizontalOffset(target);
            }

            // 程序化偏移不会自行抛 ScrollBar.Scroll，而列表自动补页正是监听该事件；
            // 这里补发同一个位置，保证拖到顶部/底部能继续加载上一页/下一页。
            bar.RaiseEvent(new ScrollEventArgs(ScrollEventType.ThumbPosition, target)
            {
                RoutedEvent = ScrollBar.ScrollEvent
            });
            return;
        }

        bar.Value = bar.Minimum + target;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnWindowLoaded));
        // 滚动条缩成小帽时仍可操作：在槽位任意位置按下即跳到该比例位置，并可继续拖拽。
        EventManager.RegisterClassHandler(typeof(ScrollBar), UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnScrollBarPressed), true);
        EventManager.RegisterClassHandler(typeof(ScrollBar), UIElement.PreviewMouseMoveEvent, new MouseEventHandler(OnScrollBarDragged), true);
        EventManager.RegisterClassHandler(typeof(ScrollBar), UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(OnScrollBarReleased), true);
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        bool deferLogo = _startupCatalog is not null;
        if (!deferLogo) ApplyThemePalette();
        if (!deferLogo) Resources["App.Startup.Logo"] = await _startupLogo;


        DispatcherUnhandledException += (_, exArgs) =>
        {
            exArgs.Handled = true;
            if (Interlocked.Exchange(ref _handlingDispatcherCrash, 1) != 0) return;
            var report = WriteCrashLog("DispatcherUnhandledException", exArgs.Exception);
            try { new SupportWindow(report).ShowDialog(); }
            catch { MessageBox.Show($"{report.Summary}\n{report.LogStatus}\n程序将退出。", "SciFile 运行错误"); }
            finally { Shutdown(1); }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, exArgs) =>
        {
            if (exArgs.ExceptionObject is Exception ex)
                WriteCrashLog("AppDomain.UnhandledException", ex);
        };


        if (!AcquireInstance())
        {
            AppDialog.Show(
                "SciFile 已在运行中，请勿同时开启多个实例。",
                "SciFile",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        try
        {
            try
            {
                _projects = await (_startupCatalog ?? ReadStartupCatalogAsync());
                _startupCatalog = null;
                // 项目主题偏好先按上次记忆套用，避免启动层先浅后深闪换。
                SetThemePreference(_projects.ThemePreference);
            }
            catch (Exception ex)
            {
                if (_activePalette is null) ApplyThemePalette();
                AppDialog.Show($"本机项目列表无法读取，原有文件未被修改。\n{FailureText.Describe(ex)}", "SciFile 启动错误", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }

            // 普通启动把解码与主题应用重叠，在第一次创建窗口之前交给 UI 线程。
            if (deferLogo) Resources["App.Startup.Logo"] = await _startupLogo;
            ProjectRecord? openTarget = _projects.ActiveProject;
            if (openTarget is not null && !await Task.Run(() => Directory.Exists(openTarget.RootPath)))
            {
                AppDialog.Show($"上次的项目位置暂时无法访问：\n{openTarget.RootPath}\n\n它可能已被移动、删除，或所在驱动器未连接。项目记录保持不变，可在项目管理窗口重新指定项目位置。",
                    "SciFile", MessageBoxButton.OK, MessageBoxImage.Warning);
                openTarget = null;
            }

            if (openTarget is null)
            {
                var welcome = new Dialogs.WelcomeWindow(this);
                welcome.ShowDialog();
                if (!welcome.Started) Shutdown(0);
                return;
            }

            ProjectLoadingWindow? splash = null;
            try
            {
                splash = new ProjectLoadingWindow(openTarget.Name);
                splash.Show();
                await LoadShortcutsAsync();
                var checkedProject = await CheckFolderAsync(splash, openTarget.RootPath, openTarget.Id);
                if (checkedProject is null)
                {
                    CloseSplashBeforeWelcome(splash);
                    await ShowWelcomeUntilResolvedAsync(null);
                    return;
                }
                openTarget = checkedProject.Project;
                _workspace = await ProjectWorkspace.OpenAsync(ProjectLayout.ForRoot(openTarget.RootPath), openTarget.IsArchived,
                    new Progress<ScanProgressReport>(splash.UpdateProgress), expectedId: openTarget.Id,
                    backgroundCheck: checkedProject.Kind == ProjectOpenKind.Registered, checkedProject: checkedProject);
                await _projects.ActivateAsync(openTarget.Id);
                _workspace.ViewModel.SetProjects(_projects.Projects, openTarget);
                DesktopLayout? savedLayout = await PrepareWorkspaceViewAsync(_workspace.ViewModel);
                var window = new MainWindow(_workspace.ViewModel, savedLayout) { Title = $"SciFile — {openTarget.Name}" };
                MainWindow = window;
                window.Show();
                await WaitForFirstFrameAsync(window);
                splash.Close();
                splash = null;
                await _workspace.ViewModel.CompleteStartupAsync();
                _workspace?.ViewModel.StartCheck();
            }
            catch (Exception ex)
            {
                if (splash is not null) CloseSplashBeforeWelcome(splash);
                if (_workspace is not null)
                {
                    try { await _workspace.DisposeAsync(); } catch { }
                    _workspace = null;
                }

                AppDialog.Show($"项目打开失败。\n{FailureText.Describe(ex)}", "SciFile 启动错误", MessageBoxButton.OK, MessageBoxImage.Error);
                var welcome = new Dialogs.WelcomeWindow(this);
                welcome.ShowDialog();
                if (!welcome.Started) Shutdown(0);
            }

            return;
        }
        catch (Exception ex)
        {
            AppDialog.Show(
                $"SciFile 启动失败：\n{FailureText.Describe(ex)}",
                "SciFile 启动错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    internal static string InstanceMutexName =>
        $@"Local\SciFile_SingleInstance_{WindowsIdentity.GetCurrent().User?.Value ?? "DefaultUser"}";

    private bool AcquireInstance()
    {
        if (_singleInstanceMutex is not null) return _isPrimaryInstance;
        _singleInstanceMutex = new Mutex(true, InstanceMutexName, out _isPrimaryInstance);
        return _isPrimaryInstance;
    }

    // 单实例检查通过后，清单读取与 WPF 初始化并行。错误仍交给原启动入口展示。
    private async Task<ProjectCatalog> ReadStartupCatalogAsync()
    {
        _appRoot = GraphPreferenceRoot;
        var catalog = new ProjectCatalog(_appRoot);
        await Task.Run(() => catalog.InitializeAsync()).ConfigureAwait(false);
        return catalog;
    }

    private Task? _shortcutLoad;
    internal static string GraphPreferenceRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SciFile");
    private Task LoadShortcutsAsync() => _shortcutLoad ??= Shortcuts.LoadAsync(_appRoot);

    // 核对取消或打开失败时，加载窗可能是最后一个窗口。仅在交接到欢迎页时暂停自动退出。
    private void CloseSplashBeforeWelcome(ProjectLoadingWindow splash)
    {
        var mode = ShutdownMode;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try { splash.Close(); }
        finally { ShutdownMode = mode; }
    }

    /// <summary>让主窗口先完成一次布局与绘制再关闭启动层，避免看到尚未绘制的空白窗口。</summary>
    private static async Task WaitForFirstFrameAsync(Window window)
    {
        await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
        await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
    }

    /// <summary>记住主题偏好，供下次启动在打开项目数据库之前先套用色板；写失败不影响当前主题。</summary>
    internal async Task RememberThemePreferenceAsync(string? preference)
    {
        if (_projects is null) return;
        try
        {
            await _projects.SetThemePreferenceAsync(preference);
        }
        catch
        {
            // 记忆值只是启动观感优化，写盘失败时下次按系统主题猜一次即可。
        }
    }

    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window window || !ReferenceEquals(e.OriginalSource, window)) return;
        if (window.ReadLocalValue(FrameworkElement.StyleProperty) == DependencyProperty.UnsetValue)
            window.SetResourceReference(FrameworkElement.StyleProperty, "App.Window");
        if (window is not SciFile.App.MainWindow && window.WindowStyle != WindowStyle.None) DialogPlacement.KeepInWorkArea(window);
    }

    /// <summary>
    /// Fluent 主题在部分环境中只替换了文本与窗口级画刷，按钮和表格表头仍落到浅色默认值，
    /// 于是深色窗口里出现「浅底浅字」。这里按系统明暗显式注入一套按钮与选中态画刷，
    /// 让对比度不再依赖主题字典的解析结果。
    /// </summary>
    private ResourceDictionary? _activePalette;

    private void ApplyThemePalette()
    {
        bool dark = _themePreference == "Dark" || (_themePreference == "System" && IsSystemDarkTheme());
        if (_activePalette is not null && IsDarkPaletteActive == dark)
        {
            RefreshNativeFramePalettes();
            return;
        }
        IsDarkPaletteActive = dark;
#pragma warning disable WPF0001 // 只在应用级启用 Fluent，避免窗口级默认样式覆盖 SciFile 控件。
        ThemeMode = dark ? System.Windows.ThemeMode.Dark : System.Windows.ThemeMode.Light;
#pragma warning restore WPF0001
        var dictionaries = Resources.MergedDictionaries;
        var palette = new ResourceDictionary
        {
            Source = new Uri(dark ? "pack://application:,,,/Themes/Palette.Dark.xaml" : "pack://application:,,,/Themes/Palette.Light.xaml", UriKind.Absolute)
        };
        if (_activePalette is not null) dictionaries[dictionaries.IndexOf(_activePalette)] = palette;
        else dictionaries.Add(palette);
        _activePalette = palette;

        // Fluent 切换时恢复字典优先级，保留 BAML 对未用样式的延迟创建。
        ResourceDictionary controls = dictionaries.First(d => d.Source?.OriginalString.EndsWith("ControlStyles.xaml", StringComparison.Ordinal) == true);
        if (dictionaries[^1] != controls)
        {
            dictionaries.Remove(controls);
            dictionaries.Add(controls);
        }
        RefreshNativeFramePalettes();
    }

    private void RefreshNativeFramePalettes()
    {
        foreach (var window in Windows.OfType<SciFile.App.MainWindow>())
            window.ApplyNativeFramePalette();
    }

    private static bool IsSystemDarkTheme()
    {
        try
        {
            object? value = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme",
                1);
            return value is int light && light == 0;
        }
        catch
        {
            return false;
        }
    }

    internal string LogDirectory => string.IsNullOrWhiteSpace(_appRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SciFile")
            : _appRoot;

    private CrashReport WriteCrashLog(string source, Exception ex) => CrashReport.Write(LogDirectory, source, ex);

    internal async Task FinishWindowAsync(MainWindow window)
    {
        if (MainWindow != window || _workspace is not { } workspace || window.DataContext != workspace.ViewModel) return;
        _workspace = null;
        try { await workspace.DisposeAsync(); }
        catch (Exception ex) { WriteCrashLog("Closing.WorkspaceDisposeFailed", ex); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        // Normal closes drain in FinishWindowAsync while the dispatcher is still alive.
        if (_workspace is { } remaining)
        {
            _workspace = null;
            _ = remaining.DisposeAsync();
        }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
