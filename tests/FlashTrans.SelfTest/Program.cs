using System.Windows;
using FlashTrans;
using FlashTrans.Core;
using FlashTrans.Services;

namespace FlashTrans.SelfTest;

/// <summary>
/// 在真实 WPF 环境里把每个窗口和每个设置页都构造一遍：
/// XAML 里写错的 StaticResource、样式 TargetType 不匹配这类问题只有运行期才暴露。
/// </summary>
static class Program
{
    static int _fail;

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--startup-task-child")
        {
            System.IO.File.WriteAllText(args[1], "started");
            return 0;
        }
        if (args.Length > 0 && args[0] is "--quick-launch-child" or "--quick-launch-hotkey-child")
            return QuickLaunchProbe.Child(args);
        if (args.Contains("--checkpoint-child")) return DocumentProbe.CheckpointChild(args);
        if (args.Contains("--read-clipboard-child")) return ProtectionProbe.ReadClipboardChild();
        if (args.Length > 0 && args[0] is "--capture-clipboard-lock-child" or "--capture-clipboard-read-child")
            return CaptureClipboardProbe.Child(args);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        SettingsService.Instance.Load();
        var s = SettingsService.Instance.Current;
        ThemeService.Apply(s);

        if (args.Contains("--ocr-corpus"))
        {
            Step("公开 OCR 样例评测完成（执行成功不代表文字全对）", OcrCorpusProbe.Run);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        Step("加载深色主题", () => ThemeService.ApplyTheme(AppTheme.Dark));
        Step("加载浅色主题", () => ThemeService.ApplyTheme(AppTheme.Light));
        Step("恢复深色主题", () =>
        {
            ThemeService.ApplyTheme(AppTheme.Dark);
            ThemeService.ApplyAccent(s.AccentColor);
        });

        if (args.Contains("--record-benchmark"))
        {
            Step("录制：保存速度基准（合成屏幕内容，不读取用户窗口）", RecordProbe.Benchmark);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (Array.IndexOf(args, "--feature-preview") is var previewIndex && previewIndex >= 0)
        {
            Step("新功能：生成本机样例与深浅主题预览", () => DocumentProbe.FeaturePreview(args[previewIndex + 1]));
            app.Shutdown(); return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-startup"))
        {
            WindowStartupProbe.RunAll(Step, args.Contains("--preload-startup"));
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-media"))
        {
            UiProbe.RunSpeechProbes(Step);
            Step("录制：MP4 包含系统声音音轨", AudioMp4Probe.Run);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-autostart"))
        {
            StartupProbe.RunAll(Step);
            var index = Array.IndexOf(args, "--preview-dir");
            StartupProbe.RunUi(Step, index >= 0 && index + 1 < args.Length ? args[index + 1] : null);
            if (args.Contains("--task-integration")) Step("自启动：隔离计划任务真实登记、更新、执行和移除", StartupProbe.TaskIntegration);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-quicklaunch"))
        {
            var index = Array.IndexOf(args, "--preview-dir");
            QuickLaunchProbe.RunAll(Step, index >= 0 && index + 1 < args.Length ? args[index + 1] : null);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-desktopshelf-interaction"))
        {
            Step("桌面收纳：真实鼠标贴边隐藏与展开", () => DesktopShelfProbe.ManualEdgeAutoHide(null));
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-desktopshelf-layer"))
        {
            Step("桌面收纳：普通/全屏窗口层级回归", DesktopShelfProbe.WindowLayer);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-desktopshelf"))
        {
            var index = Array.IndexOf(args, "--preview-dir");
            DesktopShelfProbe.RunAll(Step, index >= 0 && index + 1 < args.Length ? args[index + 1] : null);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (Array.IndexOf(args, "--shelf-preview") is var shelfPreview && shelfPreview >= 0 && shelfPreview + 1 < args.Length)
        {
            // 只渲染贴边窄条与多收纳窗排布，不发送真实鼠标输入，适合反复对照样式。
            Step("桌面收纳：贴边样式预览", () => DesktopShelfProbe.EdgePreview(args[shelfPreview + 1]));
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--shelf-interactive"))
        {
            Step("桌面收纳：隔离交互预览", DesktopShelfProbe.Interactive);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (Array.IndexOf(args, "--ui-baseline") is var uiBase && uiBase >= 0 && uiBase + 1 < args.Length)
        {
            Step("UI 视觉基线：深浅双主题与关键尺寸离线渲染", () => ShotProbe.RunUiBaseline(args[uiBase + 1]));
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-m1"))
        {
            M1Probe.RunAll(Step);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-m3"))
        {
            M3Probe.RunAll(Step);
            var previewAt = Array.IndexOf(args, "--preview-dir");
            if (previewAt >= 0 && previewAt + 1 < args.Length)
                Step("M3 预览：深浅双主题原图覆层与文本对照渲染", () => M3Probe.RenderPreview(args[previewAt + 1]));
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-settings"))
        {
            var index = Array.IndexOf(args, "--preview-dir");
            SettingsProbe.RunAll(Step);
            SettingsProbe.RunUi(Step, index >= 0 && index + 1 < args.Length ? args[index + 1] : null);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-documents"))
        {
            DocumentProbe.RunAll(Step);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-protection"))
        {
            ProtectionProbe.RunAll(Step);
            app.Shutdown(); return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-redaction"))
        {
            RedactionProbe.RunAll(Step);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-capture-layout"))
        {
            CaptureInteractionProbe.RunLayout(Step);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-capture"))
        {
            CaptureHotkeyProbe.RunAll(Step);
            CaptureQualityProbe.RunAll(Step);
            CaptureInteractionProbe.RunAll(Step);
            CaptureClipboardProbe.RunAll(Step);
            UiProbe.RunClipboardProbes(Step);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-capture-hotkeys"))
        {
            CaptureHotkeyProbe.RunAll(Step);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-longshot-focus"))
        {
            LongShotProbe.RunFocus(Step);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-capture-clipboard"))
        {
            CaptureClipboardProbe.RunAll(Step);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-source-capture"))
        {
            SourceCaptureProbe.RunAll(Step);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        CacheProbe.RunAll(Step);
        SettingsProbe.RunAll(Step);
        HttpVersionProbe.RunAll(Step);

        if (args.Contains("--only-translation"))
        {
            TranslationProbe.RunAll(Step);
            if (args.Contains("--net")) Step("B站翻译：真实接口无 Key 中英互译与流式输出", TranslationProbe.BilibiliLive);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-clipboard"))
        {
            UiProbe.RunClipboardProbes(Step);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-longshot"))
        {
            LongShotProbe.RunAll(Step);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-dynamic-longshot"))
        {
            LongShotProbe.RunDynamic(Step);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-record"))
        {
            RecordProbe.RunAll(Step);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-ocr"))
        {
            OcrProbe.RunAll(Step);
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        if (args.Contains("--only-results"))
        {
            UiProbe.RunResultLayoutProbes(Step);
            var index = Array.IndexOf(args, "--preview-dir");
            if (args.Contains("--shot")) Step("结果视图：深浅主题离线渲染", () => ShotProbe.RunResults(
                index >= 0 && index + 1 < args.Length ? args[index + 1] : "shots"));
            app.Shutdown();
            return _fail == 0 ? 0 : 1;
        }

        TranslationProbe.RunAll(Step);
        M1Probe.RunAll(Step);
        M3Probe.RunAll(Step);
        SourceCaptureProbe.RunAll(Step);
        DocumentProbe.RunAll(Step);
        ProtectionProbe.RunAll(Step);
        WindowStartupProbe.RunAll(Step);
        QuickLaunchProbe.RunAll(Step);
        SettingsProbe.RunUi(Step);
        var host = new AppHost();
        UiProbe.RunAll(host, Step);
        CaptureHotkeyProbe.RunAll(Step);
        CaptureQualityProbe.RunAll(Step);
        CaptureInteractionProbe.RunAll(Step);
        CaptureClipboardProbe.RunAll(Step);
        RedactionProbe.RunAll(Step);
        OcrProbe.RunAll(Step);
        LongShotProbe.RunAll(Step);
        RecordProbe.RunAll(Step);
        Step("录制：MP4 包含系统声音音轨", AudioMp4Probe.Run);

        if (args.Contains("--net")) NetProbe.Run(Step);
        if (args.Contains("--timing")) TimingProbe.Run();
        if (args.Contains("--sizelab")) SizeLab.Run();
        if (args.Contains("--motion")) SizeLab.Motion();
        if (args.Contains("--mp4lab")) SizeLab.Mp4Lab();
        if (args.Contains("--fliplab")) SizeLab.FlipLab();
        if (args.Contains("--shot")) ShotProbe.Run("shots", host);

        // 生命周期探针会 Dispose 宿主及全局缓存，必须放在其他功能验证之后。
        DesktopShelfProbe.RunAll(Step);

        Console.WriteLine(_fail == 0 ? "\n全部通过" : $"\n失败 {_fail} 项");
        app.Shutdown();
        return _fail == 0 ? 0 : 1;
    }

    static void Step(string name, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"  OK   {name}");
        }
        catch (Exception ex)
        {
            _fail++;
            Console.WriteLine($"  FAIL {name}");
            Console.WriteLine($"       {ex.GetType().Name}: {ex.Message}");
            var inner = ex.InnerException;
            while (inner is not null)
            {
                Console.WriteLine($"       -> {inner.GetType().Name}: {inner.Message}");
                inner = inner.InnerException;
            }
            // 只留本项目的帧：WPF 的栈很长，中间全是框架内部调用，看不出问题在哪
            foreach (var line in (ex.StackTrace ?? "").Split('\n')
                     .Where(l => l.Contains("FlashTrans")).Take(6))
                Console.WriteLine("       " + line.Trim());
        }
    }
}
