using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using FlashTrans.Core;

namespace FlashTrans.Services;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    // 窗口位置未设置时是 NaN，得允许写成 "NaN"
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(DesktopShelfRecord))]
[JsonSerializable(typeof(SettingsBackupEnvelope))]
internal partial class SettingsJson : JsonSerializerContext;

/// <summary>设置读写。支持便携模式（exe 同目录放 portable.txt）。密钥用 DPAPI 加密。</summary>
public sealed class SettingsService
{
    public static SettingsService Instance { get; } = new();

    public AppSettings Current { get; private set; } = new();
    public string ConfigDir { get; }
    public string ConfigPath => Path.Combine(ConfigDir, "settings.json");
    public string? LastSaveError { get; private set; }

    public event Action<AppSettings>? Changed;

    SettingsService()
    {
        var exeDir = AppContext.BaseDirectory;
        var portable = File.Exists(Path.Combine(exeDir, "portable.txt"));
        ConfigDir = portable
            ? Path.Combine(exeDir, "data")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FlashTrans");
    }

    public void Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var s = JsonSerializer.Deserialize(json, SettingsJson.Default.AppSettings);
                if (s is not null)
                {
                    Decrypt(s);
                    var migrated = Migrate(s);
                    Normalize(s);
                    Current = s;
                    if (migrated) Save();   // 迁移结果落盘，否则每次启动都要再补一遍
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("设置读取失败，使用默认值：" + ex.Message);
            TryBackupBroken();
        }
        Current = AppSettings.CreateDefault();
        Save();
    }

    public bool Save()
    {
        LastSaveError = null;
        try
        {
            Directory.CreateDirectory(ConfigDir);
            // 加密副本，不影响内存中的明文
            var copy = JsonSerializer.Deserialize(
                JsonSerializer.Serialize(Current, SettingsJson.Default.AppSettings),
                SettingsJson.Default.AppSettings)!;
            copy.CaptureRedactionKeywordsLocked = Current.CaptureRedactionKeywordsLocked;
            Encrypt(copy);
            var tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(copy, SettingsJson.Default.AppSettings));
            File.Move(tmp, ConfigPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            LastSaveError = "设置保存失败：" + ex.Message;
            Log.Warn(LastSaveError);
            return false;
        }
    }

    /// <summary>提交修改并广播（设置窗口点确定时调用）。</summary>
    public void Apply(AppSettings s)
    {
        Normalize(s);
        Current = s;
        Save();
        Net.Configure(string.IsNullOrWhiteSpace(s.Proxy) ? null : s.Proxy);
        Changed?.Invoke(s);
    }

    /// <summary>事务式应用新配置（导入备份用）：落盘失败时完整回滚到原配置。</summary>
    public bool ApplyTransactional(AppSettings s, out string? error)
    {
        var previous = Current;
        Normalize(s);
        Current = s;
        if (!Save())
        {
            error = LastSaveError ?? "设置保存失败";
            Current = previous;
            return false;
        }
        error = null;
        Net.Configure(string.IsNullOrWhiteSpace(s.Proxy) ? null : s.Proxy);
        Changed?.Invoke(s);
        return true;
    }

    /// <summary>只改了几个字段（比如语言/置顶），保存并广播。</summary>
    public void Touch()
    {
        Save();
        // 代理也得跟着走一遍。以前只有 Apply 会重配，而设置页每一处改动走的都是 Touch，
        // 于是「代理」那一栏填完关掉窗口，得重启才生效。Configure 在代理没变时直接返回，
        // 不会把预热好的连接白丢掉。
        Net.Configure(string.IsNullOrWhiteSpace(Current.Proxy) ? null : Current.Proxy);
        Changed?.Invoke(Current);
    }

    /// <summary>
    /// 老配置补上新增的默认源。改了返回 true。
    /// 不这么做的话，新增的免费源只有全新安装的人能看到，老用户升级后压根不知道它存在
    /// —— 而 CreateDefault 只在配置不存在时才跑。
    /// </summary>
    public static bool Migrate(AppSettings s)
    {
        var changed = false;

        // v1 -> v2：加上腾讯交互翻译（免费、无需 Key、国内直连）
        if (s.Version < 2)
        {
            if (s.Providers.All(p => p.Kind != ProviderKind.TranSmart))
            {
                var cfg = ProviderConfig.Create(ProviderKind.TranSmart);
                // 插在最后一个免费源后面，别打乱用户自己排的顺序，也别抢主用源
                var at = s.Providers.FindLastIndex(p => !ProviderMeta.Get(p.Kind).NeedsKey);
                s.Providers.Insert(at < 0 ? s.Providers.Count : at + 1, cfg);
                Log.Warn("配置迁移：已添加「腾讯交互翻译（免费）」");
            }
            s.Version = 2;
            changed = true;
        }

        // v2 -> v3：文字标注的字号从画笔粗细里独立出来。
        // 不补这一段的话老用户升上来会发现文字标注忽然换了一号大小——
        // 他们的粗细是 3（字号 15），而新字段的默认值是 20。
        if (s.Version < 3)
        {
            s.CaptureFontSize = CaptureLimits.FontSizeForWidth(s.CapturePenWidth);
            s.Version = 3;
            changed = true;
        }

        // v3 -> v4：开机自启改成以 settings.json 为准，注册表只是它的投影。
        // 这个字段以前写进去就没人读过，所以老配置里它可能是 false 而 Run 项已经有了。
        // 不认这一条的话，升上来第一次启动就会把用户勾过的开机自启当成「没开」删掉。
        if (s.Version < 4)
        {
            if (!s.RunAtStartup && StartupService.IsRegistered())
            {
                s.RunAtStartup = true;
                Log.Warn("配置迁移：注册表里已有开机自启项，记进配置");
            }
            s.Version = 4;
            changed = true;
        }

        // v4 -> v5：新增双语对照的原文显示开关，老配置保持原来的显示行为。
        if (s.Version < 5)
        {
            s.HideBilingualSource = false;
            s.Version = 5;
            changed = true;
        }

        // v5 -> v6：截图热键从 Ctrl+Alt+A 改成更顺手的 F1。
        // 只迁移旧默认值；已经自己改过热键的用户不被打扰。
        if (s.Version < 6)
        {
            if (string.Equals(s.HkCaptureOcr, "Ctrl+Alt+A", StringComparison.OrdinalIgnoreCase))
                s.HkCaptureOcr = "F1";
            s.Version = 6;
            changed = true;
        }

        if (s.Version < 7)
        {
            // 新字段缺失时由模型默认值落到源目录，不猜测用户想要的输出位置。
            s.DocumentOutputDirectory ??= "";
            s.Version = 7;
            changed = true;
        }
        if (s.Version < 8)
        {
            // 不覆盖可能已存在的选择；空值保持旧版首次打开时沿用主窗口语言的行为。
            s.DocumentTargetLang ??= "";
            s.Version = 8;
            changed = true;
        }
        if (s.Version < 9)
        {
            if (s.DocumentBatchCharacters is < DocumentTranslation.MinBatchCharacters or > DocumentTranslation.MaxBatchCharacters)
                s.DocumentBatchCharacters = DocumentTranslation.DefaultBatchCharacters;
            if (s.DocumentRequestDelayMs is < 0 or > DocumentTranslation.MaxRequestDelayMs)
                s.DocumentRequestDelayMs = DocumentTranslation.DefaultRequestDelayMs;
            if (s.DocumentTimeoutSeconds is < DocumentTranslation.MinTimeoutSeconds or > DocumentTranslation.MaxTimeoutSeconds)
                s.DocumentTimeoutSeconds = DocumentTranslation.DefaultTimeoutSeconds;
            s.Version = 9;
            changed = true;
        }
        if (s.Version < 10)
        {
            s.ExcludedApplications ??= [];
            s.DocumentGlossaryPath ??= "";
            s.Version = 10;
            changed = true;
        }
        if (s.Version < 11)
        {
            // 新增的默认组合键遇到旧配置自定义键时，旧功能优先；用户仍可从托盘进入。
            // v18/v19 的新键还没迁移，不能反过来让旧快速启动键为它们让位。
            var longShotHotkey = s.LongShotToggleHotkey;
            var inputHotkey = s.HkInputTranslate;
            s.LongShotToggleHotkey = "";
            s.HkInputTranslate = "";
            var conflict = Interop.HotkeyManager.FindConflict(s, Interop.HotkeyAction.QuickLaunch, s.HkQuickLaunch);
            s.LongShotToggleHotkey = longShotHotkey;
            s.HkInputTranslate = inputHotkey;
            if (conflict is not null)
                s.HkQuickLaunch = "";
            s.Version = 11;
            changed = true;
        }
        if (s.Version < 12)
        {
            // 升级后不擅自打开桌面窗口；缺少字段时沿用默认关闭。
            s.DesktopShelf ??= new();
            s.Version = 12;
            changed = true;
        }
        if (s.Version < 13)
        {
            // 缺少开关的旧配置也保持关闭；旧收纳入口只改数据结构，不自动移动用户文件。
            s.Version = 13;
            changed = true;
        }
        if (s.Version < 14)
        {
            // 收纳窗改为可以有多个：旧的单窗口字段由 Normalize 并入第一个收纳窗，这里只让新结构立即落盘。
            s.Version = 14;
            changed = true;
        }
        if (s.Version < 15)
        {
            // v14 -> v15：加入无需 Key 的 B 站 Index-Translate 源，保留用户自己的源顺序和主用源。
            if (s.Providers.All(p => p.Kind != ProviderKind.Bilibili))
            {
                var cfg = ProviderConfig.Create(ProviderKind.Bilibili);
                var at = s.Providers.FindLastIndex(p => !ProviderMeta.Get(p.Kind).NeedsKey);
                s.Providers.Insert(at < 0 ? s.Providers.Count : at + 1, cfg);
                Log.Warn("配置迁移：已添加「B站翻译（免费）」");
            }
            s.Version = 15;
            changed = true;
        }
        if (s.Version < 16)
        {
            // 缺失的预览尺寸由模型默认值补齐；迁移只标记落盘，不覆盖已有尺寸。
            s.Version = 16;
            changed = true;
        }
        if (s.Version < 17)
        {
            // 缺失的管理员自启开关默认关闭，不因升级改变原来的运行权限。
            s.Version = 17;
            changed = true;
        }
        if (s.Version < 18)
        {
            // 缺失字段由模型默认值补齐，保留已经保存过的滚动和预览选择。
            var inputHotkey = s.HkInputTranslate;
            s.HkInputTranslate = "";
            s.LongShotToggleHotkey ??= LongShotService.DefaultToggleHotkey;
            if (Interop.HotkeyManager.FindConflict(s, Interop.HotkeyAction.LongShotToggle, s.LongShotToggleHotkey) is not null)
                s.LongShotToggleHotkey = "";
            s.HkInputTranslate = inputHotkey;
            s.Version = 18;
            changed = true;
        }
        if (s.Version < 19)
        {
            // v18 -> v19：新增输入框原位翻译快捷键与低频更新检查开关；
            // 旧配置若已占用相同键位，让旧功能优先。
            s.HkInputTranslate ??= "Ctrl+Alt+T";
            if (Interop.HotkeyManager.FindConflict(s, Interop.HotkeyAction.InputTranslate, s.HkInputTranslate) is not null)
                s.HkInputTranslate = "";
            s.InputTranslateTargetLang ??= "";
            s.InputTranslateProviderId ??= "";
            s.Version = 19;
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// 把配置里的数值夹回可用范围，缺的补上。
    /// 公开是为了能单独验：工具条上能调到的范围必须跟这儿夹的一致，
    /// 不然用户调好的值下次启动会被悄悄改回去。
    /// </summary>
    public static void Normalize(AppSettings s)
    {
        s.QuickLaunchItems = QuickLaunchService.Normalize(s.QuickLaunchItems);
        s.DesktopShelf ??= new();
        DesktopShelfService.Normalize(s.DesktopShelf);
        s.HkQuickLaunch ??= "";
        s.HkInputTranslate ??= "";
        s.InputTranslateProviderId ??= "";
        s.InputTranslateTargetLang = Languages.All.FirstOrDefault(l =>
            string.Equals(l.Code, s.InputTranslateTargetLang?.Trim(), StringComparison.OrdinalIgnoreCase))?.Code ?? "";
        s.ExcludedApplications = Interop.ApplicationExclusions.Normalize(s.ExcludedApplications);
        s.DocumentProviderId ??= "";
        s.DocumentSourceLang = string.Equals(s.DocumentSourceLang?.Trim(), Languages.Auto, StringComparison.OrdinalIgnoreCase)
            ? Languages.Auto : Languages.All.FirstOrDefault(l =>
                string.Equals(l.Code, s.DocumentSourceLang?.Trim(), StringComparison.OrdinalIgnoreCase))?.Code ?? "";
        s.DocumentGlossaryPath = (s.DocumentGlossaryPath ?? "").Trim();
        if (s.DocumentGlossaryPath.Length > 0 && !Path.IsPathFullyQualified(s.DocumentGlossaryPath)) s.DocumentGlossaryPath = "";
        s.DocumentTargetLang = Languages.All.FirstOrDefault(l =>
            string.Equals(l.Code, s.DocumentTargetLang?.Trim(), StringComparison.OrdinalIgnoreCase))?.Code ?? "";
        if (s.DocumentBatchCharacters is < DocumentTranslation.MinBatchCharacters or > DocumentTranslation.MaxBatchCharacters)
            s.DocumentBatchCharacters = DocumentTranslation.DefaultBatchCharacters;
        if (s.DocumentRequestDelayMs is < 0 or > DocumentTranslation.MaxRequestDelayMs)
            s.DocumentRequestDelayMs = DocumentTranslation.DefaultRequestDelayMs;
        if (s.DocumentTimeoutSeconds is < DocumentTranslation.MinTimeoutSeconds or > DocumentTranslation.MaxTimeoutSeconds)
            s.DocumentTimeoutSeconds = DocumentTranslation.DefaultTimeoutSeconds;
        s.DocumentOutputDirectory = (s.DocumentOutputDirectory ?? "").Trim();
        if (s.DocumentOutputDirectory.Length > 0 && !Path.IsPathFullyQualified(s.DocumentOutputDirectory))
            s.DocumentOutputDirectory = "";
        if (s.Providers.Count == 0) s.Providers.AddRange(AppSettings.CreateDefault().Providers);
        foreach (var p in s.Providers)
        {
            if (string.IsNullOrWhiteSpace(p.Id)) p.Id = Guid.NewGuid().ToString("N")[..8];
            if (p.TimeoutMs is < 1000 or > 120000) p.TimeoutMs = 6000;
        }
        // Id 去重
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in s.Providers)
            if (!seen.Add(p.Id)) p.Id = Guid.NewGuid().ToString("N")[..8];

        if (s.Find(s.PrimaryProviderId) is null)
            s.PrimaryProviderId = s.EnabledProviders.FirstOrDefault()?.Id ?? s.Providers[0].Id;

        if (s.MultiTargets.Count == 0) s.MultiTargets = [s.TargetLang];
        if (string.IsNullOrWhiteSpace(s.TargetLang)) s.TargetLang = "zh-CN";
        s.FontSize = Math.Clamp(s.FontSize, 10, 28);
        s.Opacity = Math.Clamp(s.Opacity, 0.4, 1.0);
        s.MaxParallel = Math.Clamp(s.MaxParallel, 1, 16);
        s.PopupWidth = Math.Clamp(s.PopupWidth, 260, 900);
        // 上限放到 2400 是为了 4K / 竖屏；实际显示时 PopupWindow 还会按当前屏幕的工作区收一次，
        // 所以这里夹得比设置页的滑块宽，不会把用户调好的值悄悄改小。
        s.PopupMaxHeight = Math.Clamp(s.PopupMaxHeight, 180, 2400);
        s.WinWidth = Math.Clamp(s.WinWidth, 380, 2400);
        s.WinHeight = Math.Clamp(s.WinHeight, 260, 1800);
        s.OcrResultWidth = NormalizeOcrResultDimension(s.OcrResultWidth, 520, 360, 2400);
        s.OcrResultHeight = NormalizeOcrResultDimension(s.OcrResultHeight, 360, 220, 1800);
        if (!Enum.IsDefined(s.Theme)) s.Theme = AppTheme.Dark;
        if (!Enum.IsDefined(s.OcrTranslateView)) s.OcrTranslateView = OcrTranslateViewMode.Overlay;
        s.LongShotPreviewWidth = double.IsFinite(s.LongShotPreviewWidth) ? Math.Clamp(s.LongShotPreviewWidth, 360, 3840) : 720;
        s.LongShotPreviewHeight = double.IsFinite(s.LongShotPreviewHeight) ? Math.Clamp(s.LongShotPreviewHeight, 320, 2160) : 660;
        var longShotHotkey = Interop.HotkeySpec.Parse(s.LongShotToggleHotkey);
        s.LongShotToggleHotkey = longShotHotkey.IsValidGlobal ? longShotHotkey.ToString() : "";
        s.LongShotScrollIntervalMs = LongShotService.ClampScrollIntervalMs(s.LongShotScrollIntervalMs);
        s.LongShotMaxHeight = LongShotService.ClampMaxHeight(s.LongShotMaxHeight);
        s.TypeDelayMs = Math.Clamp(s.TypeDelayMs, AppSettings.MinTypeDelayMs, AppSettings.MaxTypeDelayMs);
        s.CacheSize = Math.Clamp(s.CacheSize, 0, 20000);
        s.CacheTtlHours = Math.Clamp(s.CacheTtlHours, 1, 168);
        // 工具条上能调到的范围就是这儿夹的范围，两边必须一致，
        // 否则用户在工具条上调好的值下次启动会被悄悄改回去。
        s.CapturePenWidth = CaptureLimits.ClampPenWidth(s.CapturePenWidth);
        s.CaptureFontSize = CaptureLimits.ClampFontSize(s.CaptureFontSize);
        s.CaptureMosaicBlock = CaptureLimits.ClampMosaicBlock(s.CaptureMosaicBlock);
        s.CaptureRedactionKeywords ??= "";
        s.RecordFps = RecordService.ClampFps(s.RecordFps);
        s.RecordMaxSeconds = RecordService.ClampSeconds(s.RecordMaxSeconds);
    }

    static double NormalizeOcrResultDimension(double value, double fallback, double min, double max)
        => double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    static void Encrypt(AppSettings s)
    {
        if (!s.CaptureRedactionKeywordsLocked)
            s.CaptureRedactionKeywords = ProtectRedactionKeywords(s.CaptureRedactionKeywords);
        foreach (var p in s.Providers)
            foreach (var key in p.Options.Keys.ToList())
                if (ProviderMeta.IsSecret(key) && !string.IsNullOrEmpty(p.Options[key]))
                    p.Options[key] = Dpapi.Protect(p.Options[key]);
    }

    static void Decrypt(AppSettings s)
    {
        var storedKeywords = s.CaptureRedactionKeywords;
        s.CaptureRedactionKeywords = UnprotectRedactionKeywords(storedKeywords);
        s.CaptureRedactionKeywordsLocked = storedKeywords?.StartsWith("dpapi:", StringComparison.Ordinal) == true
            && s.CaptureRedactionKeywords == storedKeywords;
        foreach (var p in s.Providers)
            foreach (var key in p.Options.Keys.ToList())
                if (ProviderMeta.IsSecret(key) && !string.IsNullOrEmpty(p.Options[key]))
                    p.Options[key] = Dpapi.Unprotect(p.Options[key]);
    }

    internal static string ProtectRedactionKeywords(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var encrypted = Dpapi.Protect(JsonSerializer.Serialize(text));
        // 原有 Protect 有明文回退；关键词可能包含秘密，必须拒绝这个回退且不覆盖旧配置。
        if (!encrypted.StartsWith("dpapi:", StringComparison.Ordinal))
            throw new InvalidOperationException("自定义打码关键词加密失败，未保存设置。");
        return encrypted;
    }

    internal static string UnprotectRedactionKeywords(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        if (!stored.StartsWith("dpapi:", StringComparison.Ordinal)) return stored;
        try
        {
            return JsonSerializer.Deserialize<string>(Dpapi.Unprotect(stored)) ?? stored;
        }
        catch
        {
            // 保留不可读密文，检测时明确报错。不能静默清空规则，也不损坏其他设置。
            return stored;
        }
    }

    void TryBackupBroken()
    {
        try
        {
            if (File.Exists(ConfigPath))
                File.Move(ConfigPath, ConfigPath + ".bad", overwrite: true);
        }
        catch { /* ignore */ }
    }
}
