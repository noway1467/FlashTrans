using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using FlashTrans.Core;
using FlashTrans.Interop;
using FlashTrans.Services;

namespace FlashTrans.Views;

/// <summary>
/// 输入框原位翻译（边写边译）悬浮预览条：
/// 紧贴光标/输入框附近展示译文，支持快捷切换目标语言与翻译源；
/// Enter 确认替换原输入内容并无损还原剪贴板，Esc 或失焦取消，不改动原文。
/// </summary>
public sealed class InputTranslateBar : Window
{
    readonly Border _shell;
    readonly TextBlock _langLabel;
    readonly TextBlock _providerLabel;
    readonly TextBlock _metaLabel;
    readonly TextBlock _sourcePreview;
    readonly TextBlock _resultText;
    readonly Button _retryBtn;
    readonly Button _copyBtn;
    readonly Button _confirmBtn;

    readonly string _sourceText;
    readonly bool _selectedAll;
    readonly POINT _anchorScreenPt;
    readonly Func<string, string, string?, CancellationToken, Task<(TranslateResult Result, string TargetLang)>> _translator;
    readonly Action<string>? _onConfirm;
    readonly Action? _onCancel;

    string _targetLangOverride;
    string _providerId;
    string? _translatedText;
    bool _menuOpen;
    bool _resolved;
    CancellationTokenSource? _cts;

    static AppSettings S => SettingsService.Instance.Current;

    internal string? CurrentTranslation => _translatedText;
    internal string CurrentProviderId => _providerId;
    internal string CurrentTargetLangOverride => _targetLangOverride;

    public InputTranslateBar(
        string sourceText,
        bool selectedAll,
        POINT anchorScreenPt,
        Action<string>? onConfirm = null,
        Action? onCancel = null,
        Func<string, string, string?, CancellationToken, Task<(TranslateResult Result, string TargetLang)>>? translator = null)
    {
        _sourceText = sourceText;
        _selectedAll = selectedAll;
        _anchorScreenPt = anchorScreenPt;
        _onConfirm = onConfirm;
        _onCancel = onCancel;
        _translator = translator ?? ((pid, text, target, ct) =>
            TranslateEngine.Instance.TranslateForInputAsync(pid, text, target, ct));

        _targetLangOverride = S.InputTranslateTargetLang ?? "";
        _providerId = ResolveInitialProviderId();

        Title = "原位翻译";
        Width = 430;
        MinWidth = 340;
        MaxWidth = 540;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        SetResourceReference(BackgroundProperty, "Bg");
        SetResourceReference(ForegroundProperty, "Text");

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            ResizeBorderThickness = new Thickness(0),
            UseAeroCaptionButtons = false,
        });
        ThemeService.AttachWindowChrome(this, smallRadius: true);

        // ---- 顶栏：目标语言 + 翻译源 + 耗时 + 关闭 ----
        _langLabel = UiKit.Text("", 12, "Text", FontWeights.Medium);
        var langBtn = MakeChipButton("InputLangPicker", UiKit.IconGlobe, _langLabel, "切换目标语言", OpenLangMenu);

        _providerLabel = UiKit.Text("", 12, "TextDim");
        var providerBtn = MakeChipButton("InputProviderPicker", UiKit.IconSwap, _providerLabel, "切换翻译源（Tab）", OpenProviderMenu);

        _metaLabel = UiKit.Text("", 11, "TextFaint");
        _metaLabel.Margin = new Thickness(0, 0, 6, 0);
        var closeBtn = UiKit.IconButton(UiKit.IconClose, "取消（Esc）", (_, _) => CancelAndClose(), 11);
        closeBtn.Width = 24;
        closeBtn.Height = 24;

        var headerGrid = new Grid { Height = 34, Margin = new Thickness(10, 0, 6, 0) };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftControls = UiKit.Row(4, langBtn, providerBtn);
        UiKit.SetGrid(leftControls, col: 0);
        headerGrid.Children.Add(leftControls);

        var rightControls = UiKit.Row(2, _metaLabel, closeBtn);
        rightControls.HorizontalAlignment = HorizontalAlignment.Right;
        UiKit.SetGrid(rightControls, col: 2);
        headerGrid.Children.Add(rightControls);

        var header = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = headerGrid };
        header.SetResourceReference(Border.BackgroundProperty, "BgAlt");
        header.SetResourceReference(Border.BorderBrushProperty, "Border");
        header.MouseLeftButtonDown += (_, _) => { try { DragMove(); } catch { /* 忽略 */ } };

        // ---- 内容区：单行原文摘要 + 可滚译文 ----
        var bodyStack = new StackPanel { Margin = new Thickness(13, 10, 13, 11) };

        var singleLineSource = CompactSingleLine(_sourceText);
        var prefix = _selectedAll ? "全文：" : "选中：";
        _sourcePreview = UiKit.Text(prefix + singleLineSource, 11.5, "TextFaint");
        _sourcePreview.TextTrimming = TextTrimming.CharacterEllipsis;
        _sourcePreview.Margin = new Thickness(0, 0, 0, 7);
        bodyStack.Children.Add(_sourcePreview);

        _resultText = new TextBlock
        {
            Name = "InputTranslateResult",
            Text = "正在翻译…",
            FontSize = Math.Clamp(S.FontSize, 13, 18),
            LineHeight = Math.Clamp(S.FontSize, 13, 18) * 1.55,
            TextWrapping = TextWrapping.Wrap,
        };
        _resultText.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");

        var scroll = new ScrollViewer
        {
            MaxHeight = 200,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _resultText,
        };
        scroll.SetResourceReference(StyleProperty, "PlainScrollViewer");
        bodyStack.Children.Add(scroll);

        // ---- 底栏：按键提示 + 重试/复制/替换 ----
        var footerGrid = new Grid();
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var hint = UiKit.Text("Enter 替换原文 · Tab 换源 · Esc 取消", 11, "TextFaint");
        hint.TextTrimming = TextTrimming.CharacterEllipsis;
        UiKit.SetGrid(hint, col: 0);
        footerGrid.Children.Add(hint);

        _retryBtn = new Button
        {
            Name = "InputTranslateRetry",
            Content = "重试",
            FontSize = 11.5,
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            Visibility = Visibility.Collapsed,
        };
        _retryBtn.SetResourceReference(StyleProperty, "OutlineBtn");
        _retryBtn.Click += (_, _) => _ = RunTranslateAsync();

        _copyBtn = new Button
        {
            Name = "InputTranslateCopy",
            Content = "复制",
            FontSize = 11.5,
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            IsEnabled = false,
        };
        _copyBtn.SetResourceReference(StyleProperty, "GhostBtn");
        _copyBtn.Click += (_, _) =>
        {
            if (string.IsNullOrEmpty(_translatedText)) return;
            SelectionReader.SetText(_translatedText);
            CancelAndClose();
        };

        _confirmBtn = new Button
        {
            Name = "InputTranslateConfirm",
            Content = "替换",
            FontSize = 12,
            Height = 26,
            Padding = new Thickness(14, 0, 14, 0),
            IsEnabled = false,
        };
        _confirmBtn.SetResourceReference(StyleProperty, "PrimaryBtn");
        _confirmBtn.Click += (_, _) => ConfirmAndClose();

        var actions = UiKit.Row(6, _retryBtn, _copyBtn, _confirmBtn);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        UiKit.SetGrid(actions, col: 1);
        footerGrid.Children.Add(actions);

        var footer = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 7, 10, 7),
            Child = footerGrid,
        };
        footer.SetResourceReference(Border.BackgroundProperty, "BgAlt");
        footer.SetResourceReference(Border.BorderBrushProperty, "Border");

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        UiKit.SetGrid(header, row: 0);
        UiKit.SetGrid(bodyStack, row: 1);
        UiKit.SetGrid(footer, row: 2);
        root.Children.Add(header);
        root.Children.Add(bodyStack);
        root.Children.Add(footer);

        _shell = new Border { BorderThickness = new Thickness(1), Child = root };
        _shell.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
        Content = _shell;

        RefreshHeaderLabels();

        Loaded += (_, _) =>
        {
            PlaceNearAnchor();
            PlayReveal();
            _ = RunTranslateAsync();
        };
        SizeChanged += (_, _) =>
        {
            if (IsLoaded) ClampToWorkArea();
        };
        PreviewKeyDown += OnKeyDown;
        Deactivated += (_, _) =>
        {
            if (!_menuOpen && !_resolved) CancelAndClose();
        };
        Closed += (_, _) =>
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        };
    }

    /// <summary>供离线视觉基线渲染使用：静态填充译文而不发起网络请求。</summary>
    internal void ApplyPreviewState(string translatedText, string providerName, string targetLangCode, long elapsedMs)
    {
        _cts?.Cancel();
        _translatedText = translatedText;
        _providerLabel.Text = providerName;
        _langLabel.Text = "→ " + Languages.NameOf(targetLangCode);
        _metaLabel.Text = S.ShowLatency ? $"{elapsedMs} ms" : "";
        _resultText.Text = translatedText;
        _resultText.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        _retryBtn.Visibility = Visibility.Collapsed;
        _copyBtn.IsEnabled = true;
        _confirmBtn.IsEnabled = true;
    }

    Button MakeChipButton(string name, Geometry icon, TextBlock label, string tooltip, Action<Button> onClick)
    {
        var glyph = UiKit.Icon(icon, 12.5);
        var caret = UiKit.Icon(UiKit.IconDown, 9);
        var btn = new Button
        {
            Name = name,
            Content = UiKit.Row(5, glyph, label, caret),
            Height = 24,
            Padding = new Thickness(7, 0, 7, 0),
            ToolTip = tooltip,
            Focusable = false,
        };
        btn.SetResourceReference(StyleProperty, "GhostBtn");
        glyph.SetBinding(System.Windows.Shapes.Shape.StrokeProperty,
            new System.Windows.Data.Binding("Foreground") { Source = btn });
        caret.SetBinding(System.Windows.Shapes.Shape.StrokeProperty,
            new System.Windows.Data.Binding("Foreground") { Source = btn });
        btn.Click += (_, _) => onClick(btn);
        return btn;
    }

    string ResolveInitialProviderId()
    {
        var enabled = S.EnabledProviders.ToList();
        if (!string.IsNullOrWhiteSpace(S.InputTranslateProviderId)
            && enabled.Any(p => p.Id == S.InputTranslateProviderId))
            return S.InputTranslateProviderId;
        if (!string.IsNullOrWhiteSpace(S.PrimaryProviderId)
            && enabled.Any(p => p.Id == S.PrimaryProviderId))
            return S.PrimaryProviderId;
        return enabled.FirstOrDefault()?.Id ?? S.Providers.FirstOrDefault()?.Id ?? "";
    }

    void RefreshHeaderLabels(string? effectiveTarget = null)
    {
        if (string.IsNullOrWhiteSpace(_targetLangOverride))
        {
            var autoTarget = effectiveTarget ?? TranslateEngine.Instance.Resolve(_sourceText).Targets[0];
            _langLabel.Text = "自动 → " + Languages.NameOf(autoTarget);
        }
        else
        {
            _langLabel.Text = "→ " + Languages.NameOf(_targetLangOverride);
        }

        var cfg = S.Find(_providerId);
        _providerLabel.Text = cfg is not null ? cfg.DisplayName : "默认源";
    }

    async Task RunTranslateAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        var cts = _cts = new CancellationTokenSource();
        var token = cts.Token;

        _translatedText = null;
        _confirmBtn.IsEnabled = false;
        _copyBtn.IsEnabled = false;
        _retryBtn.Visibility = Visibility.Collapsed;
        _metaLabel.Text = "";
        _resultText.Text = "正在翻译…";
        _resultText.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        RefreshHeaderLabels();

        try
        {
            var (res, targetLang) = await _translator(_providerId, _sourceText,
                string.IsNullOrWhiteSpace(_targetLangOverride) ? null : _targetLangOverride, token);
            if (token.IsCancellationRequested || _resolved) return;

            if (res.Ok && res.Get(targetLang) is { Length: > 0 } translated)
            {
                _translatedText = translated;
                _providerId = string.IsNullOrEmpty(res.ProviderId) ? _providerId : res.ProviderId;
                _resultText.Text = translated;
                _resultText.SetResourceReference(TextBlock.ForegroundProperty, "Text");
                RefreshHeaderLabels(targetLang);
                _providerLabel.Text = string.IsNullOrWhiteSpace(res.ProviderName) ? _providerLabel.Text : res.ProviderName;
                _metaLabel.Text = S.ShowLatency
                    ? (res.FromCache ? "缓存" : $"{res.ElapsedMs} ms")
                    : "";
                _copyBtn.IsEnabled = true;
                _confirmBtn.IsEnabled = true;
            }
            else
            {
                _resultText.Text = res.Error ?? "翻译失败";
                _resultText.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
                _retryBtn.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException)
        {
            // 被新请求或关闭取消
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || _resolved) return;
            _resultText.Text = "翻译出错：" + ex.Message;
            _resultText.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
            _retryBtn.Visibility = Visibility.Visible;
        }
    }

    void OpenLangMenu(Button anchor)
    {
        var menu = new ContextMenu();
        var autoItem = new MenuItem { Header = "自动（中 ↔ 外互译）", IsCheckable = true, IsChecked = string.IsNullOrWhiteSpace(_targetLangOverride) };
        autoItem.Click += (_, _) => SelectTargetLang("");
        menu.Items.Add(autoItem);
        menu.Items.Add(new Separator());

        var codes = S.FavoriteLangs.Count > 0 ? S.FavoriteLangs : ["zh-CN", "en", "ja", "ko", "fr", "de"];
        foreach (var code in codes.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var lang = Languages.All.FirstOrDefault(l =>
                string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase));
            if (lang is null || lang.Code == Languages.Auto) continue;
            var item = new MenuItem
            {
                Header = $"{Languages.NameOf(lang.Code)} ({lang.Code})",
                IsCheckable = true,
                IsChecked = string.Equals(_targetLangOverride, lang.Code, StringComparison.OrdinalIgnoreCase),
            };
            var c = lang.Code;
            item.Click += (_, _) => SelectTargetLang(c);
            menu.Items.Add(item);
        }

        ShowPopupMenu(menu, anchor);
    }

    void OpenProviderMenu(Button anchor)
    {
        var menu = new ContextMenu();
        foreach (var p in S.EnabledProviders)
        {
            var item = new MenuItem
            {
                Header = p.DisplayName,
                IsCheckable = true,
                IsChecked = string.Equals(_providerId, p.Id, StringComparison.Ordinal),
            };
            var id = p.Id;
            item.Click += (_, _) => SelectProvider(id);
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = "没有已启用的翻译源", IsEnabled = false });

        ShowPopupMenu(menu, anchor);
    }

    void ShowPopupMenu(ContextMenu menu, Button anchor)
    {
        _menuOpen = true;
        menu.PlacementTarget = anchor;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.Closed += (_, _) => _menuOpen = false;
        menu.IsOpen = true;
    }

    internal void SelectTargetLang(string code)
    {
        _targetLangOverride = code;
        S.InputTranslateTargetLang = code;
        // 仅持久化原位翻译偏好，不触发全局热键重绑与整套主题重载。
        SettingsService.Instance.Save();
        _ = RunTranslateAsync();
    }

    internal void SelectProvider(string id)
    {
        _providerId = id;
        S.InputTranslateProviderId = id;
        SettingsService.Instance.Save();
        _ = RunTranslateAsync();
    }

    void CycleProvider()
    {
        var list = S.EnabledProviders.ToList();
        if (list.Count <= 1) return;
        var idx = list.FindIndex(p => p.Id == _providerId);
        var next = list[(idx + 1) % list.Count];
        SelectProvider(next.Id);
    }

    void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelAndClose();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (!string.IsNullOrEmpty(_translatedText)) ConfirmAndClose();
        }
        else if (e.Key == Key.Tab)
        {
            e.Handled = true;
            CycleProvider();
        }
    }

    internal void ConfirmAndClose()
    {
        if (_resolved || string.IsNullOrEmpty(_translatedText)) return;
        _resolved = true;
        var text = _translatedText;
        _cts?.Cancel();
        Close();
        _onConfirm?.Invoke(text);
    }

    internal void CancelAndClose()
    {
        if (_resolved) return;
        _resolved = true;
        _cts?.Cancel();
        Close();
        _onCancel?.Invoke();
    }

    void PlaceNearAnchor()
    {
        UpdateLayout();
        var work = ScreenHelper.WorkAreaAt(_anchorScreenPt, this);
        var anchorDip = ScreenHelper.ToDip(_anchorScreenPt, this);
        var w = ActualWidth > 0 ? ActualWidth : Width;
        var h = ActualHeight > 0 ? ActualHeight : 140;
        (Left, Top) = ScreenHelper.PlaceNear(anchorDip, w, h, work, gap: 10);
    }

    void ClampToWorkArea()
    {
        var work = ScreenHelper.WorkAreaOf(this);
        var w = ActualWidth > 0 ? ActualWidth : Width;
        var h = ActualHeight > 0 ? ActualHeight : 140;
        Left = Math.Clamp(Left, work.Left, Math.Max(work.Left, work.Right - w));
        Top = Math.Clamp(Top, work.Top, Math.Max(work.Top, work.Bottom - h));
    }

    void PlayReveal()
    {
        if (SystemParameters.ClientAreaAnimation)
        {
            var anim = new DoubleAnimation(0.92, 1.0, TimeSpan.FromMilliseconds(110))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            _shell.BeginAnimation(OpacityProperty, anim);
        }
        else
        {
            _shell.Opacity = 1.0;
        }
    }

    static string CompactSingleLine(string text)
    {
        var cleaned = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return cleaned.Length <= 80 ? cleaned : cleaned[..80] + "…";
    }
}
