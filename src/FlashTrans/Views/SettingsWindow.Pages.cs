using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using FlashTrans.Core;
using FlashTrans.Interop;
using FlashTrans.Services;
using SelectionMode = FlashTrans.Core.SelectionMode;

namespace FlashTrans.Views;

public sealed partial class SettingsWindow
{
    // ============================================================= 通用

    UIElement BuildGeneralPage()
    {
        var page = Page();

        Section(page, "启动",
            BuildStartupOptions(),
            Check("启动时最小化到托盘", S.StartMinimized, on => S.StartMinimized = on),
            Check("关闭窗口时回到托盘", S.CloseToTray, on => S.CloseToTray = on),
            Check("启动时预热网络连接", S.WarmupOnStart, on => S.WarmupOnStart = on,
                "第一次翻译更快"));

        Section(page, "输入与响应",
            Check("边输入边翻译", S.TranslateOnType, on => S.TranslateOnType = on),
            Field("输入停顿延迟", Number(S.TypeDelayMs,
                    AppSettings.MinTypeDelayMs, AppSettings.MaxTypeDelayMs,
                    v => S.TypeDelayMs = v, "毫秒")),
            Check("回车翻译，Shift+回车换行", S.EnterToTranslate, on => S.EnterToTranslate = on),
            Field("失败自动切换", Check("出错时自动尝试下一个可用源", S.AutoFallback,
                on => S.AutoFallback = on)),
            Field("并发上限", Number(S.MaxParallel, 1, 16, v => S.MaxParallel = v, "个请求"),
                "聚合标签同时请求的源数量"));

        Section(page, "划词翻译",
            Field("划词开关", Combo<SelectionMode>(
                [("关闭划词", SelectionMode.Off), ("选中后显示小图标", SelectionMode.Icon),
                 ("选中后直接弹出译文", SelectionMode.Direct)],
                S.SelectionMode, v => S.SelectionMode = v, width: 230)),
            Field("需按住的键", Combo<string>(
                [("不需要", "none"), ("Ctrl", "ctrl"), ("Alt", "alt"), ("Shift", "shift")],
                S.SelectionModifier.ToLowerInvariant(), v => S.SelectionModifier = v)),
            Check("双击 Ctrl 翻译选中文本", S.DoubleCtrlWake, on => S.DoubleCtrlWake = on),
            Check("翻译后还原剪贴板", S.RestoreClipboard, on => S.RestoreClipboard = on,
                "优先无感取词不碰剪贴板；仅在兜底复制时保护文本、富文本、图片及文件列表"),
            Check("忽略本程序窗口内的选择", S.SkipOwnWindow, on => S.SkipOwnWindow = on),
            Check("监听剪贴板，复制即翻译", S.MonitorClipboard, on => S.MonitorClipboard = on),
            Field("最长取词字数", Number(S.MaxSelectionChars, 100, 20000, v => S.MaxSelectionChars = v, "字")),
            Field("排除应用", Input(string.Join("; ", S.ExcludedApplications),
                v => S.ExcludedApplications = ApplicationExclusions.Normalize(v.Split([';', '；', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)),
                "例如 KeePass.exe; notepad.exe"),
                "进程名用分号分隔；停用这些应用的划词和剪贴板自动翻译，不影响手动输入与截图。"));

        Section(page, "弹窗",
            Field("出现位置", Combo<PopupPlace>(
                [("鼠标附近", PopupPlace.NearMouse), ("屏幕中央", PopupPlace.ScreenCenter),
                 ("上次的位置", PopupPlace.RememberLast)],
                S.PopupPlace, v => S.PopupPlace = v)),
            Field("宽度", SliderRow(S.PopupWidth, 280, 720, 10, v => S.PopupWidth = v, v => $"{v:F0} px")),
            Field("最大高度", SliderRow(S.PopupMaxHeight, 200, 1600, 20, v => S.PopupMaxHeight = v,
                v => $"{v:F0} px")),
            Check("弹窗内显示源标签", S.PopupShowTabs, on => S.PopupShowTabs = on),
            Check("弹窗一直置顶", S.PopupTopmost, on => S.PopupTopmost = on,
                "关掉后焦点一走就让位给别的窗口"));

        Section(page, "缓存与网络",
            Check("启用翻译缓存", S.CacheEnabled, on => S.CacheEnabled = on),
            Field("缓存条数", Number(S.CacheSize, 0, 20000, v => S.CacheSize = v, "条")),
            Field("保留时长", Number(S.CacheTtlHours, 1, 168, v => S.CacheTtlHours = v, "小时")),
            Field("代理", Input(S.Proxy, v => S.Proxy = v, "http://127.0.0.1:7890"),
                "留空用系统代理"),
            UiKit.Row(8,
                SmallButton("清空缓存", () =>
                {
                    var n = Engine.Cache.Count;
                    Engine.Cache.Clear();
                    Toast(n > 0 ? $"已清空 {n} 条缓存" : "缓存本来就是空的");
                }),
                SmallButton("重置所有冷却", () => { Engine.Health.Reset(); Toast("已重置"); }),
                SmallButton("应用代理设置", () => { Net.Configure(S.Proxy); Toast("代理已应用"); })));

        return page;
    }

    // ------------------------------------------------------------- 截图

    internal static readonly (string Key, string Label)[] CaptureSubTabs =
    [
        ("general", "常规"),
        ("longshot", "长截图"),
        ("record", "录制"),
        ("annotate", "标注"),
    ];

    string _captureSubTab = "general";

    /// <summary>切换到截图页的子标签（general / longshot / record / annotate）。</summary>
    internal void SelectCaptureSubTab(string subKey)
    {
        _captureSubTab = CaptureSubTabs.Any(t => t.Key == subKey) ? subKey : "general";
        if (_selectedPageKey == "capture")
        {
            UpdatePageHeader("capture");
            _pageHost.Content = BuildCapturePage();
            _pageScroll.ScrollToVerticalOffset(0);
        }
        else SelectTab("capture");
    }

    void UpdatePageHeader(string pageKey)
    {
        if (pageKey == "capture")
        {
            _pageHeaderHost.Content = BuildCaptureSubTabHeader();
            _pageHeaderHost.Visibility = Visibility.Visible;
        }
        else
        {
            _pageHeaderHost.Content = null;
            _pageHeaderHost.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>截图页：按常规、长截图、录制、标注四个子标签组织；识别选项在独立 OCR 页。</summary>
    UIElement BuildCapturePage()
    {
        var page = Page();

        switch (_captureSubTab)
        {
            case "longshot":
                BuildCaptureLongShotTab(page);
                break;
            case "record":
                BuildCaptureRecordTab(page);
                break;
            case "annotate":
                BuildCaptureAnnotateTab(page);
                break;
            default:
                BuildCaptureGeneralTab(page);
                break;
        }

        return page;
    }

    UIElement BuildCaptureSubTabHeader()
    {
        var header = new Border
        {
            Name = "CaptureSubTabHeader",
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 12, 16, 12),
            Child = BuildCaptureSubTabBar(),
            SnapsToDevicePixels = true,
        };
        header.SetResourceReference(Border.BackgroundProperty, "Bg");
        header.SetResourceReference(Border.BorderBrushProperty, "Border");
        return header;
    }

    UIElement BuildCaptureSubTabBar()
    {
        var bar = new Grid();
        for (var i = 0; i < CaptureSubTabs.Length; i++)
        {
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var (key, label) = CaptureSubTabs[i];
            var active = _captureSubTab == key;
            var icon = UiKit.Icon(CaptureSubTabIcon(key), 13.5, thickness: 1.45);
            var text = UiKit.Text(label, 12.5);
            var content = UiKit.Row(6, icon, text);
            content.HorizontalAlignment = HorizontalAlignment.Center;

            var btn = new ToggleButton
            {
                Name = "CaptureSub_" + key,
                Content = content,
                IsChecked = active,
                Focusable = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(i == 0 ? 0 : 3, 0, i == CaptureSubTabs.Length - 1 ? 0 : 3, 0),
            };
            System.Windows.Automation.AutomationProperties.SetName(btn, label);
            btn.SetResourceReference(StyleProperty, "SubTab");
            if (active)
                icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Accent");
            else
                icon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty,
                    new System.Windows.Data.Binding("Foreground") { Source = btn });
            text.SetBinding(TextBlock.ForegroundProperty,
                new System.Windows.Data.Binding("Foreground") { Source = btn });
            var target = key;
            btn.PreviewMouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                if (_captureSubTab == target) return;
                SelectCaptureSubTab(target);
            };
            UiKit.SetGrid(btn, col: i);
            bar.Children.Add(btn);
        }

        var shell = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
            Child = bar,
            SnapsToDevicePixels = true,
        };
        shell.SetResourceReference(Border.BackgroundProperty, "BgAlt");
        shell.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
        return shell;
    }

    static System.Windows.Media.Geometry CaptureSubTabIcon(string key) => key switch
    {
        "longshot" => UiKit.IconLongShot,
        "record" => UiKit.IconRecord,
        "annotate" => UiKit.IconAnnotate,
        _ => UiKit.IconCapture,
    };

    void BuildCaptureGeneralTab(Panel page)
    {
        var hk = HotkeySpec.Parse(S.HkCaptureOcr).ToString();
        var press = string.IsNullOrWhiteSpace(hk) ? "在托盘右键菜单里选「截图」" : $"按 {hk}";

        Section(page, "截图",
            Hint($"{press} 框选区域。"),
            Field("按回车时", Combo(new (string, CaptureAction)[]
            {
                ("复制到剪贴板", CaptureAction.Copy),
                ("保存成图片", CaptureAction.Save),
                ("钉在屏幕上", CaptureAction.Pin),
                ("识别文字", CaptureAction.Ocr),
                ("识别并翻译", CaptureAction.OcrTranslate),
            }, S.CaptureEnterAction, v => S.CaptureEnterAction = v, width: 230)),
            Field("保存到", SaveDirRow(), "留空放在图片文件夹"),
            Check("点保存时先问存到哪儿", S.CaptureSaveAsk, on => S.CaptureSaveAsk = on),
            LeftRow(SmallButton("试一下", () => _ = TryCaptureAsync())));

        var unreadableKeywords = S.CaptureRedactionKeywordsLocked;
        var keywords = Input(unreadableKeywords ? "" : S.CaptureRedactionKeywords,
            v => { S.CaptureRedactionKeywords = v; S.CaptureRedactionKeywordsLocked = false; }, "多个关键词用分号分隔");
        keywords.MaxLength = SensitiveContentDetector.MaxKeywordsLength;
        Section(page, "敏感内容打码",
            Hint("本地检测敏感文字，导出前请核对。仅限静态截图，不覆盖人脸、二维码、长截图和录制。"),
            Check("框选后自动检测敏感内容", S.CaptureAutoRedact, on => S.CaptureAutoRedact = on,
                "也可从工具条手动检测；检测失败后须重试或切换手动检查，才能导出。"),
            Field("自定义关键词", keywords,
                unreadableKeywords ? "关键词无法解密，请重填或清空后再检测。"
                    : "分号分隔，最多 4096 字符，不区分大小写。本机加密保存，换 Windows 账户需重填。"),
            LeftRow(SmallButton("清空关键词", () =>
            {
                S.CaptureRedactionKeywords = ""; S.CaptureRedactionKeywordsLocked = false;
                keywords.Text = ""; Save();
            })));
    }

    void BuildCaptureLongShotTab(Panel page)
    {
        var autoScroll = Combo<bool>([("手动滚动", false), ("自动滚动", true)],
            S.LongShotAutoScroll, v => S.LongShotAutoScroll = v);
        autoScroll.Name = nameof(AppSettings.LongShotAutoScroll);
        var livePreview = Check("滚动时显示实时预览", S.LongShotLivePreview, on => S.LongShotLivePreview = on,
            "选区外侧显示实时拼接效果；空间不足时自动隐藏。");
        livePreview.Name = nameof(AppSettings.LongShotLivePreview);
        var showPreview = Check("完成后打开预览窗口", S.LongShotShowPreview, on => S.LongShotShowPreview = on,
            "关闭后按「按回车时」的默认动作直接处理。");
        showPreview.Name = nameof(AppSettings.LongShotShowPreview);
        var fitWidth = Combo<bool>([("适应窗口宽度", true), ("100% 原始大小", false)],
            S.LongShotPreviewFitWidth, v => S.LongShotPreviewFitWidth = v);
        fitWidth.Name = nameof(AppSettings.LongShotPreviewFitWidth);

        Section(page, "长截图",
            Hint("Esc 完成截图；滚动时可用快捷键开始或暂停自动滚动。"),
            LongShotHotkeyField(),
            Field("默认滚动方式", autoScroll),
            Field("自动滚动间隔", SliderRow(S.LongShotScrollIntervalMs,
                LongShotService.MinScrollIntervalMs, LongShotService.MaxScrollIntervalMs, 20,
                v => S.LongShotScrollIntervalMs = LongShotService.ClampScrollIntervalMs((int)Math.Round(v)),
                v => $"{v:F0} ms", nameof(AppSettings.LongShotScrollIntervalMs)), "页面加载慢时可适当调大。"),
            Field("最大拼接高度", SliderRow(S.LongShotMaxHeight,
                LongShotService.MinMaxHeight, LongShotService.MaxMaxHeight, 2000,
                v => S.LongShotMaxHeight = LongShotService.ClampMaxHeight((int)Math.Round(v)),
                v => $"{v:F0} px", nameof(AppSettings.LongShotMaxHeight))),
            livePreview,
            showPreview,
            Field("预览默认视图", fitWidth));
    }

    void BuildCaptureRecordTab(Panel page)
    {
        Section(page, "录制动图",
            Hint($"Esc 保存 · {RecordHud.PauseHotkey} 暂停 · {RecordHud.CancelHotkey} 取消。录制不含标注；流畅画面优先用 WebP / MP4。"),
            Field("格式", Combo(new (string, RecordFormat)[]
            {
                ("WebP", RecordFormat.Webp),
                ("GIF", RecordFormat.Gif),
                ("MP4", RecordFormat.Mp4),
            }, S.RecordFormat, v => S.RecordFormat = v, width: 260),
                FormatNote()),
            Check("录制声音", S.RecordAudio, on => S.RecordAudio = on, AudioNote()),
            Field("保存到", RecordDirRow(), "留空跟截图放一起"),
            Field("帧率", SliderRow(S.RecordFps,
                    RecordService.MinFps, RecordService.MaxFps, 1,
                    v => S.RecordFps = (int)Math.Round(v), v => $"{v:F0} fps")),
            Field("最长", SliderRow(S.RecordMaxSeconds,
                    RecordService.MinSeconds, RecordService.MaxSeconds, 1,
                    v => S.RecordMaxSeconds = (int)Math.Round(v), v => $"{v:F0} 秒")));
    }

    void BuildCaptureAnnotateTab(Panel page)
    {
        Section(page, "画笔",
            Hint("Ctrl+滚轮调整粗细；按住 Shift 绘制正方形、正圆或直线。"),
            Field("标注颜色", BuildCaptureColorPicker(), "文字、矩形、圆、箭头和画笔共用；截图工具条也可随时换色。"),
            Field("画笔粗细", SliderRow(S.CapturePenWidth,
                    CaptureLimits.MinPenWidth, CaptureLimits.MaxPenWidth, 1,
                    v => S.CapturePenWidth = v, v => $"{v:F0} px")),
            Field("马赛克格子", Number(S.CaptureMosaicBlock,
                    CaptureLimits.MinMosaicBlock, CaptureLimits.MaxMosaicBlock,
                    v => S.CaptureMosaicBlock = v, "px")));

        Section(page, "文字标注",
            Hint("Ctrl+B 加粗 · Ctrl+I 斜体。"),
            Field("字号", SliderRow(S.CaptureFontSize,
                    CaptureLimits.MinFontSize, CaptureLimits.MaxFontSize, 1,
                    v => S.CaptureFontSize = v, v => $"{v:F0} px")),
            Check("默认加粗", S.CaptureFontBold, on => S.CaptureFontBold = on),
            Check("默认斜体", S.CaptureFontItalic, on => S.CaptureFontItalic = on));

        Section(page, "截图工具的键",
            Hint("只在框选期间管用。点输入框后直接按，Backspace 清掉。"),
            CaptureKeyField("矩形", S.CkRect, v => S.CkRect = v),
            CaptureKeyField("圆", S.CkEllipse, v => S.CkEllipse = v),
            CaptureKeyField("箭头", S.CkArrow, v => S.CkArrow = v),
            CaptureKeyField("画笔", S.CkPen, v => S.CkPen = v),
            CaptureKeyField("马赛克", S.CkMosaic, v => S.CkMosaic = v),
            CaptureKeyField("实心遮挡", S.CkRedact, v => S.CkRedact = v),
            CaptureKeyField("自动打码", S.CkAutoRedact, v => S.CkAutoRedact = v),
            CaptureKeyField("文字", S.CkText, v => S.CkText = v),
            CaptureKeyField("撤销", S.CkUndo, v => S.CkUndo = v),
            CaptureKeyField("重做", S.CkRedo, v => S.CkRedo = v),
            CaptureKeyField("复制", S.CkCopy, v => S.CkCopy = v),
            CaptureKeyField("保存", S.CkSave, v => S.CkSave = v),
            CaptureKeyField("识别文字", S.CkOcr, v => S.CkOcr = v),
            CaptureKeyField("识别并翻译", S.CkOcrTranslate, v => S.CkOcrTranslate = v),
            CaptureKeyField("钉住", S.CkPin, v => S.CkPin = v),
            CaptureKeyField("长截图", S.CkLongShot, v => S.CkLongShot = v),
            CaptureKeyField("录制动图", S.CkRecord, v => S.CkRecord = v));
    }

    UIElement BuildOcrPage()
    {
        var page = Page();
        Section(page, "OCR · 文字识别", BuildOcrRows());
        Section(page, "系统 OCR 语言包", BuildOcrLanguageRows());
        return page;
    }

    UIElement BuildCaptureColorPicker()
    {
        var chip = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1) };
        chip.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");
        var label = UiKit.Text(S.CapturePenColor, 12);
        var button = new Button { Name = "CaptureColorSetting", Height = 30,
            Padding = new Thickness(8, 0, 8, 0), Content = UiKit.Row(8, chip, label, UiKit.Text("选择颜色", 11, "TextDim")),
            HorizontalAlignment = HorizontalAlignment.Left };
        button.SetResourceReference(StyleProperty, "OutlineBtn");
        System.Windows.Media.Color Current() => ThemeService.Parse(S.CapturePenColor, System.Windows.Media.Colors.Red);
        chip.Background = new System.Windows.Media.SolidColorBrush(Current());
        AnnotationColorPalette.Attach(button, Current, color =>
        {
            S.CapturePenColor = AnnotationColorPalette.ToHex(color);
            label.Text = S.CapturePenColor;
            chip.Background = new System.Windows.Media.SolidColorBrush(color);
            Save();
        });
        return button;
    }

    UIElement[] BuildOcrRows()
    {
        var engineItems = new List<(string, string)>
        {
            ("自动（RapidOCR + 系统回退）", "auto"),
            ("系统 OCR（Windows 语言包）", "system"),
            ("RapidOCR（其他脚本用系统）", "rapid"),
        };
        var rows = new List<UIElement>
        {
            Field("识别引擎", Combo(engineItems, S.OcrEngine, v => S.OcrEngine = v, width: double.NaN)),
        };

        // 两个引擎都没有时，直接告诉缺什么、去哪补
        if (!OcrService.IsAvailable && !OcrService.RapidModelsPresent)
        {
            var missing = Description("缺少识别引擎：请补齐 RapidOCR 模型，或安装 Windows 光学字符识别语言包。", "Danger");
            missing.ToolTip = OcrService.NoEngineHint() + "\n" + OcrService.RapidModelsHint();
            rows.Add(missing);
        }

        var selectedLanguage = string.IsNullOrWhiteSpace(S.OcrLang)
            || S.OcrLang.Equals(Languages.Auto, StringComparison.OrdinalIgnoreCase) ? "" : S.OcrLang;
        var langs = new List<(string, string)> { ("自动检测（尝试已安装语言）", "") };
        langs.AddRange(OcrService.AvailableLanguages.Select(t => (OcrService.DisplayName(t), t)));
        // 便携配置可能来自另一台机器；不能显示“自动”却继续使用已失效的指定语言。
        if (selectedLanguage.Length > 0 && !langs.Any(l => l.Item2 == selectedLanguage))
            langs.Add(($"已保存：{OcrService.DisplayName(selectedLanguage)}", selectedLanguage));
        rows.Add(Field("识别语言", Combo(langs, selectedLanguage, v => S.OcrLang = v, width: double.NaN)));
        if (!OcrService.IsAvailable)
        {
            rows.Add(Hint("未安装系统 OCR 语言包；RapidOCR 仍可识别中英日及拉丁语系。"));
        }

        rows.Add(Hint("RapidOCR 支持中英日及拉丁语系，其他语言依赖系统包。全程本地识别，不上传截图。"));
        rows.Add(Hint("其他语言需安装系统语言包，见下方「系统 OCR 语言包」。识别不准可手动选语言。"));
        rows.Add(Hint("公式结果请核对；不支持复杂分式、矩阵、手写公式或转 LaTeX。"));
        rows.Add(Check("识别并翻译时复制原文", S.OcrCopyText, on => S.OcrCopyText = on));
        rows.Add(Check("识别文字快捷键：复制后关闭", S.OcrCopyAndClose, on => S.OcrCopyAndClose = on));
        return rows.ToArray();
    }

    /// <summary>
    /// 格式那一栏底下的说明。只在这台机器缺东西时才出现一行——
    /// 三种格式选哪个，选项名本身就够了，不用再挂一串解释。
    /// </summary>
    static string? FormatNote()
    {
        var notes = new List<string>();
        if (!AnimEncoder.WebpAvailable)
            notes.Add($"没找到 {AnimEncoder.Img2WebpRelative}，选 WebP 会存成 GIF");
        if (!Mp4Encoder.Available)
            notes.Add("这台机器没有系统 H.264 编码器，MP4 用不了");
        return notes.Count == 0 ? null : string.Join("。", notes);
    }

    /// <summary>
    /// 录音开关的说明。默认开，但 WebP / GIF 不支持音轨；
    /// 找不到渲染设备时提前说一句，比录完才发现只有画面好。
    /// </summary>
    static string AudioNote()
        => AudioCapture.IsAvailable
            ? "只对 MP4 生效，录的是扬声器输出"
            : "没找到音频输出设备，可能录不到声音";

    /// <summary>截图保存目录。</summary>
    UIElement SaveDirRow()
        => DirRow(S.CaptureSaveDir, v => S.CaptureSaveDir = v,
                  "截图保存到哪个文件夹", AppHost.CaptureDir);

    /// <summary>
    /// 录制保存目录。留空跟截图走同一个目录——大多数人不需要分开，
    /// 但录屏文件比截图大得多，想单独扔到别的盘上是常事。
    /// </summary>
    UIElement RecordDirRow()
        => DirRow(S.RecordSaveDir, v => S.RecordSaveDir = v,
                  "录制保存到哪个文件夹", AppHost.RecordDir);

    /// <summary>
    /// 目录选择行：输入框加两个按钮。
    /// 用 Grid 而不是 Row：输入框给固定宽度的话，卡片一窄按钮就被挤出去看不见了。
    /// resolve 给的是「留空时实际存到哪」，提示和「打开」都用它。
    /// </summary>
    UIElement DirRow(string value, Action<string> onChange, string title, Func<string> resolve)
    {
        var box = Input(value, v => onChange(v.Trim()));
        box.ToolTip = "留空 = " + resolve();

        var pick = SmallButton("选目录", () =>
            {
                var dlg = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = title,
                    InitialDirectory = resolve(),
                };
                if (dlg.ShowDialog(this) != true) return;
                // 写 Text 会走 TextChanged，设置值那步 Input 已经代劳；
                // 但它只在失焦时存盘，这里是程序改的，得自己存一次
                box.Text = dlg.FolderName;
                Save();
            });

        var open = SmallButton("打开", () =>
            {
                var dir = resolve();
                try
                {
                    System.IO.Directory.CreateDirectory(dir);
                    OpenUrl(dir);
                }
                catch (Exception ex) { Toast("打不开目录：" + ex.Message); }
            });
        open.ToolTip = "在资源管理器里打开保存目录";

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pick.Margin = new Thickness(6, 0, 0, 0);
        open.Margin = new Thickness(6, 0, 0, 0);
        UiKit.SetGrid(box, col: 0);
        UiKit.SetGrid(pick, col: 1);
        UiKit.SetGrid(open, col: 2);
        grid.Children.Add(box);
        grid.Children.Add(pick);
        grid.Children.Add(open);
        return grid;
    }

    /// <summary>「试一下」：把设置窗口藏起来走一遍截图识别，回来再显示。</summary>
    async Task TryCaptureAsync()
    {
        // 本窗口是置顶的，留着会被拍进截图里，也会挡住用户想截的东西
        var closed = false;
        void Mark(object? s, EventArgs e) => closed = true;
        Closed += Mark;
        Hide();
        try { await _host.CaptureAsync(); }
        finally
        {
            Closed -= Mark;
            if (!closed) { Show(); Activate(); }   // 中途被关掉就别再弹回来
        }
    }

    /// <summary>卡片里的行是拉满宽的，按钮得自己靠左，不然会拉成一整条。</summary>
    static UIElement LeftRow(UIElement child)
    {
        var row = UiKit.Row(8, child);
        row.HorizontalAlignment = HorizontalAlignment.Left;
        return row;
    }

    // ============================================================= 语言

    UIElement BuildLanguagesPage()
    {
        var page = Page();

        var fromPicker = new LangPicker(includeAuto: true) { SelectedCode = S.SourceLang };
        fromPicker.HorizontalAlignment = HorizontalAlignment.Left;
        fromPicker.SelectionChanged += code => { S.SourceLang = code; Save(); };

        var toPicker = new LangPicker { SelectedCode = S.TargetLang };
        toPicker.HorizontalAlignment = HorizontalAlignment.Left;
        toPicker.SelectionChanged += code => { S.TargetLang = code; Save(); };

        var secondPicker = new LangPicker { SelectedCode = S.SecondaryTarget };
        secondPicker.HorizontalAlignment = HorizontalAlignment.Left;
        secondPicker.SelectionChanged += code => { S.SecondaryTarget = code; Save(); };

        Section(page, "默认语言",
            Field("源语言", fromPicker),
            Field("目标语言", toPicker),
            Check("源文已是目标语言时自动互译", S.AutoSwapSameLang, on => S.AutoSwapSameLang = on),
            Field("互译时改译成", secondPicker));

        Section(page, "多语言同时翻译",
            Check("启用", S.MultiTargetEnabled, on => S.MultiTargetEnabled = on,
                "一次翻译成下面勾选的所有语言"),
            BuildMultiTargetEditor());

        Section(page, "常用语言",
            Hint("显示在语言菜单顶部与弹窗的快速切换里。"),
            BuildFavoriteEditor());

        return page;
    }

    UIElement BuildMultiTargetEditor()
    {
        var panel = new StackPanel();
        var chips = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };

        void Refresh()
        {
            chips.Children.Clear();
            foreach (var code in S.MultiTargets.ToList())
                chips.Children.Add(RemovableChip(Languages.NameOf(code), () =>
                {
                    if (S.MultiTargets.Count <= 1) { Toast("至少保留一个目标语言"); return; }
                    S.MultiTargets.Remove(code);
                    Save();
                    Refresh();
                }));
        }
        Refresh();

        var picker = new LangPicker { SelectedCode = "en" };
        var add = SmallButton("添加", () =>
        {
            var code = picker.SelectedCode;
            if (S.MultiTargets.Contains(code, StringComparer.OrdinalIgnoreCase)) return;
            S.MultiTargets.Add(code);
            Save();
            Refresh();
        });

        panel.Children.Add(chips);
        var row = UiKit.Row(8, picker, add);
        row.Margin = new Thickness(0, 8, 0, 0);
        row.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(row);
        return panel;
    }

    UIElement BuildFavoriteEditor()
    {
        var panel = new StackPanel();
        var chips = new WrapPanel();

        void Refresh()
        {
            chips.Children.Clear();
            foreach (var code in S.FavoriteLangs.ToList())
                chips.Children.Add(RemovableChip(Languages.NameOf(code), () =>
                {
                    S.FavoriteLangs.Remove(code);
                    Save();
                    Refresh();
                }));
        }
        Refresh();

        var picker = new LangPicker { SelectedCode = "de" };
        var add = SmallButton("添加", () =>
        {
            var code = picker.SelectedCode;
            if (S.FavoriteLangs.Contains(code, StringComparer.OrdinalIgnoreCase)) return;
            S.FavoriteLangs.Add(code);
            Save();
            Refresh();
        });

        panel.Children.Add(chips);
        var row = UiKit.Row(8, picker, add);
        row.Margin = new Thickness(0, 8, 0, 0);
        row.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(row);
        return panel;
    }

    static UIElement RemovableChip(string label, Action onRemove)
    {
        var text = UiKit.Text(label, 11.5, "Text");
        var close = UiKit.IconButton(UiKit.IconClose, "移除", (_, _) => onRemove(), 8);
        close.Width = 16;
        close.Height = 16;
        close.Margin = new Thickness(5, 0, 0, 0);

        var content = UiKit.Row(0, text, close);
        var chip = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 3, 5, 3),
            Margin = new Thickness(0, 0, 6, 6),
            Child = content,
        };
        chip.SetResourceReference(Border.BackgroundProperty, "BgHover");
        chip.SetResourceReference(Border.BorderBrushProperty, "Border");
        return chip;
    }

    // ============================================================= 快捷键

    UIElement BuildHotkeyPage()
    {
        var page = Page();

        Section(page, "全局快捷键",
            Hint("点击后按组合键，Backspace 清除。普通键需搭配 Ctrl / Alt / Shift / Win，F1–F12 可单用。"),
            HotkeyField("翻译选中文本", S.HkTranslateSelection, v => S.HkTranslateSelection = v, HotkeyAction.TranslateSelection),
            HotkeyField("输入框原位翻译", S.HkInputTranslate, v => S.HkInputTranslate = v, HotkeyAction.InputTranslate),
            HotkeyField("显示 / 隐藏主窗口", S.HkToggleWindow, v => S.HkToggleWindow = v, HotkeyAction.ToggleWindow),
            HotkeyField("翻译剪贴板内容", S.HkTranslateClipboard, v => S.HkTranslateClipboard = v, HotkeyAction.TranslateClipboard),
            HotkeyField("开关划词翻译", S.HkToggleSelection, v => S.HkToggleSelection = v, HotkeyAction.ToggleSelection),
            HotkeyField("切换到下一个源", S.HkNextProvider, v => S.HkNextProvider = v, HotkeyAction.NextProvider),
            HotkeyField("截图", S.HkCaptureOcr, v => S.HkCaptureOcr = v, HotkeyAction.CaptureOcr),
            HotkeyField("收起 / 叫回翻译弹窗", S.HkTogglePopup, v => S.HkTogglePopup = v, HotkeyAction.TogglePopup),
            HotkeyField("呼出 / 隐藏快速启动", S.HkQuickLaunch, v => S.HkQuickLaunch = v, HotkeyAction.QuickLaunch),
            Hint("快速启动默认关闭，需在「快速启动」分类中开启后才占用快捷键。"),
            Hint("长截图开始 / 暂停键在「截图 → 长截图」中设置，仅长截图期间生效。"));

        Section(page, "框选时的键",
            Hint("矩形、画笔、马赛克那些键在「截图」一栏里配。"),
            KeyInfo("Esc", "退工具 / 取消框选"),
            KeyInfo("Enter", "按「截图」栏里配的那个动作收尾"),
            KeyInfo("Space", "选中鼠标底下那个窗口"),
            KeyInfo("Ctrl + A", "选中整个桌面"),
            KeyInfo("Ctrl + 滚轮", "调画笔粗细"));

        Section(page, "窗口内快捷键",
            KeyInfo("Ctrl + Enter / Enter", "翻译"),
            KeyInfo("Ctrl + Tab", "下一个翻译源"),
            KeyInfo("Ctrl + 1 … 9", "切到第 N 个源"),
            KeyInfo("Ctrl + Shift + S", "交换源语言与目标语言"),
            KeyInfo("Ctrl + D", "双语对照开关，弹窗里是查词典"),
            KeyInfo("Ctrl + L", "清空输入"),
            KeyInfo("Ctrl + ,", "打开设置"),
            KeyInfo("Esc", "清空输入 / 关闭窗口"));

        return page;
    }

    UIElement HotkeyField(string label, string current, Action<string> onChange, HotkeyAction action)
    {
        var box = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(current) ? "" : HotkeySpec.Parse(current).ToString(),
            FontSize = 12.5,
            Height = 28,
            Width = 200,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsReadOnly = true,
            Cursor = System.Windows.Input.Cursors.Hand,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(7, 0, 7, 0),
            ToolTip = "点这里然后按组合键",
            Name = "Hotkey" + action,
        };

        void Record(HotkeySpec spec)
        {
            if (!_host.TryChangeHotkey(action, spec.ToString(), out var error))
            {
                Toast(error ?? "快捷键不可用，请更换");
                return;
            }
            box.Text = spec.ToString();
            onChange(spec.ToString());
            Save();
        }
        box.Tag = (Action<HotkeySpec>)Record;

        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;

            if (key is Key.Back or Key.Delete)
            {
                box.Text = "";
                onChange("");
                Save();
                return;
            }
            if (key == Key.Escape) return;

            var spec = HotkeySpec.FromKeyEvent(key, Keyboard.Modifiers);
            if (spec is null)
            {
                if (key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
                    or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin))
                    Toast("请至少加一个 Ctrl / Alt / Shift / Win");
                return;
            }
            Record(spec);
        };
        box.GotFocus += (_, _) => box.SelectAll();

        return Field(label, box);
    }

    UIElement LongShotHotkeyField()
    {
        var box = new TextBox
        {
            Name = nameof(AppSettings.LongShotToggleHotkey), Text = HotkeySpec.Parse(S.LongShotToggleHotkey).ToString(),
            FontSize = 12.5, Height = 28, Width = 200, IsReadOnly = true, Cursor = Cursors.Hand,
            VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(7, 0, 7, 0),
            ToolTip = "F1–F12 或组合键；Backspace / Delete 清空；Esc 完成截图。",
        };

        void Record(HotkeySpec spec)
        {
            if (!spec.IsEmpty && !spec.IsValidGlobal)
            {
                Toast(spec.Key == Key.Escape ? "Esc 用于完成截图，不能设为滚动快捷键"
                    : "请用 F1–F12 或带修饰键的组合键");
                return;
            }
            var text = spec.ToString();
            var conflict = HotkeyManager.FindConflict(S, HotkeyAction.LongShotToggle, text);
            if (conflict is not null) { Toast(conflict); return; }
            box.Text = text;
            S.LongShotToggleHotkey = text;
            Save();
        }
        box.Tag = (Action<HotkeySpec>)Record;
        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.Back or Key.Delete) { Record(HotkeySpec.None); return; }
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
                or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None or Key.ImeProcessed) return;
            Record(new HotkeySpec(Keyboard.Modifiers, key));
        };
        box.GotFocus += (_, _) => box.SelectAll();
        return Field("开始 / 暂停快捷键", box);
    }

    internal bool TryRecordHotkey(HotkeySpec spec)
    {
        if (!IsActive || Keyboard.FocusedElement is not TextBox { Tag: Action<HotkeySpec> record } box
            || !ReferenceEquals(Window.GetWindow(box), this)) return false;
        record(spec);
        return true;
    }

    /// <summary>
    /// 蒙层里那些键的录制框。跟 HotkeyField 的区别只有一条：不要求带修饰键。
    /// 全局热键必须带修饰键，否则会抢掉别的程序里的普通打字；
    /// 蒙层期间整个屏幕都是自己的，按个 R 就切矩形正是要的效果。
    /// </summary>
    UIElement CaptureKeyField(string label, string current, Action<string> onChange)
    {
        var box = new TextBox
        {
            Text = HotkeySpec.Parse(current).ToString(),
            FontSize = 12.5,
            Height = 28,
            Width = 200,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsReadOnly = true,
            Cursor = System.Windows.Input.Cursors.Hand,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(7, 0, 7, 0),
            ToolTip = "点这里然后按键，可以不带 Ctrl / Alt",
        };

        void Record(HotkeySpec spec)
        {
            if (spec.Key is Key.Escape or Key.Enter or Key.Space or Key.Tab)
            {
                Toast("Esc / 回车 / 空格 / Tab 在框选时另有用途，不能改");
                return;
            }
            if (S.QuickLaunchEnabled && spec == HotkeySpec.Parse(S.HkQuickLaunch))
            {
                Toast("与快速启动的全局快捷键重复，请更换");
                return;
            }
            box.Text = spec.ToString();
            onChange(spec.ToString());
            Save();
        }
        box.Tag = (Action<HotkeySpec>)Record;

        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;

            if (key is Key.Back or Key.Delete)
            {
                box.Text = "";
                onChange("");
                Save();
                return;
            }
            // 这四个在蒙层里另有固定用途，让人设过去只会把自己锁在里面
            if (key is Key.Escape or Key.Enter or Key.Space or Key.Tab)
            {
                Toast("Esc / 回车 / 空格 / Tab 在框选时另有用途，不能改");
                return;
            }
            // 光按住修饰键还不算一个键，等真正的那个键按下来
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
                or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin
                or Key.None or Key.ImeProcessed) return;

            var spec = new HotkeySpec(Keyboard.Modifiers, key);
            Record(spec);
        };
        box.GotFocus += (_, _) => box.SelectAll();

        return Field(label, box);
    }

    static UIElement KeyInfo(string keys, string what)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(168) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var k = UiKit.Text(keys, 11.5, "TextDim");
        UiKit.SetGrid(k, col: 0);
        grid.Children.Add(k);

        var v = UiKit.Text(what, 11.5, "Text");
        UiKit.SetGrid(v, col: 1);
        grid.Children.Add(v);

        grid.Margin = new Thickness(0, 3, 0, 3);
        return grid;
    }

    // ============================================================= 外观与词典

    UIElement BuildAppearancePage()
    {
        var page = Page();

        Section(page, "主题",
            Field("配色", Combo<AppTheme>([("跟随系统", AppTheme.System), ("深色", AppTheme.Dark), ("浅色", AppTheme.Light)],
                S.Theme, v => { S.Theme = v; ThemeService.ApplyTheme(v); ThemeService.ApplyAccent(S.AccentColor); })),
            Field("强调色", BuildAccentPicker()),
            Field("字号", SliderRow(S.FontSize, 11, 22, 0.5, v => S.FontSize = v, v => $"{v:F1}")),
            Field("字体", Input(S.FontFamily, v => S.FontFamily = v, "留空用系统默认")),
            Field("窗口不透明度", SliderRow(S.Opacity, 0.5, 1.0, 0.05, v => S.Opacity = v,
                v => $"{v * 100:F0}%")),
            Check("紧凑模式", S.Compact, on => S.Compact = on),
            Check("显示耗时", S.ShowLatency, on => S.ShowLatency = on));

        Section(page, "结果显示",
            Check("双语对照", S.Bilingual, on => S.Bilingual = on),
            Check("双语对照时不显示原文", S.HideBilingualSource, on => S.HideBilingualSource = on,
                "只隐藏显示，不影响“复制原文”按钮"),
            Check("逐段对齐", S.BilingualByParagraph, on => S.BilingualByParagraph = on,
                "逐段翻译后再配对，排版更整齐，请求略多"),
            Check("显示聚合标签", S.AggregateTab, on => S.AggregateTab = on,
                "一个标签里同时看所有源的结果"),
            Check("单词显示音标与释义", S.ShowDictionary, on => S.ShowDictionary = on));

        Section(page, "欧路词典",
            Check("启用欧路词典查询", S.EudicEnabled, on => S.EudicEnabled = on),
            Field("程序路径", BuildEudicPathRow(), "留空自动探测"),
            UiKit.Row(8,
                SmallButton("自动探测", () =>
                {
                    var p = EudicService.DetectPath();
                    if (p is null) Toast("没找到欧路词典，请手动指定 eudic.exe");
                    else { S.EudicPath = p; Save(); _pageHost.Content = BuildAppearancePage(); Toast("已找到：" + p); }
                }),
                SmallButton("测试查词", () => Toast(EudicService.Lookup("hello")
                    ? "已发送 hello 到欧路词典" : "调用失败，检查路径"))));

        return page;
    }

    UIElement BuildAccentPicker()
    {
        var wrap = new WrapPanel();
        var custom = Input(S.AccentColor, v => { }, "#4C8DFF", width: 96);

        foreach (var hex in ThemeService.AccentPresets)
        {
            var color = ThemeService.Parse(hex, System.Windows.Media.Colors.SteelBlue);
            var swatch = new Border
            {
                Width = 22, Height = 22,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 6, 0),
                Background = new System.Windows.Media.SolidColorBrush(color),
                BorderThickness = new Thickness(
                    string.Equals(hex, S.AccentColor, StringComparison.OrdinalIgnoreCase) ? 2 : 0),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = hex,
            };
            swatch.SetResourceReference(Border.BorderBrushProperty, "Text");
            var h = hex;
            swatch.MouseLeftButtonUp += (_, _) =>
            {
                S.AccentColor = h;
                custom.Text = h;
                ThemeService.ApplyAccent(h);
                Save();
                foreach (var child in wrap.Children)
                    if (child is Border b && b.ToolTip is string t)
                        b.BorderThickness = new Thickness(
                            string.Equals(t, h, StringComparison.OrdinalIgnoreCase) ? 2 : 0);
            };
            wrap.Children.Add(swatch);
        }

        custom.LostFocus += (_, _) =>
        {
            var hex = custom.Text.Trim();
            if (hex.Length == 0) return;
            S.AccentColor = hex;
            ThemeService.ApplyAccent(hex);
            Save();
        };
        wrap.Children.Add(custom);
        return wrap;
    }

    UIElement BuildEudicPathRow()
    {
        var box = Input(S.EudicPath, v => S.EudicPath = v, "eudic.exe 完整路径");
        var browse = SmallButton("浏览…", () =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择欧路词典程序",
                Filter = "程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            };
            if (dlg.ShowDialog(this) == true)
            {
                box.Text = dlg.FileName;
                S.EudicPath = dlg.FileName;
                Save();
            }
        });

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        UiKit.SetGrid(box, col: 0);
        grid.Children.Add(box);
        browse.Margin = new Thickness(6, 0, 0, 0);
        UiKit.SetGrid(browse, col: 1);
        grid.Children.Add(browse);
        return grid;
    }

    // ============================================================= 关于

    UpdateCheckResult? _lastUpdateResult;

    UIElement BuildAboutPage()
    {
        var page = Page();
        var ver = UpdateCheckService.CurrentVersion();

        Section(page, "闪译 FlashTrans",
            UiKit.Text($"版本 {ver} · MIT 开源协议 · WPF / .NET 9", 12.5, "Text"),
            Hint("划词翻译、输入框原位翻译、多源对比、本地 OCR 与截图标注。"),
            UiKit.Row(8,
                UiKit.Text("GitHub 仓库", 12.5, "Text"),
                SmallButton("打开仓库 ↗", () => OpenUrl(UpdateCheckService.RepositoryUrl), "GhostBtn")),
            Hint("配置文件：" + SettingsService.Instance.ConfigPath));

        Section(page, "更新",
            Check("启动后自动检查更新", S.CheckUpdatesOnStart, on => S.CheckUpdatesOnStart = on,
                "每天最多静默检查一次 GitHub Release，不自动下载或覆盖程序"),
            BuildUpdateRow(ver));

        Section(page, "配置备份与迁移",
            Hint("默认导出自动脱敏（不含密钥与敏感词）；完整迁移可用口令加密导出。"),
            UiKit.Row(8,
                SmallButton("导出配置（脱敏）", ExportSanitizedSettings),
                SmallButton("加密导出（含密钥）", ExportEncryptedSettings),
                SmallButton("导入配置", ImportSettings)));

        Section(page, "维护",
            UiKit.Row(8,
                SmallButton("打开日志文件", () =>
                {
                    if (System.IO.File.Exists(Log.Path)) OpenUrl(Log.Path);
                    else Toast("还没有日志");
                }),
                SmallButton("重置为默认设置", ResetAll, "OutlineBtn")));

        return page;
    }

    UIElement BuildUpdateRow(string currentVersion)
    {
        var box = new StackPanel();
        var status = UiKit.Text($"当前版本 v{currentVersion}", 12, "TextDim");
        status.TextTrimming = TextTrimming.CharacterEllipsis;
        var openRelease = SmallButton("前往 Release 下载 ↗", () =>
            OpenUrl(_lastUpdateResult?.ReleaseUrl ?? UpdateCheckService.ReleasesPageUrl), "PrimaryBtn");
        openRelease.Visibility = Visibility.Collapsed;

        var summaryText = UiKit.Text("", 11.5, "TextDim", wrap: true);
        summaryText.LineHeight = 17;
        var summaryBox = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 10, 8),
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed,
            Child = summaryText,
        };
        summaryBox.SetResourceReference(Border.BackgroundProperty, "BgAlt");
        summaryBox.SetResourceReference(Border.BorderBrushProperty, "Border");

        void RenderResult(UpdateCheckResult r)
        {
            if (!r.Ok)
            {
                status.Text = r.Error ?? "检查更新失败";
                status.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
                openRelease.Visibility = Visibility.Collapsed;
                summaryBox.Visibility = Visibility.Collapsed;
                return;
            }
            if (r.HasUpdate)
            {
                status.Text = $"发现新版本 {r.LatestVersion}（当前 v{r.CurrentVersion}）";
                status.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
                openRelease.Visibility = Visibility.Visible;
                if (!string.IsNullOrWhiteSpace(r.Summary))
                {
                    summaryText.Text = r.Summary;
                    summaryBox.Visibility = Visibility.Visible;
                }
                else summaryBox.Visibility = Visibility.Collapsed;
            }
            else
            {
                status.Text = $"已是最新版本（{r.LatestVersion}）";
                status.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
                openRelease.Visibility = Visibility.Collapsed;
                summaryBox.Visibility = Visibility.Collapsed;
            }
        }

        Button checkBtn = null!;
        checkBtn = SmallButton("检查更新", async () =>
        {
            checkBtn.IsEnabled = false;
            status.Text = "正在检查 GitHub Release…";
            status.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
            try
            {
                var r = await UpdateCheckService.CheckAsync(currentVersion);
                _lastUpdateResult = r;
                if (r.Ok)
                {
                    S.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
                    SettingsService.Instance.Save();
                }
                RenderResult(r);
            }
            finally { checkBtn.IsEnabled = true; }
        });
        checkBtn.Name = "CheckUpdatesButton";

        if (_lastUpdateResult is not null) RenderResult(_lastUpdateResult);

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        UiKit.SetGrid(checkBtn, col: 0);
        row.Children.Add(checkBtn);

        status.Margin = new Thickness(10, 0, 8, 0);
        UiKit.SetGrid(status, col: 1);
        row.Children.Add(status);

        UiKit.SetGrid(openRelease, col: 2);
        row.Children.Add(openRelease);

        box.Children.Add(row);
        box.Children.Add(summaryBox);
        return box;
    }

    void ExportSanitizedSettings()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出配置（脱敏）",
            FileName = $"flashtrans-settings-{DateTime.Now:yyyyMMdd}.json",
            Filter = "闪译配置备份 (*.json)|*.json|所有文件 (*.*)|*.*",
            DefaultExt = ".json",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var json = SettingsBackupService.ExportSanitized(S);
            System.IO.File.WriteAllText(dlg.FileName, json);
            Toast("已导出脱敏配置（不含 API 密钥与敏感词）");
        }
        catch (Exception ex) { Toast("导出失败：" + ex.Message); }
    }

    void ExportEncryptedSettings()
    {
        var passphrase = AppDialog.PromptPassword(
            this,
            "加密导出完整配置",
            "请设置备份口令。导出的文件包含 API 密钥与自定义敏感词，并使用 AES-256-GCM 加密保护。",
            requireConfirm: true,
            okText: "继续导出",
            detail: "请牢记此口令；口令丢失将无法恢复加密备份。");
        if (passphrase is null) return;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "加密导出完整配置（含密钥）",
            FileName = $"flashtrans-backup-encrypted-{DateTime.Now:yyyyMMdd}.json",
            Filter = "闪译配置备份 (*.json)|*.json|所有文件 (*.*)|*.*",
            DefaultExt = ".json",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var json = SettingsBackupService.ExportEncrypted(S, passphrase);
            System.IO.File.WriteAllText(dlg.FileName, json);
            Toast("已导出加密完整配置");
        }
        catch (Exception ex) { Toast("加密导出失败：" + ex.Message); }
    }

    void ImportSettings()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "导入配置备份",
            Filter = "闪译配置备份 (*.json)|*.json|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var infoFile = new System.IO.FileInfo(dlg.FileName);
            if (infoFile.Length > 4 * 1024 * 1024)
                throw new InvalidOperationException("备份文件过大（超过 4 MB），请确认选择的是闪译配置备份文件。");
            var json = System.IO.File.ReadAllText(dlg.FileName);
            var info = SettingsBackupService.Inspect(json);
            string? passphrase = null;
            if (info.IsEncrypted)
            {
                passphrase = AppDialog.PromptPassword(
                    this,
                    "输入备份口令",
                    "该备份文件已使用口令加密，请输入导出时设置的口令以解密导入。",
                    requireConfirm: false,
                    okText: "解密并导入");
                if (passphrase is null) return;
            }

            var parsed = SettingsBackupService.ParseForImport(json, S, passphrase);
            var detail = parsed.WasSanitized
                ? (parsed.PreservedSecretCount > 0
                    ? $"脱敏备份将保留本机已有的 {parsed.PreservedSecretCount} 项密钥或敏感词配置。"
                    : "脱敏备份不含 API 密钥，导入后可按需重新填写。")
                : "完整加密备份将覆盖当前的翻译源、密钥、快捷键与外观设置。";

            if (!AppDialog.Confirm(this, "确认导入配置",
                    $"确定导入来自 v{(string.IsNullOrWhiteSpace(info.AppVersion) ? "未知" : info.AppVersion)} 的配置备份吗？",
                    okText: "导入", tone: DialogTone.Warning, detail: detail))
                return;

            if (!SettingsService.Instance.ApplyTransactional(parsed.Settings, out var saveError))
            {
                Toast(saveError ?? "导入保存失败，已自动回滚");
                return;
            }

            _pageHost.Content = BuildAboutPage();
            Toast(parsed.WasEncrypted ? "已导入完整加密配置" : "已导入配置备份");
        }
        catch (Exception ex)
        {
            AppDialog.Info(this, "导入失败", ex.Message, tone: DialogTone.Warning);
        }
    }

    void ResetAll()
    {
        if (!AppDialog.Confirm(this, "重置为默认设置",
                "所有设置都会回到初始状态，确定吗？",
                okText: "重置", tone: DialogTone.Danger,
                detail: "已配置的翻译源、API 密钥、快捷键、外观偏好全部清空，无法撤销。"))
            return;

        SettingsService.Instance.Apply(AppSettings.CreateDefault());
        _pageHost.Content = BuildAboutPage();
        Toast("已恢复默认设置");
    }
}
