using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlashTrans.Core;

namespace FlashTrans.Services;

public sealed record UpdateCheckResult(
    bool Ok,
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseName,
    string Summary,
    string ReleaseUrl,
    string? Error = null)
{
    public static UpdateCheckResult Failed(string currentVersion, string error)
        => new(false, false, currentVersion, "", "", "", UpdateCheckService.ReleasesPageUrl, error);
}

/// <summary>
/// 轻量 GitHub Release 更新检查：仅比对版本号与摘要并提供跳转链接，
/// 不在后台自动下载安装包，也不覆盖重启程序。
/// </summary>
public static class UpdateCheckService
{
    public const string RepositoryUrl = "https://github.com/noway1467/FlashTrans";
    public const string ReleasesPageUrl = RepositoryUrl + "/releases/latest";
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/noway1467/FlashTrans/releases/latest";
    public static readonly TimeSpan AutoCheckCooldown = TimeSpan.FromHours(24);

    public static string CurrentVersion()
        => typeof(UpdateCheckService).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    /// <summary>判断当前是否应执行启动后的低频静默检查。</summary>
    public static bool ShouldAutoCheck(AppSettings settings, DateTimeOffset nowUtc)
    {
        if (!settings.CheckUpdatesOnStart) return false;
        if (settings.LastUpdateCheckUtc is not { } last) return true;
        return nowUtc - last >= AutoCheckCooldown;
    }

    /// <summary>比较语义化版本号（如 "v1.10.0" 与 "1.9.10"）；正式版大于同主版本预发布版。</summary>
    public static int CompareVersions(string? a, string? b)
    {
        var pa = ParseVersion(a);
        var pb = ParseVersion(b);
        if (pa is null && pb is null) return 0;
        if (pa is null) return -1;
        if (pb is null) return 1;

        var cmp = pa.Value.Core.CompareTo(pb.Value.Core);
        if (cmp != 0) return cmp;
        if (pa.Value.IsPrerelease == pb.Value.IsPrerelease)
            return string.CompareOrdinal(pa.Value.Prerelease, pb.Value.Prerelease);
        return pa.Value.IsPrerelease ? -1 : 1;
    }

    internal static (Version Core, bool IsPrerelease, string Prerelease)? ParseVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];

        var pre = "";
        var dash = s.IndexOf('-');
        if (dash >= 0)
        {
            pre = s[(dash + 1)..];
            s = s[..dash];
        }

        var parts = s.Split('.');
        if (parts.Length is < 2 or > 4) return null;
        var nums = new int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out var n) || n < 0) return null;
            nums[i] = n;
        }
        return (new Version(nums[0], nums[1], nums[2], nums[3]), dash >= 0, pre);
    }

    /// <summary>解析 GitHub Releases Latest API 返回的 JSON。</summary>
    public static UpdateCheckResult ParseReleaseJson(string json, string currentVersion)
    {
        if (string.IsNullOrWhiteSpace(json))
            return UpdateCheckResult.Failed(currentVersion, "更新接口返回内容为空");

        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException)
        {
            return UpdateCheckResult.Failed(currentVersion, "更新接口返回的不是有效 JSON");
        }
        if (root is not JsonObject obj)
            return UpdateCheckResult.Failed(currentVersion, "更新接口返回格式异常");

        static string ReadString(JsonObject o, string key)
            => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        static bool ReadBool(JsonObject o, string key)
            => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

        var tag = ReadString(obj, "tag_name").Trim();
        if (ParseVersion(tag) is null)
            return UpdateCheckResult.Failed(currentVersion, "无法解析最新版本号");

        var draft = ReadBool(obj, "draft");
        var prerelease = ReadBool(obj, "prerelease");
        var name = ReadString(obj, "name").Trim();
        if (name.Length == 0) name = tag;
        var body = ReadString(obj, "body");
        var rawUrl = ReadString(obj, "html_url").Trim();
        var releaseUrl = IsTrustedReleaseUrl(rawUrl) ? rawUrl : ReleasesPageUrl;

        var normalizedLatest = tag.StartsWith('v') || tag.StartsWith('V') ? tag : "v" + tag;
        var hasUpdate = !draft && !prerelease && CompareVersions(tag, currentVersion) > 0;
        var summary = SummarizeBody(body);

        return new UpdateCheckResult(
            Ok: true,
            HasUpdate: hasUpdate,
            CurrentVersion: currentVersion,
            LatestVersion: normalizedLatest,
            ReleaseName: name,
            Summary: summary,
            ReleaseUrl: releaseUrl);
    }

    /// <summary>向 GitHub Releases API 查询最新版本（走共享代理配置，8 秒超时）。</summary>
    public static async Task<UpdateCheckResult> CheckAsync(
        string? currentVersion = null,
        CancellationToken ct = default,
        string? endpointOverride = null,
        HttpClient? clientOverride = null)
    {
        var ver = string.IsNullOrWhiteSpace(currentVersion) ? CurrentVersion() : currentVersion.Trim();
        var endpoint = string.IsNullOrWhiteSpace(endpointOverride) ? LatestReleaseApiUrl : endpointOverride;
        var client = clientOverride ?? Net.Client;

        using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
        Net.PreferHttp2(req);
        req.Headers.UserAgent.Clear();
        req.Headers.UserAgent.ParseAdd($"FlashTrans/{ver}");
        req.Headers.Accept.Clear();
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));

        try
        {
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token)
                .ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

            if ((int)resp.StatusCode == 403 || (int)resp.StatusCode == 429)
                return UpdateCheckResult.Failed(ver, "GitHub API 访问频率受限，请稍后再试或直接打开 Release 页面");
            if (!resp.IsSuccessStatusCode)
                return UpdateCheckResult.Failed(ver, $"检查更新失败（HTTP {(int)resp.StatusCode}）");

            return ParseReleaseJson(body, ver);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return UpdateCheckResult.Failed(ver, "检查更新超时，请检查网络或代理设置");
        }
        catch (OperationCanceledException)
        {
            return UpdateCheckResult.Failed(ver, "已取消检查");
        }
        catch (HttpRequestException ex)
        {
            return UpdateCheckResult.Failed(ver, "网络错误：" + ShortError(ex.Message));
        }
        catch (Exception ex)
        {
            return UpdateCheckResult.Failed(ver, "检查更新失败：" + ShortError(ex.Message));
        }
    }

    static bool IsTrustedReleaseUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
           && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase);

    static string SummarizeBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        var lines = new List<string>(4);
        foreach (var raw in body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal))
                continue;
            // 去掉 Markdown 标题井号
            line = line.TrimStart('#', ' ');
            if (line.Length == 0) continue;
            lines.Add(line);
            if (lines.Count >= 4) break;
        }
        var summary = string.Join("\n", lines);
        return summary.Length <= 220 ? summary : summary[..220] + "…";
    }

    static string ShortError(string s)
    {
        var single = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= 90 ? single : single[..90] + "…";
    }
}
