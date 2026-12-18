using System.IO;
using FlashTrans.Interop;

namespace FlashTrans.Services;

public static partial class OcrService
{
    // ---- RapidOCR（本地 ONNX 模型）----
    // 模型文件放在 exe 同目录 models\v6\ 下，随发布包分发（Apache-2.0）。
    // tiny 识别词表不含日语假名；保留轻量检测器，识别必须搭配 small 及其原始词表。
    const string RapidModelsRoot = "models";
    const string RapidModelsVersion = "v6";

    static readonly string[] RapidModelFiles =
    [
        "PP-OCRv6_det_tiny.onnx",
        "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
        "PP-OCRv6_rec_small.onnx",
        "ppocrv6_small_dict.txt",
    ];

    static readonly object RapidGate = new();
    static readonly TimeSpan RapidIdleTimeout = TimeSpan.FromSeconds(90);
    static RapidOcrEngine? _rapid;
    static bool _rapidTried;
    static Timer? _rapidIdleTimer;

    /// <summary>RapidOCR 模型文件是否齐全（只查文件，不触发加载）。</summary>
    public static bool RapidModelsPresent
    {
        get
        {
            var dir = RapidModelsDir;
            return dir is not null && RapidModelFiles.All(f => File.Exists(Path.Combine(dir, f)));
        }
    }

    /// <summary>缺了哪些模型文件，给设置页和报错文案用。</summary>
    public static string? RapidModelsHint()
    {
        var dir = RapidModelsDir;
        if (dir is null)
            return $"找不到模型目录：{Path.Combine(AppContext.BaseDirectory, RapidModelsRoot, RapidModelsVersion)}";
        var missing = RapidModelFiles.Where(f => !File.Exists(Path.Combine(dir, f))).ToArray();
        return missing.Length == 0 ? null : $"模型目录缺文件：{string.Join("、", missing)}";
    }

    static string? RapidModelsDir
    {
        get
        {
            var dir = Path.Combine(AppContext.BaseDirectory, RapidModelsRoot, RapidModelsVersion);
            return Directory.Exists(dir) ? dir : null;
        }
    }

    /// <summary>懒加载 RapidOCR。失败记日志返回 null，让调用方回退系统 OCR。</summary>
    static RapidOcrEngine? RapidEngine()
    {
        lock (RapidGate)
        {
            if (_rapidTried)
            {
                if (_rapid is not null) ArmRapidIdleReleaseLocked();
                return _rapid;
            }
            _rapidTried = true;
            var dir = RapidModelsDir;
            if (dir is null) return null;
            try
            {
                _rapid = new RapidOcrEngine(dir);
                ArmRapidIdleReleaseLocked();
            }
            catch (Exception ex)
            {
                Log.Warn("初始化 RapidOCR 失败：" + ex.Message);
            }
            return _rapid;
        }
    }

    static void ArmRapidIdleReleaseLocked()
    {
        _rapidIdleTimer ??= new Timer(_ => ReleaseIdleRapidEngine(), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _rapidIdleTimer.Change(RapidIdleTimeout, Timeout.InfiniteTimeSpan);
    }

    /// <summary>无识字任务时释放 ONNX 模型会话，避免推理完成后长期常驻上百 MB 原生内存。</summary>
    internal static bool ReleaseIdleRapidEngine()
    {
        if (!RapidRecognitionGate.Wait(0)) return false;
        RapidOcrEngine? toDispose = null;
        try
        {
            lock (RapidGate)
            {
                if (_rapid is null) return false;
                toDispose = _rapid;
                _rapid = null;
                _rapidTried = false;
                _rapidIdleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            toDispose.Dispose();
            MemoryTrimmer.RequestTrim();
            return true;
        }
        finally
        {
            RapidRecognitionGate.Release();
        }
    }

    static bool TryWarmupRapidEngine()
    {
        if (!RapidRecognitionGate.Wait(0)) return false;
        try { return RapidEngine() is not null; }
        finally { RapidRecognitionGate.Release(); }
    }

    // 文本提取和打码共用路由，但打码仍用原始检测框，不能从纠偏后的文字猜坐标。
    static async Task<(List<Token>? RapidTokens, string? SystemLanguage)> RouteRecognitionAsync(
        CapturedImage image, string? preferred, string? engine, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var fallbackLanguages = RapidFallbackLanguages(preferred, AvailableLanguages);
        if (SystemFallbackScript(preferred) is not null)
        {
            if (fallbackLanguages.Length == 0)
                throw new InvalidOperationException($"未安装「{DisplayName(preferred!)}」的 Windows OCR 语言包。"
                    + "请在 Windows 设置 → 时间和语言 → 语言选项中安装「光学字符识别」，然后重启闪译；不会改用其他语言包冒充识别。");
            return (null, fallbackLanguages[0]);
        }
        if (string.Equals(engine, "system", StringComparison.OrdinalIgnoreCase)) return (null, preferred);
        var explicitRapid = string.Equals(engine, "rapid", StringComparison.OrdinalIgnoreCase);
        if (!explicitRapid && !RapidModelsPresent)
            return (null, preferred);

        var tokens = await RecognizeRapidTokensAsync(image, ct, throwIfUnavailable: explicitRapid).ConfigureAwait(false);
        if (tokens is null) return (null, preferred);
        if (tokens.Count == 0
            && !explicitRapid
            && IsAvailable
            && image.HasVisibleContent())
            return (null, preferred);
        if (fallbackLanguages.Length == 0) return (tokens, null);

        // Rapid 不认识的文字也可能被误读成非空中文，不能只在空结果时才探测。
        // 只试已安装且不在模型能力内的脚本，每种语言一遍，选中后才跑系统增强通道。
        var maxDimension = (int)NativeOcrEngine.MaxImageDimension;
        if (image.Width > maxDimension || image.Height > maxDimension) return (tokens, null);
        var scaled = image.ScaleUpForOcr(640, 8, maxDimension);
        var language = await ChooseSystemFallbackAsync(ComposeRapidText(tokens), fallbackLanguages,
            async (tag, token) => EngineFor(tag) is { } ocr
                ? await RecognizeBitmapAsync(ocr, scaled, tag, token).ConfigureAwait(false) : "", ct)
            .ConfigureAwait(false);
        return language is not null ? (null, language) : (tokens, null);
    }

    internal static async Task<string?> ChooseSystemFallbackAsync(string rapidText, IEnumerable<string> languages,
        Func<string, CancellationToken, Task<string>> recognize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RecognitionCandidate? best = null;
        foreach (var tag in languages)
        {
            ct.ThrowIfCancellationRequested();
            var text = await recognize(tag, ct).ConfigureAwait(false);
            if (!ShouldUseSystemFallback(rapidText, text, tag)) continue;
            if (best is null || Score(text, tag) > Score(best.Value.Text, best.Value.Language))
                best = new RecognitionCandidate(text, tag);
        }
        ct.ThrowIfCancellationRequested();
        return best?.Language;
    }

    static string ComposeRapidText(List<Token> tokens) =>
        NormalizeOcrText(CleanCandidate(LayoutTokens(tokens, cjk: true, rightToLeft: false)));

    internal static string[] RapidFallbackLanguages(string? preferred, IEnumerable<string> installed)
    {
        var candidates = installed.Where(tag => SystemFallbackScript(tag) is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        if (IsAutomaticLanguage(preferred))
            return candidates.OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase).ToArray();
        var script = SystemFallbackScript(preferred);
        if (script is null) return [];
        return candidates.Where(tag => tag.Split('-')[0].Equals(preferred!.Split('-')[0],
                StringComparison.OrdinalIgnoreCase) && SystemFallbackScript(tag) == script)
            .OrderByDescending(tag => tag.Equals(preferred, StringComparison.OrdinalIgnoreCase))
            .ThenBy(tag => tag, StringComparer.OrdinalIgnoreCase).Take(1).ToArray();
    }

    static string? SystemFallbackScript(string? tag)
    {
        if (IsAutomaticLanguage(tag)) return null;
        try
        {
            // 用系统语言元数据区分 sr-Cyrl / sr-Latn，不把整个语言前缀一刀切。
            return NativeLanguage.FromTag(tag!).Script switch
            {
                "Kore" or "Hang" => "Hang",
                "Cyrl" => "Cyrl",
                "Arab" => "Arab",
                "Thai" => "Thai",
                "Grek" => "Grek",
                "Hebr" => "Hebr",
                "Deva" => "Deva",
                _ => null,
            };
        }
        catch (ArgumentException) { return null; }
    }

    internal static bool ShouldUseSystemFallback(string rapidText, string systemText, string language)
    {
        var script = SystemFallbackScript(language);
        var letters = systemText.Count(char.IsLetter);
        var matching = systemText.Count(c => char.IsLetter(c) && (script switch
        {
            "Hang" => IsHangul(c),
            "Cyrl" => IsCyrillic(c),
            "Arab" => IsArabic(c),
            "Thai" => IsThai(c),
            "Grek" => IsGreek(c),
            "Hebr" => IsHebrew(c),
            "Deva" => IsDevanagari(c),
            _ => false,
        }));
        // 单个异文字符、公式变量或少量噪声不足以切换引擎；比较结果而不是假定包名即真值。
        return matching >= 2 && matching * 5 >= letters * 3
            && Score(systemText, language) > Score(rapidText);
    }

    static readonly SemaphoreSlim RapidRecognitionGate = new(1, 1);

    static async Task<List<Token>?> RecognizeRapidTokensAsync(CapturedImage image, CancellationToken ct,
        bool throwIfUnavailable = true)
    {
        ct.ThrowIfCancellationRequested();
        // 模型加载与 Detect 都是 CPU 密集的同步调用，全部挪到线程池，避免冷启动或空闲释放后卡住 UI 线程。
        // 取消会终止本次 ONNX Run，退出后才释放共享引擎，避免下一次截图并发访问。
        // 在持有识别门闩后再获取或按需创建引擎，保证空闲自动释放不会与正在执行的推理竞争。
        await RapidRecognitionGate.WaitAsync(ct).ConfigureAwait(false);
        IReadOnlyList<RapidOcrEngine.TextBlock>? result;
        try
        {
            ct.ThrowIfCancellationRequested();
            result = await Task.Run<IReadOnlyList<RapidOcrEngine.TextBlock>?>(() =>
            {
                ct.ThrowIfCancellationRequested();
                var engine = RapidEngine();
                if (engine is null)
                {
                    if (throwIfUnavailable)
                        throw new InvalidOperationException(
                            "RapidOCR 模型没就位：" + (RapidModelsHint() ?? "初始化失败") +
                            "。去「设置 → OCR」改回系统 OCR，或补上模型文件。");
                    return null;
                }
                ct.ThrowIfCancellationRequested();
                return engine.Detect(image, ct);
            }, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (RapidGate)
            {
                if (_rapid is not null) ArmRapidIdleReleaseLocked();
            }
            RapidRecognitionGate.Release();
        }
        ct.ThrowIfCancellationRequested();
        if (result is null) return null;

        var tokens = new List<Token>();
        foreach (var block in result)
        {
            var text = block.Text?.Trim();
            if (string.IsNullOrEmpty(text)) continue;
            var pts = block.BoxPoints;
            var left = pts.Min(p => p.X);
            var top = pts.Min(p => p.Y);
            var right = pts.Max(p => p.X);
            var bottom = pts.Max(p => p.Y);
            tokens.Add(new Token(text, left, top,
                Math.Max(1, right - left), Math.Max(1, bottom - top), tokens.Count));
        }
        return tokens;
    }

}
