using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using FlashTrans.Core;
using FlashTrans.Interop;
using FlashTrans.Services;

namespace FlashTrans.Views;

/// <summary>
/// M3 图片原位覆层翻译双视图（原图覆层 / 文本对照）。
/// 与纯文本 OCR 结果共用 OcrResultWindow，不增加截图工具条按钮，切换视图零重复请求。
/// </summary>
public sealed partial class OcrResultWindow
{
    public event Action<CapturedImage>? CopyOverlayImage;
    public event Action<CapturedImage>? SaveOverlayImage;
    public event Action<CapturedImage, RECT?>? PinOverlayImage;
    public event Action<string>? CopyTranslatedText;
    public event Action<CapturedImage, string>? OverlayTranslated;
    internal event Func<IReadOnlyList<ImageTextBlock>, string, string?, CancellationToken,
        Task<(IReadOnlyList<string>? Translations, string TargetLang, string ProviderName, string? Error)>>? RetranslateRequested;

    CapturedImage? _sourceImage;
    readonly RECT? _sourceRegion;
    double _imageDipWidth;
    double _imageDipHeight;
    BitmapSource? _originalBitmap;
    BitmapSource? _overlayBitmap;
    CapturedImage? _renderedImage;
    IReadOnlyList<ImageTextBlock> _recognizedBlocks = [];
    IReadOnlyList<TranslatedImageBlock> _translatedBlocks = [];
    OcrTranslateViewMode _viewMode = OcrTranslateViewMode.Overlay;

    Button _overlayTabBtn = null!;
    Button _textTabBtn = null!;
    StackPanel _zoomTools = null!;
    Button _zoomLabelBtn = null!;
    Button _compareBtn = null!;
    LangPicker _targetPicker = null!;
    ComboBox _providerCombo = null!;

    Grid _overlayViewport = null!;
    Image _overlayImage = null!;
    ScaleTransform _overlayScale = null!;
    TranslateTransform _overlayTranslate = null!;
    Border _overlayBanner = null!;
    TextBlock _overlayBannerText = null!;
    Button _overlayBannerAction = null!;
    Action? _bannerActionCallback;
    string? _unchangedAltLang;

    ScrollViewer _textCompareScroll = null!;
    StackPanel _textCompareList = null!;

    TextBlock _overlayStatus = null!;
    Button _copyTextBtn = null!;
    Button _saveImgBtn = null!;
    Button _pinImgBtn = null!;
    Button _copyImgBtn = null!;

    bool _showingOriginal;
    bool _originalLatched;
    bool _userTransformed;
    bool _dragging;
    Point _dragStart;
    double _dragOriginX;
    double _dragOriginY;
    bool _syncControls;
    string _activeTargetLang = "";
    CancellationTokenSource? _retranslateCts;

    internal bool IsOverlayMode => _isOverlayMode;
    internal OcrTranslateViewMode ActiveViewMode => _viewMode;
    internal bool IsShowingOriginal => _showingOriginal;
    internal double OverlayZoom => _overlayScale?.ScaleX ?? 1.0;
    internal CapturedImage? RenderedOverlayImage => _renderedImage;
    internal IReadOnlyList<TranslatedImageBlock> TranslatedBlocks => _translatedBlocks;
    internal string RecognizedSourceText => string.Join("\n\n", _recognizedBlocks.Select(b => b.SourceText));
    internal string FullTranslatedText => string.Join("\n\n", _translatedBlocks.Select(b => b.TranslatedText));
    internal string OverlayStatusText => _overlayStatus?.Text ?? "";
    internal string OverlayBannerText => _overlayBannerText?.Text ?? "";

    internal static OcrResultWindow CreateImageTranslate(CapturedImage sourceImage, RECT? region = null)
        => new(sourceImage, region);

    OcrResultWindow(CapturedImage sourceImage, RECT? region)
    {
        _isOverlayMode = true;
        _sourceImage = sourceImage;
        _sourceRegion = region;
        _originalBitmap = sourceImage.ToBitmap();
        _viewMode = SettingsService.Instance.Current.OcrTranslateView;

        Title = "图片翻译 · FlashTrans";
        MinWidth = 640;
        MinHeight = 260;
        var work = SystemParameters.WorkArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        _imageDipWidth = sourceImage.Width / Math.Max(1.0, dpi.DpiScaleX);
        _imageDipHeight = sourceImage.Height / Math.Max(1.0, dpi.DpiScaleY);
        var minHeight = _viewMode == OcrTranslateViewMode.Text ? 360.0 : 280.0;
        Width = Math.Clamp(_imageDipWidth + 84, 700, Math.Max(700, work.Width * 0.84));
        Height = Math.Clamp(_imageDipHeight + 172, minHeight, Math.Max(460, work.Height * 0.84));
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        SetResourceReference(BackgroundProperty, "Bg");
        SetResourceReference(ForegroundProperty, "Text");
        ThemeService.AttachDwmTitleBar(this);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = BuildOverlayHeader();
        var body = BuildOverlayBody();
        var footer = BuildOverlayFooter();
        UiKit.SetGrid(header, row: 0);
        UiKit.SetGrid(body, row: 1);
        UiKit.SetGrid(footer, row: 2);
        root.Children.Add(header);
        root.Children.Add(body);
        root.Children.Add(footer);
        Content = root;

        ApplyViewMode(_viewMode, persist: false);
        ShowOverlayRecognizing();

        PreviewKeyDown += OnOverlayKeyDown;
        PreviewKeyUp += OnOverlayKeyUp;
        Loaded += (_, _) => FitOverlayToViewport();
        DpiChanged += (_, e) =>
        {
            if (_sourceImage is null) return;
            _imageDipWidth = _sourceImage.Width / Math.Max(1.0, e.NewDpi.DpiScaleX);
            _imageDipHeight = _sourceImage.Height / Math.Max(1.0, e.NewDpi.DpiScaleY);
            _overlayImage.Width = _imageDipWidth;
            _overlayImage.Height = _imageDipHeight;
            if (!_userTransformed) FitOverlayToViewport();
        };
        SettingsService.Instance.Changed += OnOverlaySettingsChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            SettingsService.Instance.Changed -= OnOverlaySettingsChanged;
            _retranslateCts?.Cancel();
            _retranslateCts?.Dispose();
            _retranslateCts = null;
            _overlayImage.Source = null;
            _sourceImage = null;
            _originalBitmap = null;
            _overlayBitmap = null;
            _renderedImage = null;
            Content = null;
            MemoryTrimmer.RequestTrim();
        };
    }

    Border BuildOverlayHeader()
    {
        var switcherPanel = new StackPanel { Orientation = Orientation.Horizontal };
        _overlayTabBtn = CreateSegmentButton("原图覆层", () => SetViewMode(OcrTranslateViewMode.Overlay, persist: true));
        _textTabBtn = CreateSegmentButton("文本对照", () => SetViewMode(OcrTranslateViewMode.Text, persist: true));
        switcherPanel.Children.Add(_overlayTabBtn);
        switcherPanel.Children.Add(_textTabBtn);

        var switcher = new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(2),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = switcherPanel,
        };
        switcher.SetResourceReference(Border.BackgroundProperty, "BgInput");
        switcher.SetResourceReference(Border.BorderBrushProperty, "Border");

        _targetPicker = new LangPicker { MinWidth = 104 };
        _targetPicker.SelectedCode = SettingsService.Instance.Current.TargetLang;
        _targetPicker.SelectionChanged += code =>
        {
            if (_syncControls) return;
            _activeTargetLang = code;
            _ = RetranslateAsync();
        };
        var langHost = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _targetPicker,
            ToolTip = "切换目标语言（复用当前 OCR 结果，不重新识图）",
        };
        langHost.SetResourceReference(Border.BackgroundProperty, "BgInput");
        langHost.SetResourceReference(Border.BorderBrushProperty, "Border");

        _providerCombo = new ComboBox
        {
            MinWidth = 128,
            MaxWidth = 176,
            Height = 28,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "切换翻译源（复用当前 OCR 结果，不重新识图）",
        };
        PopulateProviders();
        _providerCombo.SelectionChanged += (_, _) =>
        {
            if (_syncControls) return;
            _ = RetranslateAsync();
        };

        var leftTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftTools.Children.Add(switcher);
        leftTools.Children.Add(langHost);
        leftTools.Children.Add(_providerCombo);

        _zoomTools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var zoomOut = CreateCompactToolButton("−", "缩小 (Ctrl+-)", () => ZoomBy(1.0 / 1.18));
        _zoomLabelBtn = CreateCompactToolButton("100%", "点击适应窗口 (Ctrl+0)", FitOverlayToViewport);
        _zoomLabelBtn.MinWidth = 48;
        var zoomIn = CreateCompactToolButton("+", "放大 (Ctrl+=)", () => ZoomBy(1.18));

        _compareBtn = new Button
        {
            Content = "按住看原图",
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(8, 0, 0, 0),
            FontSize = 11.5,
            ToolTip = "按住鼠标或空格键临时查看原图，松开恢复译图；按 O 键可锁定切换",
        };
        _compareBtn.SetResourceReference(StyleProperty, "OutlineBtn");
        _compareBtn.PreviewMouseLeftButtonDown += (_, _) =>
        {
            _originalLatched = false;
            SetShowingOriginal(true);
        };
        _compareBtn.PreviewMouseLeftButtonUp += (_, _) => SetShowingOriginal(false);
        _compareBtn.MouseLeave += (_, _) => { if (!_originalLatched) SetShowingOriginal(false); };
        _compareBtn.LostMouseCapture += (_, _) => { if (!_originalLatched) SetShowingOriginal(false); };

        _zoomTools.Children.Add(zoomOut);
        _zoomTools.Children.Add(_zoomLabelBtn);
        _zoomTools.Children.Add(zoomIn);
        _zoomTools.Children.Add(_compareBtn);

        var row = new Grid { Margin = new Thickness(14, 9, 14, 9) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        UiKit.SetGrid(leftTools, col: 0);
        UiKit.SetGrid(_zoomTools, col: 1);
        row.Children.Add(leftTools);
        row.Children.Add(_zoomTools);

        var border = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = row,
        };
        border.SetResourceReference(Border.BackgroundProperty, "BgAlt");
        border.SetResourceReference(Border.BorderBrushProperty, "Border");
        return border;
    }

    Grid BuildOverlayBody()
    {
        _overlayScale = new ScaleTransform(1, 1);
        _overlayTranslate = new TranslateTransform(0, 0);
        var group = new TransformGroup();
        group.Children.Add(_overlayScale);
        group.Children.Add(_overlayTranslate);

        _overlayImage = new Image
        {
            Source = _originalBitmap,
            Width = _imageDipWidth,
            Height = _imageDipHeight,
            Stretch = Stretch.Fill,
            SnapsToDevicePixels = true,
        };
        RenderOptions.SetBitmapScalingMode(_overlayImage, BitmapScalingMode.NearestNeighbor);

        // 放进 Canvas 里托管：Grid 会对超出视口宽高的子元素施加 LayoutClip（早于 RenderTransform），
        // 导致大图缩放后右侧/底部被裁切且无法居中；Canvas 按真实像素尺寸布局后再统一缩放平移。
        // 阴影必须放在独立底板兄弟元素上，绝不能加在 _overlayImage 祖先节点（否则 WPF 会强制降采样为 96 DPI 导致整图发糊）。
        var shadowPlate = new Border
        {
            CornerRadius = new CornerRadius(1),
            IsHitTestVisible = false,
            Effect = new DropShadowEffect
            {
                BlurRadius = 14,
                ShadowDepth = 3,
                Opacity = 0.22,
                Color = Colors.Black,
            },
        };
        shadowPlate.SetResourceReference(Border.BackgroundProperty, "BgCard");

        var imageFrame = new Border
        {
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
            Child = _overlayImage,
        };
        imageFrame.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");

        var frameHost = new Grid
        {
            RenderTransform = group,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
        };
        frameHost.Children.Add(shadowPlate);
        frameHost.Children.Add(imageFrame);

        var imageCanvas = new Canvas
        {
            Background = Brushes.Transparent,
        };
        imageCanvas.Children.Add(frameHost);

        _overlayBannerText = UiKit.Text("正在本机识别文字…（不上传截图）", 12, "Text");
        _overlayBannerText.VerticalAlignment = VerticalAlignment.Center;
        _overlayBannerAction = new Button
        {
            Height = 24,
            Padding = new Thickness(9, 0, 9, 0),
            Margin = new Thickness(10, 0, 0, 0),
            FontSize = 11.5,
            Cursor = Cursors.Hand,
            Visibility = Visibility.Collapsed,
        };
        _overlayBannerAction.SetResourceReference(StyleProperty, "OutlineBtn");
        _overlayBannerAction.Click += (_, _) => _bannerActionCallback?.Invoke();

        var bannerRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        bannerRow.Children.Add(_overlayBannerText);
        bannerRow.Children.Add(_overlayBannerAction);

        _overlayBanner = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(14),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Child = bannerRow,
        };
        _overlayBanner.SetResourceReference(Border.BackgroundProperty, "BgCard");
        _overlayBanner.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");

        _overlayViewport = new Grid
        {
            ClipToBounds = true,
            Cursor = Cursors.Hand,
        };
        _overlayViewport.SetResourceReference(Panel.BackgroundProperty, "BgAlt");
        _overlayViewport.Children.Add(imageCanvas);
        _overlayViewport.Children.Add(_overlayBanner);
        _overlayViewport.SizeChanged += (_, _) => { if (!_userTransformed) FitOverlayToViewport(); };

        _overlayViewport.PreviewMouseWheel += OnViewportMouseWheel;
        _overlayViewport.MouseLeftButtonDown += OnViewportMouseDown;
        _overlayViewport.MouseMove += OnViewportMouseMove;
        _overlayViewport.MouseLeftButtonUp += OnViewportMouseUp;
        _overlayViewport.LostMouseCapture += (_, _) => StopDragging();

        _textCompareList = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
        _textCompareScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _textCompareList,
            Visibility = Visibility.Collapsed,
        };
        _textCompareScroll.SetResourceReference(Control.BackgroundProperty, "Bg");

        var body = new Grid();
        body.Children.Add(_overlayViewport);
        body.Children.Add(_textCompareScroll);
        return body;
    }

    Border BuildOverlayFooter()
    {
        _overlayStatus = UiKit.Text("正在识别文字…", 11.5, "TextDim");
        _overlayStatus.TextTrimming = TextTrimming.CharacterEllipsis;
        _overlayStatus.VerticalAlignment = VerticalAlignment.Center;

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var settingsBtn = Btn("设置", "GhostBtn", () => OpenSettings?.Invoke());
        settingsBtn.MinWidth = 54;
        settingsBtn.Margin = new Thickness(0, 0, 8, 0);

        _copyTextBtn = Btn("复制译文", "GhostBtn", FireCopyTranslatedText);
        _copyTextBtn.MinWidth = 78;
        _saveImgBtn = Btn("保存图片", "OutlineBtn", FireSaveOverlayImage);
        _saveImgBtn.MinWidth = 82;
        _pinImgBtn = Btn("钉到屏幕", "OutlineBtn", FirePinOverlayImage);
        _pinImgBtn.MinWidth = 82;
        _copyImgBtn = Btn("复制译图", "PrimaryBtn", FireCopyOverlayImage);
        _copyImgBtn.MinWidth = 88;

        actions.Children.Add(_copyTextBtn);
        actions.Children.Add(_saveImgBtn);
        actions.Children.Add(_pinImgBtn);
        actions.Children.Add(_copyImgBtn);

        var row = new Grid { Margin = new Thickness(14, 10, 14, 11) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        UiKit.SetGrid(settingsBtn, col: 0);
        UiKit.SetGrid(_overlayStatus, col: 1);
        UiKit.SetGrid(actions, col: 2);
        row.Children.Add(settingsBtn);
        row.Children.Add(_overlayStatus);
        row.Children.Add(actions);

        var border = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = row,
        };
        border.SetResourceReference(Border.BackgroundProperty, "Bg");
        border.SetResourceReference(Border.BorderBrushProperty, "Border");
        return border;
    }

    Button CreateSegmentButton(string label, Action onClick)
    {
        var btn = new Button
        {
            Content = label,
            Height = 26,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 12,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
        };
        btn.SetResourceReference(StyleProperty, "GhostBtn");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    Button CreateCompactToolButton(string label, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Content = label,
            MinWidth = 28,
            Height = 28,
            Padding = new Thickness(6, 0, 6, 0),
            Margin = new Thickness(2, 0, 0, 0),
            FontSize = 12,
            ToolTip = tooltip,
        };
        btn.SetResourceReference(StyleProperty, "GhostBtn");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    void PopulateProviders()
    {
        _syncControls = true;
        try
        {
            var settings = SettingsService.Instance.Current;
            var preferredId = SelectedOverlayProvider?.Id ?? settings.PrimaryProviderId;
            var sources = settings.EnabledProviders.Select(p => p.Clone()).ToArray();
            _providerCombo.Items.Clear();
            foreach (var src in sources)
                _providerCombo.Items.Add(new ComboBoxItem { Content = src.DisplayName, Tag = src });
            var index = Array.FindIndex(sources, p => p.Id == preferredId);
            if (index < 0) index = Array.FindIndex(sources, p => p.Id == settings.PrimaryProviderId);
            _providerCombo.SelectedIndex = sources.Length == 0 ? -1 : Math.Max(0, index);
        }
        finally { _syncControls = false; }
    }

    ProviderConfig? SelectedOverlayProvider => (_providerCombo.SelectedItem as ComboBoxItem)?.Tag as ProviderConfig;

    internal void SetViewMode(OcrTranslateViewMode mode, bool persist = true)
    {
        if (!_isOverlayMode) return;
        ApplyViewMode(mode, persist);
    }

    void ApplyViewMode(OcrTranslateViewMode mode, bool persist)
    {
        _viewMode = mode;
        var isOverlay = mode == OcrTranslateViewMode.Overlay;
        _overlayViewport.Visibility = isOverlay ? Visibility.Visible : Visibility.Collapsed;
        _textCompareScroll.Visibility = isOverlay ? Visibility.Collapsed : Visibility.Visible;
        _zoomTools.Visibility = isOverlay ? Visibility.Visible : Visibility.Collapsed;

        StyleSegment(_overlayTabBtn, isOverlay);
        StyleSegment(_textTabBtn, !isOverlay);

        if (persist)
        {
            var s = SettingsService.Instance.Current;
            if (s.OcrTranslateView != mode)
            {
                s.OcrTranslateView = mode;
                SettingsService.Instance.Save();
            }
        }
    }

    static void StyleSegment(Button button, bool active)
    {
        if (active)
        {
            button.SetResourceReference(StyleProperty, "PrimaryBtn");
            button.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            button.SetResourceReference(StyleProperty, "GhostBtn");
            button.FontWeight = FontWeights.Normal;
        }
    }

    internal void ShowOverlayRecognizing()
    {
        if (!_isOverlayMode || _closed) return;
        _loading = true;
        SetBanner("正在本机识别文字…（不上传截图）");
        SetOverlayStatus("正在本机识别文字…");
        UpdateOverlayActions();
    }

    internal bool SetRecognizedBlocks(IReadOnlyList<ImageTextBlock> blocks)
    {
        if (!_isOverlayMode || _closed) return false;
        _recognizedBlocks = blocks;
        _unchangedAltLang = null;
        SetBanner($"已识别 {blocks.Count} 段文字，正在翻译…");
        SetOverlayStatus($"已识别 {blocks.Count} 段，正在翻译…");
        RenderTextCompareCards(blocks.Select(b => new TranslatedImageBlock(b.SourceText, "正在翻译…", b.Bounds, b.LineHeight, b.LineCount)).ToArray());
        return true;
    }

    internal bool SetOverlayTranslation(
        IReadOnlyList<TranslatedImageBlock> blocks,
        string targetLang,
        string providerName,
        long elapsedMs = 0)
    {
        if (!_isOverlayMode || _closed || _sourceImage is null) return false;
        _loading = false;
        _translatedBlocks = blocks;
        _activeTargetLang = targetLang;
        _syncControls = true;
        try { if (!string.IsNullOrWhiteSpace(targetLang)) _targetPicker.SelectedCode = targetLang; }
        finally { _syncControls = false; }

        _renderedImage = ImageOverlayTranslator.RenderOverlay(_sourceImage, blocks);
        _overlayBitmap = _renderedImage.ToBitmap();
        _showingOriginal = false;
        _originalLatched = false;
        _overlayImage.Source = _overlayBitmap;
        _compareBtn.Content = "按住看原图";

        var allUnchanged = blocks.Count > 0 && blocks.All(b =>
            ImageOverlayTranslator.IsEffectivelyUnchanged(b.SourceText, b.TranslatedText));
        _unchangedAltLang = allUnchanged ? (LangDetect.IsChinese(targetLang) ? "en" : "zh-CN") : null;
        RestoreIdleBanner();

        RenderTextCompareCards(blocks);
        var timing = elapsedMs > 0 ? $" · {elapsedMs}ms" : "";
        var srcName = string.IsNullOrWhiteSpace(providerName) ? "" : $" · {providerName}";
        var unchangedNote = allUnchanged ? " · 译文与原文一致" : "";
        SetOverlayStatus($"共 {blocks.Count} 段 · {Languages.NameOf(targetLang)}{srcName}{timing}{unchangedNote}");
        UpdateOverlayActions();
        if (_renderedImage is not null)
            OverlayTranslated?.Invoke(_renderedImage, FullTranslatedText);
        return true;
    }

    internal void SetOverlayError(string message)
    {
        if (!_isOverlayMode || _closed) return;
        _loading = false;
        _unchangedAltLang = null;
        SetBanner(message);
        SetOverlayStatus(message);
        if (_recognizedBlocks.Count > 0 && _translatedBlocks.Count == 0)
            RenderTextCompareCards(_recognizedBlocks.Select(b => new TranslatedImageBlock(b.SourceText, "（翻译失败，可切换翻译源或目标语言重试）", b.Bounds, b.LineHeight, b.LineCount)).ToArray());
        else if (_recognizedBlocks.Count == 0)
        {
            _textCompareList.Children.Clear();
            var empty = UiKit.Text(message, 13, "TextDim", wrap: true);
            empty.Margin = new Thickness(4, 24, 4, 0);
            _textCompareList.Children.Add(empty);
        }
        UpdateOverlayActions();
    }

    internal void SetOverlayStatus(string message)
    {
        if (_overlayStatus is null) return;
        _overlayStatus.Text = message;
        _overlayStatus.ToolTip = message;
    }

    void RestoreIdleBanner()
    {
        if (_unchangedAltLang is { } altLang)
        {
            SetBanner("译文与原文基本一致，可能是路径/专有名词或已是目标语言",
                $"改译为{Languages.NameOf(altLang)}",
                () => SwitchTargetAndRetranslate(altLang));
        }
        else
        {
            SetBanner(null);
        }
    }

    void SwitchTargetAndRetranslate(string targetLang)
    {
        _activeTargetLang = targetLang;
        _syncControls = true;
        try { _targetPicker.SelectedCode = targetLang; }
        finally { _syncControls = false; }
        _ = RetranslateAsync();
    }

    void SetBanner(string? message, string? actionLabel = null, Action? onAction = null)
    {
        var wasVisible = _overlayBanner.Visibility == Visibility.Visible;
        if (string.IsNullOrWhiteSpace(message))
        {
            _overlayBanner.Visibility = Visibility.Collapsed;
            _overlayBanner.IsHitTestVisible = false;
            _overlayBannerText.Text = "";
            _overlayBannerAction.Visibility = Visibility.Collapsed;
            _bannerActionCallback = null;
        }
        else
        {
            _overlayBannerText.Text = message;
            _overlayBanner.Visibility = Visibility.Visible;
            var hasAction = !string.IsNullOrWhiteSpace(actionLabel) && onAction is not null;
            _overlayBannerAction.Content = actionLabel ?? "";
            _overlayBannerAction.Visibility = hasAction ? Visibility.Visible : Visibility.Collapsed;
            _bannerActionCallback = hasAction ? onAction : null;
            _overlayBanner.IsHitTestVisible = hasAction;
        }
        if (!_userTransformed && wasVisible != (_overlayBanner.Visibility == Visibility.Visible))
            FitOverlayToViewport();
    }

    void UpdateOverlayActions()
    {
        var hasOverlay = !_loading && _renderedImage is not null;
        var hasText = !_loading && _translatedBlocks.Count > 0;
        _copyImgBtn.IsEnabled = hasOverlay;
        _saveImgBtn.IsEnabled = hasOverlay;
        _pinImgBtn.IsEnabled = hasOverlay;
        _copyTextBtn.IsEnabled = hasText;
        _compareBtn.IsEnabled = hasOverlay;
    }

    void RenderTextCompareCards(IReadOnlyList<TranslatedImageBlock> blocks)
    {
        _textCompareList.Children.Clear();
        if (blocks.Count == 0)
        {
            _textCompareList.Children.Add(UiKit.Text("暂无可显示的文本段落", 12.5, "TextDim"));
            return;
        }

        if (_unchangedAltLang is { } altLang)
        {
            var hintRow = new DockPanel();
            var switchBtn = new Button
            {
                Content = $"改译为{Languages.NameOf(altLang)}",
                Height = 26,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 11.5,
                Cursor = Cursors.Hand,
            };
            switchBtn.SetResourceReference(StyleProperty, "OutlineBtn");
            switchBtn.Click += (_, _) => SwitchTargetAndRetranslate(altLang);
            DockPanel.SetDock(switchBtn, Dock.Right);
            hintRow.Children.Add(switchBtn);
            var hintText = UiKit.Text("译文与原文基本一致，可能是路径/专有名词或已是当前目标语言", 12, "TextDim", wrap: true);
            hintText.VerticalAlignment = VerticalAlignment.Center;
            hintText.Margin = new Thickness(0, 0, 10, 0);
            hintRow.Children.Add(hintText);

            var hintCard = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 10),
                Child = hintRow,
            };
            hintCard.SetResourceReference(Border.BackgroundProperty, "BgAlt");
            hintCard.SetResourceReference(Border.BorderBrushProperty, "Border");
            _textCompareList.Children.Add(hintCard);
        }

        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            var stack = new StackPanel();

            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var copyOne = new Button
            {
                Content = "复制译文",
                FontSize = 11,
                Padding = new Thickness(7, 2, 7, 2),
                Cursor = Cursors.Hand,
            };
            copyOne.SetResourceReference(StyleProperty, "GhostBtn");
            var targetText = block.TranslatedText;
            copyOne.Click += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(targetText)) return;
                CopyTranslatedText?.Invoke(targetText);
                SetOverlayStatus($"已复制第 {i + 1} 段译文");
            };
            DockPanel.SetDock(copyOne, Dock.Right);
            top.Children.Add(copyOne);
            top.Children.Add(UiKit.Text($"段落 {i + 1}", 11, "TextFaint", FontWeights.SemiBold));
            stack.Children.Add(top);

            stack.Children.Add(CreateSelectableBlock(block.SourceText, 12.5, "TextDim"));

            var divider = new Border
            {
                Height = 1,
                Margin = new Thickness(0, 7, 0, 7),
            };
            divider.SetResourceReference(Border.BackgroundProperty, "Border");
            stack.Children.Add(divider);

            stack.Children.Add(CreateSelectableBlock(block.TranslatedText, 14, "Text"));

            var card = new Border
            {
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 10, 14, 12),
                Margin = new Thickness(0, 0, 0, 10),
                Child = stack,
            };
            card.SetResourceReference(Border.BackgroundProperty, "BgCard");
            card.SetResourceReference(Border.BorderBrushProperty, "Border");
            _textCompareList.Children.Add(card);
        }
    }

    static TextBox CreateSelectableBlock(string text, double fontSize, string foregroundKey)
    {
        var box = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            FontSize = fontSize,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsUndoEnabled = false,
        };
        box.SetResourceReference(Control.ForegroundProperty, foregroundKey);
        return box;
    }

    internal void SetShowingOriginal(bool showOriginal)
    {
        if (!_isOverlayMode || _overlayBitmap is null || _originalBitmap is null) return;
        _showingOriginal = showOriginal;
        _overlayImage.Source = showOriginal ? _originalBitmap : _overlayBitmap;
        _compareBtn.Content = _originalLatched ? "恢复译图 (O)" : showOriginal ? "原图对照中" : "按住看原图";
        if (showOriginal) SetBanner(_originalLatched ? "原图对照中（按 O 或点击恢复译图）" : "原图对照中（松开恢复译图）");
        else if (!_loading) RestoreIdleBanner();
    }

    internal void FitOverlayToViewport()
    {
        if (!_isOverlayMode || _sourceImage is null) return;
        var vpW = _overlayViewport.ActualWidth;
        var vpH = _overlayViewport.ActualHeight;
        if (vpW <= 10 || vpH <= 10) return;

        _userTransformed = false;
        // 底部操作提示条可见时为其预留空间，避免遮挡小尺寸截图。
        var bannerReserve = _overlayBanner.Visibility == Visibility.Visible ? 48.0 : 0.0;
        var usableH = Math.Max(40.0, vpH - bannerReserve);
        var scale = Math.Min(1.0, Math.Min((vpW - 32) / _imageDipWidth, (usableH - 28) / _imageDipHeight));
        scale = Math.Clamp(scale, 0.2, 4.0);
        ApplyTransform(scale,
            (vpW - _imageDipWidth * scale) * 0.5,
            (usableH - _imageDipHeight * scale) * 0.5);
    }

    internal void ZoomBy(double factor, Point? anchor = null)
    {
        if (!_isOverlayMode || _sourceImage is null) return;
        _userTransformed = true;
        var oldScale = _overlayScale.ScaleX;
        var newScale = Math.Clamp(oldScale * factor, 0.2, 4.0);
        var center = anchor ?? new Point(_overlayViewport.ActualWidth * 0.5, _overlayViewport.ActualHeight * 0.5);
        var imgX = (center.X - _overlayTranslate.X) / Math.Max(0.01, oldScale);
        var imgY = (center.Y - _overlayTranslate.Y) / Math.Max(0.01, oldScale);
        ApplyTransform(newScale, center.X - imgX * newScale, center.Y - imgY * newScale);
    }

    void ApplyTransform(double scale, double tx, double ty)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var sx = Math.Max(1.0, dpi.DpiScaleX);
        var sy = Math.Max(1.0, dpi.DpiScaleY);
        _overlayScale.ScaleX = _overlayScale.ScaleY = scale;
        _overlayTranslate.X = Math.Round(tx * sx) / sx;
        _overlayTranslate.Y = Math.Round(ty * sy) / sy;
        _zoomLabelBtn.Content = $"{Math.Round(scale * 100):F0}%";
        RenderOptions.SetBitmapScalingMode(_overlayImage,
            Math.Abs(scale - 1.0) < 0.005 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
    }

    void OnViewportMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var factor = e.Delta > 0 ? 1.15 : 1.0 / 1.15;
        ZoomBy(factor, e.GetPosition(_overlayViewport));
        e.Handled = true;
    }

    void OnViewportMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (_overlayBanner.IsHitTestVisible && _overlayBanner.IsMouseOver) return;
        _dragging = true;
        _dragStart = e.GetPosition(_overlayViewport);
        _dragOriginX = _overlayTranslate.X;
        _dragOriginY = _overlayTranslate.Y;
        _overlayViewport.Cursor = Cursors.SizeAll;
        _overlayViewport.CaptureMouse();
        e.Handled = true;
    }

    void OnViewportMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        _userTransformed = true;
        var current = e.GetPosition(_overlayViewport);
        _overlayTranslate.X = _dragOriginX + (current.X - _dragStart.X);
        _overlayTranslate.Y = _dragOriginY + (current.Y - _dragStart.Y);
    }

    void OnViewportMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        StopDragging();
        e.Handled = true;
    }

    void StopDragging()
    {
        if (!_dragging) return;
        _dragging = false;
        _overlayViewport.Cursor = Cursors.Hand;
        if (_overlayViewport.IsMouseCaptured) _overlayViewport.ReleaseMouseCapture();
    }

    void OnOverlayKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                Close();
                break;
            case Key.Space when _viewMode == OcrTranslateViewMode.Overlay && !e.IsRepeat && Keyboard.FocusedElement is not TextBox:
                e.Handled = true;
                _originalLatched = false;
                SetShowingOriginal(true);
                break;
            case Key.O when _viewMode == OcrTranslateViewMode.Overlay && !ctrl && Keyboard.FocusedElement is not TextBox:
                e.Handled = true;
                _originalLatched = !_originalLatched;
                SetShowingOriginal(_originalLatched);
                break;
            case Key.D0 or Key.NumPad0 when ctrl && _viewMode == OcrTranslateViewMode.Overlay:
                e.Handled = true;
                FitOverlayToViewport();
                break;
            case Key.OemPlus or Key.Add when ctrl && _viewMode == OcrTranslateViewMode.Overlay:
                e.Handled = true;
                ZoomBy(1.18);
                break;
            case Key.OemMinus or Key.Subtract when ctrl && _viewMode == OcrTranslateViewMode.Overlay:
                e.Handled = true;
                ZoomBy(1.0 / 1.18);
                break;
            case Key.S when ctrl:
                e.Handled = true;
                FireSaveOverlayImage();
                break;
            case Key.C when ctrl:
                if (_viewMode == OcrTranslateViewMode.Overlay)
                {
                    e.Handled = true;
                    FireCopyOverlayImage();
                }
                else if (Keyboard.FocusedElement is not TextBox { SelectionLength: > 0 })
                {
                    e.Handled = true;
                    FireCopyTranslatedText();
                }
                break;
        }
    }

    void OnOverlayKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && _viewMode == OcrTranslateViewMode.Overlay && !_originalLatched && _showingOriginal)
        {
            e.Handled = true;
            SetShowingOriginal(false);
        }
    }

    internal Task RetranslateAsync() => RetranslateAsync(useAutoResolve: false);

    internal async Task RetranslateAsync(bool useAutoResolve)
    {
        if (!_isOverlayMode || _closed || _recognizedBlocks.Count == 0 || RetranslateRequested is null) return;
        var providerId = SelectedOverlayProvider?.Id ?? SettingsService.Instance.Current.PrimaryProviderId;
        var targetOverride = useAutoResolve ? null
            : (string.IsNullOrWhiteSpace(_activeTargetLang) ? _targetPicker.SelectedCode : _activeTargetLang);

        _retranslateCts?.Cancel();
        _retranslateCts?.Dispose();
        var cts = new CancellationTokenSource();
        _retranslateCts = cts;
        var ct = cts.Token;

        _loading = true;
        SetBanner(targetOverride is null
            ? $"已识别 {_recognizedBlocks.Count} 段文字，正在翻译…"
            : $"正在切换为 {Languages.NameOf(targetOverride)} 翻译…");
        SetOverlayStatus($"正在翻译 {_recognizedBlocks.Count} 段…");
        UpdateOverlayActions();

        var sw = Stopwatch.StartNew();
        try
        {
            var (translations, targetLang, providerName, error) =
                await RetranslateRequested(_recognizedBlocks, providerId, targetOverride, ct);
            if (ct.IsCancellationRequested || _closed) return;
            if (translations is null || error is not null)
            {
                SetOverlayError("翻译失败：" + (error ?? "未知错误"));
                return;
            }
            var translated = _recognizedBlocks
                .Select((b, i) => new TranslatedImageBlock(b.SourceText, i < translations.Count ? translations[i] : "", b.Bounds, b.LineHeight, b.LineCount))
                .ToArray();
            SetOverlayTranslation(translated, targetLang, providerName, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_closed) SetOverlayError("翻译失败：" + ex.Message);
        }
    }

    void OnOverlaySettingsChanged(AppSettings _)
    {
        if (_closed) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => OnOverlaySettingsChanged(_)); return; }
        PopulateProviders();
    }

    void FireCopyOverlayImage()
    {
        if (_renderedImage is null) return;
        SetOverlayStatus($"已复制覆层译图（{_renderedImage.Width}×{_renderedImage.Height}）");
        CopyOverlayImage?.Invoke(_renderedImage);
    }

    void FireSaveOverlayImage()
    {
        if (_renderedImage is null) return;
        SaveOverlayImage?.Invoke(_renderedImage);
    }

    void FirePinOverlayImage()
    {
        if (_renderedImage is null) return;
        SetOverlayStatus("已将覆层译图钉到屏幕");
        PinOverlayImage?.Invoke(_renderedImage, _sourceRegion);
    }

    void FireCopyTranslatedText()
    {
        var text = FullTranslatedText;
        if (string.IsNullOrWhiteSpace(text)) return;
        SetOverlayStatus($"已复制纯文本译文（{text.Length} 字）");
        CopyTranslatedText?.Invoke(text);
    }
}
