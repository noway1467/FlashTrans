using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using FlashTrans.Core;
using FlashTrans.Services;

namespace FlashTrans.Views;

/// <summary>设置窗口：左侧分类，右侧表单。全部代码构建，避免额外 XAML 解析开销。</summary>
public sealed partial class SettingsWindow : Window
{
    readonly AppHost _host;
    readonly ContentControl _pageHeaderHost = new() { Visibility = Visibility.Collapsed };
    readonly ContentControl _pageHost = new();
    readonly ScrollViewer _pageScroll = new();
    readonly StackPanel _navPanel = new();
    readonly List<(string Key, ToggleButton Btn, Func<UIElement> Build)> _pages = [];
    readonly Dictionary<string, double> _pageScrollOffsets = [];
    readonly TextBlock _footer = new();
    string? _selectedPageKey;
    Border _shell = null!;
    System.Windows.Shapes.Path _titleIcon = null!;
    bool _windowActive = true;

    static AppSettings S => SettingsService.Instance.Current;
    static TranslateEngine Engine => TranslateEngine.Instance;

    public SettingsWindow(AppHost host)
    {
        _host = host;

        Title = "闪译 · 设置";
        Width = 720;
        Height = 560;
        MinWidth = 620;
        MinHeight = 440;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        UseLayoutRounding = true;
        SetResourceReference(BackgroundProperty, "Bg");
        SetResourceReference(ForegroundProperty, "Text");
        FontSize = 13;

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            ResizeBorderThickness = new Thickness(6),
            UseAeroCaptionButtons = false,
        });
        ThemeService.AttachWindowChrome(this);

        AddNavGroup("核心",
            ("general", "通用", UiKit.IconSettings, BuildGeneralPage),
            ("sources", "翻译源", UiKit.IconSwap, BuildSourcesPage),
            ("languages", "语言", UiKit.IconGlobe, BuildLanguagesPage));
        AddNavGroup("截图与识别",
            ("capture", "截图与录制", UiKit.IconCapture, BuildCapturePage),
            ("ocr", "OCR 识别", UiKit.IconOcr, BuildOcrPage));
        AddNavGroup("扩展",
            ("quicklaunch", "快速启动", UiKit.IconBolt, BuildQuickLaunchPage),
            ("desktopshelf", "桌面收纳", UiKit.IconShelf, BuildDesktopShelfPage));
        AddNavGroup("系统",
            ("hotkeys", "快捷键", UiKit.IconKeyboard, BuildHotkeyPage),
            ("appearance", "外观与词典", UiKit.IconPalette, BuildAppearancePage),
            ("about", "关于", UiKit.IconInfo, BuildAboutPage));

        Content = BuildShell();
        SelectTab("general");
        UpdateFrameAccent(active: true);

        SourceInitialized += (_, _) => SyncDwmBorder();
        Activated += (_, _) => UpdateFrameAccent(active: true);
        Deactivated += (_, _) => UpdateFrameAccent(active: false);
        ThemeService.VisualChanged += OnThemeVisualChanged;
        PreviewKeyDown += (_, e) =>
        {
            // 录键框自行拒绝 Esc，不能在它收到事件前先把设置窗口关掉。
            if (e.Key == Key.Escape && Keyboard.FocusedElement is TextBox
                { Name: nameof(AppSettings.LongShotToggleHotkey) }) return;
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        };
        Closed += (_, _) =>
        {
            ThemeService.VisualChanged -= OnThemeVisualChanged;
            _pageHost.Content = null;
            Content = null;
            SettingsService.Instance.Touch();
        };
    }

    /// <summary>切换到指定分类（支持 "general" / "capture" / "capture:longshot" / "ocr" 等）。</summary>
    public void SelectTab(string key)
    {
        if (key.StartsWith("capture:", StringComparison.OrdinalIgnoreCase))
        {
            var sub = key["capture:".Length..];
            _captureSubTab = CaptureSubTabs.Any(t => t.Key == sub) ? sub : "general";
            key = "capture";
        }

        if (_selectedPageKey is not null)
            _pageScrollOffsets[_selectedPageKey] = _pageScroll.VerticalOffset;

        var page = _pages.FirstOrDefault(p => p.Key == key);
        if (page.Btn is null) page = _pages[0];

        foreach (var (_, btn, _) in _pages) btn.IsChecked = ReferenceEquals(btn, page.Btn);
        UpdatePageHeader(page.Key);
        _pageHost.Content = page.Build();
        _selectedPageKey = page.Key;

        // Render 之后新页面的 ScrollableHeight 才可靠。默认优先级会在布局前运行，
        // 把上一页的滚动范围带过来，正是切页仍停在半截的原因。
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            if (_selectedPageKey == page.Key)
                _pageScroll.ScrollToVerticalOffset(_pageScrollOffsets.GetValueOrDefault(page.Key));
        });
    }

    // ------------------------------------------------------------- 外壳

    UIElement BuildShell()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        grid.Children.Add(BuildTitleBar());

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(154) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _navPanel.Margin = new Thickness(9, 10, 9, 10);

        var nav = new Border
        {
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = new ScrollViewer
            {
                Content = _navPanel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            },
        };
        nav.SetResourceReference(Border.BackgroundProperty, "BgAlt");
        nav.SetResourceReference(Border.BorderBrushProperty, "Border");
        UiKit.SetGrid(nav, col: 0);
        body.Children.Add(nav);

        var rightPane = new Grid();
        rightPane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightPane.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        UiKit.SetGrid(_pageHeaderHost, row: 0);
        rightPane.Children.Add(_pageHeaderHost);

        _pageScroll.Content = _pageHost;
        _pageScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _pageScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        _pageScroll.Padding = new Thickness(18, 14, 16, 18);
        _pageScroll.SetResourceReference(StyleProperty, "PlainScrollViewer");
        UiKit.SetGrid(_pageScroll, row: 1);
        rightPane.Children.Add(_pageScroll);

        UiKit.SetGrid(rightPane, col: 1);
        body.Children.Add(rightPane);

        UiKit.SetGrid(body, row: 1);
        grid.Children.Add(body);
        grid.Children.Add(BuildFooter());

        // 用明显的高对比度 2px 外框区分于主窗口的 1px 细灰边，叠加在同色主窗口上也能一眼分辨边界。
        var shell = new Border
        {
            Name = "SettingsWindowShell",
            BorderThickness = new Thickness(2),
            SnapsToDevicePixels = true,
            Child = grid,
        };
        shell.SetResourceReference(Border.BorderBrushProperty, "SettingsBorderActive");
        _shell = shell;
        return shell;
    }

    UIElement BuildTitleBar()
    {
        var row = new Grid { Margin = new Thickness(12, 0, 6, 0), Height = 38 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _titleIcon = UiKit.Icon(UiKit.IconSettings, 13.5, thickness: 1.5);
        _titleIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Accent");
        var title = UiKit.Row(7, _titleIcon, UiKit.Text("设置", 13, "Text", FontWeights.SemiBold));
        title.VerticalAlignment = VerticalAlignment.Center;
        UiKit.SetGrid(title, col: 0);
        row.Children.Add(title);

        var tools = UiKit.Row(2,
            UiKit.IconButton(UiKit.IconClose, "关闭（Esc）", (_, _) => Close(), 12));
        tools.HorizontalAlignment = HorizontalAlignment.Right;
        UiKit.SetGrid(tools, col: 1);
        row.Children.Add(tools);

        var bar = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = row };
        bar.SetResourceReference(Border.BackgroundProperty, "BgAlt");
        bar.SetResourceReference(Border.BorderBrushProperty, "Border");
        bar.MouseLeftButtonDown += (_, _) => { try { DragMove(); } catch { /* 忽略 */ } };
        UiKit.SetGrid(bar, row: 0);
        return bar;
    }

    void UpdateFrameAccent(bool active)
    {
        _windowActive = active;
        var borderKey = active ? "SettingsBorderActive" : "SettingsBorderInactive";
        _shell.SetResourceReference(Border.BorderBrushProperty, borderKey);
        _titleIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, active ? "Accent" : "TextDim");
        SyncDwmBorder();
    }

    void OnThemeVisualChanged()
    {
        if (!IsLoaded) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(SyncDwmBorder); return; }
        SyncDwmBorder();
    }

    void SyncDwmBorder()
        => ThemeService.SyncWindowBorderColor(this, _windowActive ? "SettingsBorderActive" : "SettingsBorderInactive");

    UIElement BuildFooter()
    {
        _footer.FontSize = 11;
        _footer.VerticalAlignment = VerticalAlignment.Center;
        _footer.TextTrimming = TextTrimming.CharacterEllipsis;
        _footer.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        _footer.Text = "改动即时生效，自动保存到 settings.json";

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(_footer);

        var open = new Button { Content = "打开配置目录", FontSize = 11.5, Padding = new Thickness(10, 3, 10, 3) };
        open.SetResourceReference(StyleProperty, "GhostBtn");
        open.Click += (_, _) =>
        {
            try
            {
                System.IO.Directory.CreateDirectory(SettingsService.Instance.ConfigDir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    SettingsService.Instance.ConfigDir) { UseShellExecute = true });
            }
            catch (Exception ex) { Toast("打开失败：" + ex.Message); }
        };

        var done = new Button { Content = "完成", FontSize = 12, Padding = new Thickness(18, 4, 18, 4) };
        done.SetResourceReference(StyleProperty, "PrimaryBtn");
        done.Click += (_, _) => Close();

        var tools = UiKit.Row(8, open, done);
        tools.HorizontalAlignment = HorizontalAlignment.Right;
        UiKit.SetGrid(tools, col: 1);
        grid.Children.Add(tools);

        var bar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 7, 10, 7),
            Child = grid,
        };
        bar.SetResourceReference(Border.BackgroundProperty, "BgAlt");
        bar.SetResourceReference(Border.BorderBrushProperty, "Border");
        UiKit.SetGrid(bar, row: 2);
        return bar;
    }

    void AddNavGroup(string heading, params (string Key, string Label, Geometry Icon, Func<UIElement> Build)[] items)
    {
        var label = UiKit.Text(heading, 10.5, "TextFaint", FontWeights.SemiBold);
        label.Margin = new Thickness(9, _navPanel.Children.Count == 0 ? 0 : 12, 0, 4);
        _navPanel.Children.Add(label);
        foreach (var (key, text, icon, build) in items)
        {
            var btn = NavButton(key, text, icon);
            _pages.Add((key, btn, build));
            _navPanel.Children.Add(btn);
        }
    }

    ToggleButton NavButton(string key, string label, Geometry icon)
    {
        var glyph = UiKit.Icon(icon, 13.5);
        var btn = new ToggleButton
        {
            Name = "Nav_" + key,
            Tag = key,
            Content = UiKit.Row(8, glyph, UiKit.Text(label, 12.5)),
            Focusable = false,
        };
        System.Windows.Automation.AutomationProperties.SetName(btn, label);
        btn.SetResourceReference(StyleProperty, "NavItem");
        glyph.SetBinding(System.Windows.Shapes.Shape.StrokeProperty,
            new System.Windows.Data.Binding("Foreground") { Source = btn });
        if (btn.Content is StackPanel row && row.Children[1] is TextBlock tb)
            tb.SetBinding(TextBlock.ForegroundProperty,
                new System.Windows.Data.Binding("Foreground") { Source = btn });
        btn.PreviewMouseLeftButtonDown += (s, e) =>
        {
            e.Handled = true;
            var key = _pages.First(p => ReferenceEquals(p.Btn, s)).Key;
            SelectTab(key);
        };
        return btn;
    }

    void Toast(string message)
    {
        _footer.Text = message;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_footer.Text == message) _footer.Text = "改动即时生效，自动保存到 settings.json";
        };
        timer.Start();
    }

    static void Save() => SettingsService.Instance.Touch();
}
