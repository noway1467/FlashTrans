using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using FlashTrans.Core;
using FlashTrans.Interop;
using FlashTrans.Services;
using FlashTrans.Views;

namespace FlashTrans.SelfTest;

/// <summary>M1 回归验证：配置脱敏/加密备份迁移、轻量更新检查、输入框原位翻译全链路。</summary>
static class M1Probe
{
    public static void RunAll(Action<string, Action> step)
    {
        step("M1 备份：默认脱敏剔除密钥与敏感词，导入时保留本机密钥", BackupSanitized);
        step("M1 备份：口令 AES-256-GCM 加密导出、错口令拒绝与完整还原", BackupEncrypted);
        step("M1 备份：非法 JSON 与高版本架构安全拒绝", BackupValidation);
        step("M1 更新：版本比较、Release JSON 解析、冷却策略与离线 HTTP 探测", UpdateCheck);
        step("M1 迁移：v18→v19 输入框原位翻译热键默认分配与冲突让位", InputTranslateMigration);
        step("M1 原位翻译：隔离窗口选区/自动全选/1500字上限/Enter替换/Esc取消与剪贴板还原", InputTranslateEndToEnd);
    }

    static void BackupSanitized()
    {
        var source = AppSettings.CreateDefault();
        var ai = source.Providers.First(p => p.Kind == ProviderKind.OpenAiCompat);
        ai.Enabled = true;
        ai.Options["apiKey"] = "sk-secret-test-999";
        source.CaptureRedactionKeywords = "机密代号A;机密代号B";
        source.Proxy = "http://alice:supersecret@127.0.0.1:7890";
        source.Theme = AppTheme.Light;

        var json = SettingsBackupService.ExportSanitized(source);
        if (json.Contains("sk-secret-test-999", StringComparison.Ordinal)
            || json.Contains("机密代号A", StringComparison.Ordinal)
            || json.Contains("supersecret", StringComparison.Ordinal))
            throw new InvalidOperationException("脱敏导出泄露了密钥、敏感词或代理口令");

        var info = SettingsBackupService.Inspect(json);
        if (info.IsEncrypted || !info.IsSanitized || info.SchemaVersion != SettingsBackupEnvelope.CurrentSchemaVersion)
            throw new InvalidOperationException($"脱敏元信息不正确：{info}");

        // 模拟导入到一台已有本机 API 密钥的机器：脱敏导入应保留本机密钥而不误清空
        var local = AppSettings.CreateDefault();
        var localAi = local.Providers.First(p => p.Kind == ProviderKind.OpenAiCompat);
        localAi.Id = ai.Id;
        localAi.Options["apiKey"] = "sk-local-keep-123";
        local.CaptureRedactionKeywords = "本地敏感词";

        var parsed = SettingsBackupService.ParseForImport(json, local);
        if (parsed.WasEncrypted || !parsed.WasSanitized)
            throw new InvalidOperationException("脱敏导入标记错误");
        if (parsed.Settings.Theme != AppTheme.Light)
            throw new InvalidOperationException("脱敏导入丢失普通偏好设置");
        if (parsed.Settings.Proxy != "http://127.0.0.1:7890")
            throw new InvalidOperationException("带口令代理脱敏后应保留主机端口，实际：" + parsed.Settings.Proxy);
        var importedAi = parsed.Settings.Providers.First(p => p.Id == ai.Id);
        if (importedAi.Options["apiKey"] != "sk-local-keep-123")
            throw new InvalidOperationException("脱敏导入覆盖清空了本机 API 密钥");
        if (parsed.Settings.CaptureRedactionKeywords != "本地敏感词")
            throw new InvalidOperationException("脱敏导入覆盖清空了本机敏感词");
        if (parsed.PreservedSecretCount < 2)
            throw new InvalidOperationException($"保留本机密钥计数错误：{parsed.PreservedSecretCount}");
    }

    static void BackupEncrypted()
    {
        var source = AppSettings.CreateDefault();
        var ai = source.Providers.First(p => p.Kind == ProviderKind.OpenAiCompat);
        ai.Enabled = true;
        ai.Options["apiKey"] = "sk-encrypted-roundtrip-777";
        source.CaptureRedactionKeywords = "内部项目X;内部项目Y";
        source.Proxy = "http://user:pass@127.0.0.1:7890";
        source.HkInputTranslate = "Ctrl+Alt+I";

        var json = SettingsBackupService.ExportEncrypted(source, "Pass#2026!");
        if (json.Contains("sk-encrypted-roundtrip-777", StringComparison.Ordinal)
            || json.Contains("内部项目X", StringComparison.Ordinal))
            throw new InvalidOperationException("加密导出文件中包含明文敏感内容");

        var info = SettingsBackupService.Inspect(json);
        if (!info.IsEncrypted || info.IsSanitized)
            throw new InvalidOperationException($"加密元信息不正确：{info}");

        // 错误口令必须被安全拒绝
        var rejected = false;
        try { SettingsBackupService.ParseForImport(json, null, "WrongPass!"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("口令错误", StringComparison.Ordinal))
        {
            rejected = true;
        }
        if (!rejected) throw new InvalidOperationException("错误口令未被拒绝");

        // 正确口令完整还原
        var parsed = SettingsBackupService.ParseForImport(json, null, "Pass#2026!");
        var restoredAi = parsed.Settings.Providers.First(p => p.Id == ai.Id);
        if (restoredAi.Options["apiKey"] != "sk-encrypted-roundtrip-777")
            throw new InvalidOperationException("加密导入未能还原 API 密钥");
        if (parsed.Settings.CaptureRedactionKeywords != "内部项目X;内部项目Y")
            throw new InvalidOperationException("加密导入未能还原自定义敏感词");
        if (parsed.Settings.HkInputTranslate != "Ctrl+Alt+I")
            throw new InvalidOperationException("加密导入未能还原快捷键");
    }

    static void BackupValidation()
    {
        ExpectReject("not json", "非 JSON");
        ExpectReject("{\"hello\":1}", "缺少格式标识");
        ExpectReject("{\"format\":\"flashtrans-backup\",\"schemaVersion\":99,\"settings\":{}}", "高版本 schema");
        ExpectReject($"{{\"format\":\"flashtrans-backup\",\"schemaVersion\":1,\"settings\":{{\"version\":{AppSettings.CurrentVersion + 5}}}}}", "高版本设置");

        static void ExpectReject(string payload, string label)
        {
            try
            {
                SettingsBackupService.ParseForImport(payload, null);
                throw new InvalidOperationException($"未拒绝非法备份：{label}");
            }
            catch (InvalidOperationException) { /* expected */ }
        }
    }

    static void UpdateCheck()
    {
        if (UpdateCheckService.CompareVersions("v1.10.0", "1.9.10") <= 0)
            throw new InvalidOperationException("1.10.0 应大于 1.9.10");
        if (UpdateCheckService.CompareVersions("v1.9.10", "1.9.10") != 0)
            throw new InvalidOperationException("v1.9.10 应等于 1.9.10");
        if (UpdateCheckService.CompareVersions("1.10.0", "1.10.0-beta.1") <= 0)
            throw new InvalidOperationException("正式版应大于同主版本预发布版");

        var newer = UpdateCheckService.ParseReleaseJson("""
            {
              "tag_name": "v1.10.0",
              "name": "FlashTrans v1.10.0",
              "draft": false,
              "prerelease": false,
              "html_url": "https://github.com/noway1467/FlashTrans/releases/tag/v1.10.0",
              "body": "## 更新内容\n- 新增输入框原位翻译\n- 支持配置备份与迁移"
            }
            """, "1.9.10");
        if (!newer.Ok || !newer.HasUpdate || newer.LatestVersion != "v1.10.0"
            || !newer.Summary.Contains("输入框原位翻译", StringComparison.Ordinal))
            throw new InvalidOperationException("新版本 JSON 解析结果异常：" + newer);

        var untrusted = UpdateCheckService.ParseReleaseJson("""
            {
              "tag_name": "v2.0.0",
              "html_url": "https://evil.example/fake.exe",
              "body": "test"
            }
            """, "1.9.10");
        if (untrusted.ReleaseUrl != UpdateCheckService.ReleasesPageUrl)
            throw new InvalidOperationException("未拦截不可信的 Release 链接：" + untrusted.ReleaseUrl);

        var pre = UpdateCheckService.ParseReleaseJson("""
            { "tag_name": "v2.0.0-rc1", "prerelease": true, "html_url": "https://github.com/a/b" }
            """, "1.9.10");
        if (pre.HasUpdate) throw new InvalidOperationException("预发布版不应触发更新提示");

        var s = AppSettings.CreateDefault();
        var now = DateTimeOffset.UtcNow;
        s.CheckUpdatesOnStart = false;
        if (UpdateCheckService.ShouldAutoCheck(s, now)) throw new InvalidOperationException("关闭自动检查后仍尝试检查");
        s.CheckUpdatesOnStart = true;
        s.LastUpdateCheckUtc = null;
        if (!UpdateCheckService.ShouldAutoCheck(s, now)) throw new InvalidOperationException("首次开启应允许检查");
        s.LastUpdateCheckUtc = now - TimeSpan.FromHours(12);
        if (UpdateCheckService.ShouldAutoCheck(s, now)) throw new InvalidOperationException("24 小时冷却期内不应重复检查");
        s.LastUpdateCheckUtc = now - TimeSpan.FromHours(25);
        if (!UpdateCheckService.ShouldAutoCheck(s, now)) throw new InvalidOperationException("超过 24 小时后应允许检查");

        // 离线模拟 HTTP 响应：覆盖 200 和 403 限流
        using var okClient = new HttpClient(new StubHandler(HttpStatusCode.OK,
            "{\"tag_name\":\"v1.9.10\",\"html_url\":\"https://github.com/noway1467/FlashTrans/releases/tag/v1.9.10\",\"body\":\"same\"}"));
        var okRes = UpdateCheckService.CheckAsync("1.9.10", clientOverride: okClient).GetAwaiter().GetResult();
        if (!okRes.Ok || okRes.HasUpdate) throw new InvalidOperationException("同版本离线模拟结果异常：" + okRes);

        using var rateClient = new HttpClient(new StubHandler(HttpStatusCode.Forbidden, "{\"message\":\"API rate limit exceeded\"}"));
        var rateRes = UpdateCheckService.CheckAsync("1.9.10", clientOverride: rateClient).GetAwaiter().GetResult();
        if (rateRes.Ok || !(rateRes.Error?.Contains("频率受限", StringComparison.Ordinal) ?? false))
            throw new InvalidOperationException("403 限流未返回可读提示：" + rateRes);
    }

    static void InputTranslateMigration()
    {
        var old = JsonSerializer.Deserialize("{\"version\":18}", SettingsJson.Default.AppSettings)!;
        if (!SettingsService.Migrate(old) || old.Version != AppSettings.CurrentVersion
            || old.HkInputTranslate != "Ctrl+Alt+T")
            throw new InvalidOperationException("v18→v19 迁移未正确补齐输入框原位翻译默认快捷键");
        if (SettingsService.Migrate(old))
            throw new InvalidOperationException("v19 迁移不幂等");

        // 旧配置已经把 Ctrl+Alt+T 分配给了其他功能时，新功能必须让位
        var conflictOld = JsonSerializer.Deserialize("{\"version\":18,\"hkTranslateClipboard\":\"Ctrl+Alt+T\"}",
            SettingsJson.Default.AppSettings)!;
        SettingsService.Migrate(conflictOld);
        if (conflictOld.HkTranslateClipboard != "Ctrl+Alt+T" || conflictOld.HkInputTranslate != "")
            throw new InvalidOperationException("v18→v19 冲突时新功能抢占了旧快捷键");

        // 双向冲突检测
        var s = AppSettings.CreateDefault();
        if (HotkeyManager.FindConflict(s, HotkeyAction.TranslateSelection, s.HkInputTranslate) is null)
            throw new InvalidOperationException("全局快捷键冲突检测未覆盖输入框原位翻译");
    }

    static void InputTranslateEndToEnd()
    {
        const string sentinel = "USER_CLIPBOARD_SENTINEL_M1_2026";
        ClipboardSnapshot? userBackup = null;
        try { userBackup = ClipboardSnapshot.Capture(); } catch { /* 剪贴板为空或含不支持格式时跳过用户原样恢复 */ }

        var box = new TextBox
        {
            AcceptsReturn = true,
            FontSize = 14,
            Margin = new Thickness(12),
        };
        var target = new Window
        {
            Title = "M1 原位翻译隔离输入框",
            Width = 360,
            Height = 160,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ShowInTaskbar = false,
            Topmost = true,
            Content = box,
        };

        try
        {
            target.Show();
            var targetHwnd = new WindowInteropHelper(target).Handle;
            Win32.ForceForegroundWindow(targetHwnd);
            box.Focus();
            Pump(40);

            // 1) 局部选中 + Enter 替换 + 剪贴板无损还原
            SelectionReader.SetText(sentinel);
            box.Text = "prefix 你好世界 suffix";
            box.Select(7, 4);
            Win32.ForceForegroundWindow(targetHwnd);
            box.Focus();
            Pump(40);

            var cap1 = WaitTask(InputBoxBridge.CaptureAsync(restoreClipboard: true, checkExclusions: false));
            if (cap1.Status != InputCaptureStatus.Ok || cap1.Text != "你好世界" || cap1.SelectedAll)
                throw new InvalidOperationException($"局部选区读取失败：status={cap1.Status}, text={cap1.Text}, all={cap1.SelectedAll}, err={cap1.Error}");
            if (SelectionReader.ReadText() != sentinel)
                throw new InvalidOperationException("局部选区读取后未还原用户剪贴板：" + SelectionReader.ReadText());

            string? confirmed1 = null;
            var bar1 = new InputTranslateBar(cap1.Text, cap1.SelectedAll, cap1.AnchorScreenPoint,
                onConfirm: t => confirmed1 = t,
                translator: FakeTranslate("Hello world"));
            try
            {
                bar1.Show();
                WaitUntil(() => bar1.CurrentTranslation == "Hello world", 2000, "悬浮条未完成翻译");
                bar1.ConfirmAndClose();
            }
            finally { if (bar1.IsLoaded) bar1.Close(); }

            if (confirmed1 != "Hello world")
                throw new InvalidOperationException("ConfirmAndClose 未回调译文");

            var (ok1, err1) = WaitTask(InputBoxBridge.PasteReplacementAsync(cap1.TargetHwnd, confirmed1, restoreClipboard: true));
            Pump(60);
            if (!ok1) throw new InvalidOperationException("局部选区原位替换失败：" + err1);
            if (box.Text != "prefix Hello world suffix")
                throw new InvalidOperationException("局部替换结果不符合预期：" + box.Text);
            if (SelectionReader.ReadText() != sentinel)
                throw new InvalidOperationException("局部替换后剪贴板未无损还原：" + SelectionReader.ReadText());

            // 2) 无选区自动 Ctrl+A + Enter 替换 + 剪贴板无损还原
            SelectionReader.SetText(sentinel);
            box.Text = "今天天气很好";
            box.SelectionStart = box.Text.Length;
            box.SelectionLength = 0;
            Win32.ForceForegroundWindow(targetHwnd);
            box.Focus();
            Pump(40);

            var cap2 = WaitTask(InputBoxBridge.CaptureAsync(restoreClipboard: true, checkExclusions: false));
            if (cap2.Status != InputCaptureStatus.Ok || cap2.Text != "今天天气很好" || !cap2.SelectedAll)
                throw new InvalidOperationException($"无选区自动全选读取失败：status={cap2.Status}, text={cap2.Text}, all={cap2.SelectedAll}, err={cap2.Error}");
            if (SelectionReader.ReadText() != sentinel)
                throw new InvalidOperationException("自动全选读取后未还原用户剪贴板");

            var (ok2, err2) = WaitTask(InputBoxBridge.PasteReplacementAsync(cap2.TargetHwnd, "The weather is great today", restoreClipboard: true));
            Pump(60);
            if (!ok2) throw new InvalidOperationException("全文原位替换失败：" + err2);
            if (box.Text != "The weather is great today")
                throw new InvalidOperationException("全文替换结果不符合预期：" + box.Text);
            if (SelectionReader.ReadText() != sentinel)
                throw new InvalidOperationException("全文替换后剪贴板未无损还原：" + SelectionReader.ReadText());

            // 3) Esc 取消：不改动原输入框和剪贴板
            SelectionReader.SetText(sentinel);
            box.Text = "保持原样";
            box.SelectionStart = box.Text.Length;
            box.SelectionLength = 0;
            Win32.ForceForegroundWindow(targetHwnd);
            box.Focus();
            Pump(40);

            var cap3 = WaitTask(InputBoxBridge.CaptureAsync(restoreClipboard: true, checkExclusions: false));
            if (cap3.Status != InputCaptureStatus.Ok)
                throw new InvalidOperationException("取消用例读取失败：" + cap3.Error);
            var confirmed3 = false;
            var cancelled3 = false;
            var bar3 = new InputTranslateBar(cap3.Text, cap3.SelectedAll, cap3.AnchorScreenPoint,
                onConfirm: _ => confirmed3 = true,
                onCancel: () => cancelled3 = true,
                translator: FakeTranslate("Keep intact"));
            try
            {
                bar3.Show();
                WaitUntil(() => bar3.CurrentTranslation == "Keep intact", 2000, "取消用例悬浮条未完成翻译");
                bar3.CancelAndClose();
            }
            finally { if (bar3.IsLoaded) bar3.Close(); }
            Pump(40);
            if (confirmed3 || !cancelled3)
                throw new InvalidOperationException("取消分支未触发 onCancel 或错误触发了 onConfirm");
            if (box.Text != "保持原样")
                throw new InvalidOperationException("取消后原输入框被意外修改：" + box.Text);
            if (SelectionReader.ReadText() != sentinel)
                throw new InvalidOperationException("取消后剪贴板被意外修改");

            // 4) 超 1500 字上限保护中止：不替换原文、保留剪贴板
            SelectionReader.SetText(sentinel);
            var longText = new string('A', AppSettings.InputTranslateMaxChars + 20);
            box.Text = longText;
            box.SelectionStart = 0;
            box.SelectionLength = 0;
            Win32.ForceForegroundWindow(targetHwnd);
            box.Focus();
            Pump(40);

            var cap4 = WaitTask(InputBoxBridge.CaptureAsync(
                restoreClipboard: true, maxChars: AppSettings.InputTranslateMaxChars, checkExclusions: false));
            if (cap4.Status != InputCaptureStatus.TooLong || !(cap4.Error?.Contains("过长", StringComparison.Ordinal) ?? false))
                throw new InvalidOperationException($"超字数上限未触发保护中止：status={cap4.Status}, err={cap4.Error}");
            if (box.Text != longText)
                throw new InvalidOperationException("超字数中止后原文被意外修改");
            if (SelectionReader.ReadText() != sentinel)
                throw new InvalidOperationException("超字数中止后剪贴板未还原");
        }
        finally
        {
            target.Close();
            Pump(30);
            try
            {
                if (userBackup is not null)
                    userBackup.Restore(Win32.GetClipboardSequenceNumber());
            }
            catch { /* ignore */ }
            finally { userBackup?.Dispose(); }
        }
    }

    static Func<string, string, string?, CancellationToken, Task<(TranslateResult Result, string TargetLang)>> FakeTranslate(string output)
        => (pid, _, target, _) =>
        {
            var tg = string.IsNullOrWhiteSpace(target) ? "en" : target;
            var res = new TranslateResult { ProviderId = pid, ProviderName = "模拟翻译源", ElapsedMs = 12 };
            res.Texts[tg] = output;
            return Task.FromResult((res, tg));
        };

    static T WaitTask<T>(Task<T> task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!task.IsCompleted)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("异步操作超时");
            Pump(15);
        }
        return task.GetAwaiter().GetResult();
    }

    static void WaitUntil(Func<bool> predicate, int timeoutMs, string message)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(message);
            Pump(15);
        }
    }

    static void Pump(int ms)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        do
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            if (DateTime.UtcNow < end) Thread.Sleep(5);
        }
        while (DateTime.UtcNow < end);
    }

    sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
    }
}
