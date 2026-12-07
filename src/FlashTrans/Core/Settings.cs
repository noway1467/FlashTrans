using System.Text.Json.Serialization;
using FlashTrans.Services;

namespace FlashTrans.Core;

[JsonConverter(typeof(JsonStringEnumConverter<SelectionMode>))]
public enum SelectionMode { Off, Icon, Direct }

[JsonConverter(typeof(JsonStringEnumConverter<AppTheme>))]
public enum AppTheme { Dark, Light, System }

[JsonConverter(typeof(JsonStringEnumConverter<PopupPlace>))]
public enum PopupPlace { NearMouse, ScreenCenter, RememberLast }

[JsonConverter(typeof(JsonStringEnumConverter<OcrTranslateViewMode>))]
public enum OcrTranslateViewMode { Overlay, Text }

/// <summary>截图选好之后对这块图做什么。</summary>
public enum CaptureAction
{
    /// <summary>什么都不做（取消）。</summary>
    None,
    Copy,
    Save,
    /// <summary>把这块图钉到屏幕上继续看。</summary>
    Pin,
    /// <summary>识别文字，送进主窗口。</summary>
    Ocr,
    /// <summary>识别文字并翻译。</summary>
    OcrTranslate,
    /// <summary>识别文字后直接复制。只给截图工具快捷键使用，不出现在默认动作列表。</summary>
    OcrCopy,
}

/// <summary>录制出来的动图存成什么格式。</summary>
public enum RecordFormat
{
    /// <summary>
    /// 动图 WebP。同样画面比 GIF 小一个数量级，而且不会被砍成 256 色——
    /// 录代码、录界面时 GIF 的色阶断层很明显。
    /// 代价是要有 img2webp.exe，WPF/WIC 里根本没有 WebP 编码器（见 AnimEncoder）。
    /// 找不到那个程序时自动退回 Gif，不会让用户白录一遍。
    /// </summary>
    Webp,
    /// <summary>动图 GIF。谁都打得开，而且自己就能编，不依赖外部程序。</summary>
    Gif,
    /// <summary>
    /// MP4（H.264）。真正的视频：能拖进度条，微信、飞书、剪辑软件都吃这个格式。
    /// 体积跟 WebP 同一量级（实测 640×480 那档略大一点），比 GIF 小一个数量级。
    /// 代价是不能像动图那样在聊天窗口和网页里自动循环播。
    /// 编码器用系统自带的那个（Media Foundation），一个字节都不用随包带。
    /// 精简版系统上可能没有，那时候自动退回 WebP。
    /// </summary>
    Mp4,
}

public class QuickLaunchEntry
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool IsFolder { get; set; }
    /// <summary>只用于搜索结果排序，不改变用户手动排好的默认顺序。</summary>
    public int LaunchCount { get; set; }
    public DateTimeOffset? LastLaunched { get; set; }
    public DateTimeOffset? AddedAt { get; set; }
}

public sealed class AppSettings
{
    /// <summary>配置结构版本，用于升级时补默认值，见 SettingsService.Migrate。</summary>
    public int Version { get; set; } = CurrentVersion;

    /// <summary>加新的默认源/字段时 +1，并在 Migrate 里补一段。</summary>
    public const int CurrentVersion = 19;

    // 只保存用户选择的路径，不扫描磁盘或自动收集已安装程序。
    public List<QuickLaunchEntry> QuickLaunchItems { get; set; } = [];
    public bool QuickLaunchEnabled { get; set; }
    public DesktopShelfSettings DesktopShelf { get; set; } = new();

    // ------- 文件翻译 -------
    /// <summary>空字符串表示源文件目录；只保存用户显式设为默认的目录。</summary>
    public string DocumentOutputDirectory { get; set; } = "";
    /// <summary>文件翻译独立记住目标语言；尚未选择时沿用主窗口的目标语言。</summary>
    public string DocumentTargetLang { get; set; } = "";
    public string DocumentSourceLang { get; set; } = "";
    public string DocumentProviderId { get; set; } = "";
    /// <summary>进度正文使用当前 Windows 账户加密，只有显式开启时写盘。</summary>
    public bool DocumentRememberProgress { get; set; }
    public bool DocumentBilingualOutput { get; set; }
    public string DocumentGlossaryPath { get; set; } = "";
    /// <summary>每批原文上限；AI 接口可调低，减少上下文和输出超限。</summary>
    public int DocumentBatchCharacters { get; set; } = 600;
    /// <summary>相邻批次的请求间隔，用于降低频繁调用触发的限流。</summary>
    public int DocumentRequestDelayMs { get; set; } = 200;
    /// <summary>文件翻译单批请求超时，独立于翻译源的普通划词超时。</summary>
    public int DocumentTimeoutSeconds { get; set; } = 180;

    // ------- 翻译源 -------
    public List<ProviderConfig> Providers { get; set; } = [];
    /// <summary>主用源 Id（标签页默认选中）。空则用第一个可用源。</summary>
    public string PrimaryProviderId { get; set; } = "";
    /// <summary>失败自动切换到下一个可用源。</summary>
    public bool AutoFallback { get; set; } = true;
    /// <summary>「聚合」标签页同时请求所有已启用源。</summary>
    public bool AggregateTab { get; set; } = true;
    public int MaxParallel { get; set; } = 6;

    // ------- 语言 -------
    public string SourceLang { get; set; } = Languages.Auto;
    public string TargetLang { get; set; } = "zh-CN";
    /// <summary>源文是中文时改译成该语言（中↔外自动互译）。</summary>
    public string SecondaryTarget { get; set; } = "en";
    public bool AutoSwapSameLang { get; set; } = true;
    /// <summary>同时翻译成多个语言。</summary>
    public bool MultiTargetEnabled { get; set; }
    public List<string> MultiTargets { get; set; } = ["zh-CN", "en", "ja"];
    /// <summary>常用语言，显示在语言菜单顶部。</summary>
    public List<string> FavoriteLangs { get; set; } = ["zh-CN", "en", "ja", "ko", "fr", "de", "ru", "es"];

    // ------- 显示 -------
    /// <summary>多源结果按窗口宽度自动分列；旧配置缺少此字段时仍使用单列列表。</summary>
    public bool MultiColumnResults { get; set; } = false;
    public bool Bilingual { get; set; }
    /// <summary>逐段对齐翻译（双语对照更整齐，请求略慢）。</summary>
    public bool BilingualByParagraph { get; set; } = true;
    /// <summary>双语对照时隐藏原文，只显示译文和复制原文按钮。</summary>
    public bool HideBilingualSource { get; set; }
    public AppTheme Theme { get; set; } = AppTheme.Dark;
    public string AccentColor { get; set; } = "#4C8DFF";
    public double FontSize { get; set; } = 14;
    public string FontFamily { get; set; } = "";
    public bool Compact { get; set; } = true;
    public double Opacity { get; set; } = 1.0;
    public bool ShowLatency { get; set; } = true;

    // ------- 主窗口 -------
    public double WinLeft { get; set; } = double.NaN;
    public double WinTop { get; set; } = double.NaN;
    public double WinWidth { get; set; } = 560;
    public double WinHeight { get; set; } = 460;
    public bool AlwaysOnTop { get; set; }
    public bool CloseToTray { get; set; } = true;
    public bool StartMinimized { get; set; } = true;
    public bool RunAtStartup { get; set; }
    /// <summary>默认普通权限；仅用户明确开启后配置管理员登录任务。</summary>
    public bool StartupAsAdmin { get; set; }
    public bool TranslateOnType { get; set; } = true;
    // 550ms 太肉：打完最后一个字还要干等半秒多才开始请求。300ms 够滤掉连续击键，
    // 又不会让人觉得卡。真正的耗时在网络那边，防抖不该再叠一大截。
    public int TypeDelayMs { get; set; } = 300;
    /// <summary>
    /// 输入停顿延迟的可选范围。设置页的输入框和 SettingsService.Normalize 必须用同一对值，
    /// 各写一遍的话（曾经是 120 对 150）用户填的数字下次启动会被悄悄改掉。
    /// </summary>
    public const int MinTypeDelayMs = 150;
    public const int MaxTypeDelayMs = 3000;
    public bool EnterToTranslate { get; set; } = true;

    // ------- 划词 / 弹窗 -------
    public SelectionMode SelectionMode { get; set; } = SelectionMode.Icon;
    /// <summary>划词需按住的修饰键：none/ctrl/alt/shift。</summary>
    public string SelectionModifier { get; set; } = "none";
    public bool RestoreClipboard { get; set; } = true;
    public bool MonitorClipboard { get; set; }
    public bool SkipOwnWindow { get; set; } = true;
    public List<string> ExcludedApplications { get; set; } = [];
    public int MaxSelectionChars { get; set; } = 5000;
    public PopupPlace PopupPlace { get; set; } = PopupPlace.NearMouse;
    public double PopupWidth { get; set; } = 420;
    /// <summary>
    /// 弹窗最高多少。源多的时候聚合标签要摆十几段译文，卡得太矮就只能一直滚，
    /// 所以给得比较宽松；真正的天花板是当前屏幕的工作区，由 PopupWindow 现算。
    /// </summary>
    public double PopupMaxHeight { get; set; } = 720;
    /// <summary>「记住上次位置」用；手动调整过大小后也会记下来。</summary>
    public double PopupLeft { get; set; } = double.NaN;
    public double PopupTop { get; set; } = double.NaN;
    public double PopupHeight { get; set; } = double.NaN;
    /// <summary>弹窗里也显示源标签页（关掉更紧凑）。</summary>
    public bool PopupShowTabs { get; set; } = true;
    /// <summary>
    /// 弹窗一直压在所有窗口上面。默认关：弹出时会先置顶保证看得见，
    /// 但焦点一走就让位，否则从任务栏点别的程序时那个窗口起不来。
    /// </summary>
    public bool PopupTopmost { get; set; }
    public bool DoubleCtrlWake { get; set; }

    // ------- 快捷键 -------
    public string HkTranslateSelection { get; set; } = "Ctrl+Alt+Q";
    /// <summary>输入框原位翻译（边写边译）：读取当前选中或整个输入框，悬浮预览后按 Enter 替换。</summary>
    public string HkInputTranslate { get; set; } = "Ctrl+Alt+T";
    public string HkToggleWindow { get; set; } = "Ctrl+Alt+W";
    public string HkTranslateClipboard { get; set; } = "Ctrl+Alt+E";
    public string HkToggleSelection { get; set; } = "Ctrl+Alt+S";
    public string HkNextProvider { get; set; } = "";
    public string HkCaptureOcr { get; set; } = "F1";
    /// <summary>把翻译弹窗临时收起 / 再叫回来（内容留着，不重译）。</summary>
    public string HkTogglePopup { get; set; } = "Ctrl+Alt+H";
    public string HkQuickLaunch { get; set; } = "Ctrl+Alt+Space";

    // ------- 输入框原位翻译 -------
    /// <summary>无选区自动全选时的安全字数上限，防止在长文档/IDE 中误操作整篇。</summary>
    public const int InputTranslateMaxChars = 1500;
    /// <summary>原位翻译独立记忆的目标语言；空字符串表示沿用自动中↔外互译策略。</summary>
    public string InputTranslateTargetLang { get; set; } = "";
    /// <summary>原位翻译独立记忆的翻译源 Id；空字符串表示沿用主用翻译源。</summary>
    public string InputTranslateProviderId { get; set; } = "";

    // ------- 截图 -------
    /// <summary>选好区域按回车（或双击选区）做什么。工具条上每个动作另有自己的快捷键。</summary>
    public CaptureAction CaptureEnterAction { get; set; } = CaptureAction.Copy;
    /// <summary>图片存哪儿。空 = 「图片」文件夹下的 FlashTrans。</summary>
    public string CaptureSaveDir { get; set; } = "";
    /// <summary>点「保存」时弹另存为对话框，而不是直接存进上面那个目录。</summary>
    public bool CaptureSaveAsk { get; set; }
    /// <summary>普通截图选区稳定后自动检测；旧配置和新配置均默认关闭。</summary>
    public bool CaptureAutoRedact { get; set; }
    /// <summary>分号分隔的本地敏感关键词。内存中明文，落盘时 DPAPI 加密。</summary>
    public string CaptureRedactionKeywords { get; set; } = "";
    /// <summary>解密失败的瞬态状态，与用户恰好输入 dpapi: 开头的关键词区分，不写入配置。</summary>
    [JsonIgnore]
    internal bool CaptureRedactionKeywordsLocked { get; set; }
    /// <summary>马赛克格子多大（图的像素）。</summary>
    public int CaptureMosaicBlock { get; set; } = 12;
    /// <summary>画笔粗细，也用于矩形、圆、箭头。</summary>
    public double CapturePenWidth { get; set; } = 3;
    /// <summary>画笔颜色，#RRGGBB。</summary>
    public string CapturePenColor { get; set; } = "#FF3B30";

    // ------- 截图里的文字标注 -------
    // 字号自己一个设置，不再从画笔粗细算：一条细箭头配一行大字是常事，
    // 绑在一起的话想要大字就得先把线也调粗。
    /// <summary>文字标注的字号（DIP，导出时按图的比例放大）。</summary>
    public double CaptureFontSize { get; set; } = 20;
    /// <summary>文字标注加粗。</summary>
    public bool CaptureFontBold { get; set; }
    /// <summary>文字标注用斜体。</summary>
    public bool CaptureFontItalic { get; set; }

    // ------- 长截图 -------
    /// <summary>空字符串关闭会话内的开始/暂停快捷键，不占用用户已有全局键。</summary>
    public string LongShotToggleHotkey { get; set; } = LongShotService.DefaultToggleHotkey;
    public bool LongShotAutoScroll { get; set; }
    public int LongShotScrollIntervalMs { get; set; } = LongShotService.DefaultScrollIntervalMs;
    public int LongShotMaxHeight { get; set; } = LongShotService.DefaultMaxHeight;
    public bool LongShotLivePreview { get; set; } = true;
    public bool LongShotShowPreview { get; set; } = true;
    public bool LongShotPreviewFitWidth { get; set; } = true;
    /// <summary>预览窗口上次的普通窗口尺寸，最大化不覆盖它。</summary>
    public double LongShotPreviewWidth { get; set; } = 720;
    public double LongShotPreviewHeight { get; set; } = 660;

    // ------- 录制动图 -------
    /// <summary>
    /// 每秒录几帧。高帧率会增加临时帧体积，录制器会用有界并行写入尽量跟上。
    /// </summary>
    public int RecordFps { get; set; } = 30;
    /// <summary>
    /// 最长录多少秒，到点自己停。这是给「按了开始就走开」兜底的：
    /// 没有上限的话回来会发现攒了几百兆的临时帧。
    /// </summary>
    public int RecordMaxSeconds { get; set; } = 30;
    public RecordFormat RecordFormat { get; set; } = RecordFormat.Webp;
    /// <summary>
    /// 录制的文件存哪儿。空 = 跟截图放一起（CaptureSaveDir）。
    /// 单独一个设置是因为录屏文件比截图大得多，常有人想把它扔到别的盘。
    /// </summary>
    public string RecordSaveDir { get; set; } = "";
    /// <summary>录制 MP4 时是否录制系统声音（扬声器输出）。</summary>
    public bool RecordAudio { get; set; } = true;

    // ------- 截图工具条上的键 -------
    // 这些是蒙层里的键，不是全局热键，所以允许不带修饰键（蒙层期间没别人抢键盘）。
    // 留空 = 这个功能没有键，只能点工具条。
    public string CkRect { get; set; } = "R";
    public string CkEllipse { get; set; } = "O";
    public string CkArrow { get; set; } = "A";
    public string CkPen { get; set; } = "P";
    public string CkMosaic { get; set; } = "M";
    public string CkRedact { get; set; } = "";
    public string CkAutoRedact { get; set; } = "Ctrl+Shift+M";
    public string CkText { get; set; } = "T";
    public string CkUndo { get; set; } = "Ctrl+Z";
    /// <summary>重做。撤销多按了一下时把那一笔接回来。</summary>
    public string CkRedo { get; set; } = "Ctrl+Y";
    public string CkCopy { get; set; } = "Ctrl+C";
    public string CkSave { get; set; } = "Ctrl+S";
    public string CkOcr { get; set; } = "Ctrl+D";
    public string CkOcrTranslate { get; set; } = "Ctrl+Shift+D";
    /// <summary>把截图钉到屏幕上。</summary>
    public string CkPin { get; set; } = "Ctrl+P";
    public string CkLongShot { get; set; } = "Ctrl+L";
    /// <summary>开始录制动图。</summary>
    public string CkRecord { get; set; } = "Ctrl+R";

    // ------- 截图 OCR -------
    /// <summary>识别语言。空 = 自动探测；RapidOCR 不支持的脚本使用对应已安装系统包。</summary>
    public string OcrLang { get; set; } = "";
    /// <summary>auto = 优先 RapidOCR，缺模型用系统；rapid = 本地模型；两者均按脚本回退。system = 仅系统 OCR。</summary>
    public string OcrEngine { get; set; } = "auto";
    /// <summary>识别结果窗口上次关闭时的宽高。</summary>
    public double OcrResultWidth { get; set; } = 520;
    public double OcrResultHeight { get; set; } = 360;
    /// <summary>识别出的原文同时复制到剪贴板。</summary>
    public bool OcrCopyText { get; set; }
    /// <summary>截图工具里按「识别文字」快捷键后，直接复制结果并结束截图流程。</summary>
    public bool OcrCopyAndClose { get; set; }
    /// <summary>「识字翻译」结果窗默认视图（原图覆层 / 文本对照），记住上次切换偏好。</summary>
    public OcrTranslateViewMode OcrTranslateView { get; set; } = OcrTranslateViewMode.Overlay;

    // ------- 词典 -------
    public bool EudicEnabled { get; set; } = true;
    public string EudicPath { get; set; } = "";
    /// <summary>单词自动展示音标与释义。</summary>
    public bool ShowDictionary { get; set; } = true;

    // ------- 其它 -------
    public bool CacheEnabled { get; set; } = true;
    public int CacheSize { get; set; } = 2000;
    /// <summary>缓存条目存活小时数，过期后自动清理。</summary>
    public int CacheTtlHours { get; set; } = 12;
    public string Proxy { get; set; } = "";
    public bool WarmupOnStart { get; set; } = true;
    /// <summary>可选：启动后低频静默检查 GitHub Release 新版本（最多每天一次，不自动下载）。</summary>
    public bool CheckUpdatesOnStart { get; set; }
    /// <summary>上次自动检查更新的 UTC 时间。</summary>
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }

    public ProviderConfig? Find(string id) => Providers.FirstOrDefault(p => p.Id == id);

    // 算出来的，不是设置项。不排掉的话它会被写进 settings.json：整份翻译源配置
    // （含 DPAPI 加密后的密钥）多存一遍，文件大一倍，读回来时又完全没人要。
    [JsonIgnore]
    public IEnumerable<ProviderConfig> EnabledProviders => Providers.Where(p => p.Enabled);

    public List<string> ResolveTargets()
    {
        if (MultiTargetEnabled && MultiTargets.Count > 0)
            return MultiTargets.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return [TargetLang];
    }

    public static AppSettings CreateDefault()
    {
        var s = new AppSettings();
        s.Providers.Add(ProviderConfig.Create(ProviderKind.GoogleFree));
        s.Providers.Add(ProviderConfig.Create(ProviderKind.BingFree));
        s.Providers.Add(ProviderConfig.Create(ProviderKind.YoudaoFree));
        // 免费、不要 Key、国内直连，默认开着；谷歌在墙内连不上时它顶得住。
        s.Providers.Add(ProviderConfig.Create(ProviderKind.TranSmart));
        s.Providers.Add(ProviderConfig.Create(ProviderKind.Bilibili));
        var deepl = ProviderConfig.Create(ProviderKind.DeepL);
        deepl.Enabled = false;
        s.Providers.Add(deepl);
        var ai = ProviderConfig.Create(ProviderKind.OpenAiCompat, "AI 翻译");
        ai.Enabled = false;
        s.Providers.Add(ai);
        s.PrimaryProviderId = s.Providers[0].Id;
        return s;
    }
}
