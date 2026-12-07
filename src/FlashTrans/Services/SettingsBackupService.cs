using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlashTrans.Core;

namespace FlashTrans.Services;

/// <summary>配置备份信封（版本化，支持明文脱敏或口令 AES-256-GCM 加密）。</summary>
public sealed class SettingsBackupEnvelope
{
    public const string FormatId = "flashtrans-backup";
    public const int CurrentSchemaVersion = 1;

    public string Format { get; set; } = FormatId;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string AppVersion { get; set; } = "";
    public DateTimeOffset ExportedAt { get; set; }
    public bool Encrypted { get; set; }
    public bool Sanitized { get; set; }
    public AppSettings? Settings { get; set; }
    public EncryptedBackupPayload? Payload { get; set; }
}

public sealed class EncryptedBackupPayload
{
    public const string KdfName = "PBKDF2-SHA256";
    public const string CipherName = "AES-256-GCM";
    public const int DefaultIterations = 200_000;

    public string Kdf { get; set; } = KdfName;
    public int Iterations { get; set; } = DefaultIterations;
    public string Cipher { get; set; } = CipherName;
    public string Salt { get; set; } = "";
    public string Nonce { get; set; } = "";
    public string Tag { get; set; } = "";
    public string Data { get; set; } = "";
}

public sealed record BackupInspection(
    bool IsEncrypted,
    bool IsSanitized,
    int SchemaVersion,
    string AppVersion,
    DateTimeOffset ExportedAt);

public sealed record BackupImportResult(
    AppSettings Settings,
    bool WasEncrypted,
    bool WasSanitized,
    int PreservedSecretCount);

/// <summary>
/// 配置备份与迁移：
/// - 默认导出脱敏 JSON（自动剔除 API Key、敏感打码词及带凭据代理的用户信息），可安全分享或跨机迁移；
/// - 可选使用口令进行 AES-256-GCM + PBKDF2-SHA256 加密导出完整配置（含密钥）；
/// - 导入时校验格式与架构版本，脱敏导入会保留本机已有密钥，配合事务保存避免损坏现有配置。
/// </summary>
public static class SettingsBackupService
{
    const int SaltBytes = 16;
    const int NonceBytes = 12;
    const int TagBytes = 16;
    const int KeyBytes = 32;
    const int MinIterations = 10_000;
    const int MaxIterations = 2_000_000;

    static string CurrentAppVersion()
        => typeof(SettingsBackupService).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    /// <summary>导出脱敏配置（默认）：自动剔除全部密钥、敏感打码词与代理口令。</summary>
    public static string ExportSanitized(AppSettings source)
    {
        var clone = Clone(source);
        Sanitize(clone);
        var envelope = new SettingsBackupEnvelope
        {
            Format = SettingsBackupEnvelope.FormatId,
            SchemaVersion = SettingsBackupEnvelope.CurrentSchemaVersion,
            AppVersion = CurrentAppVersion(),
            ExportedAt = DateTimeOffset.UtcNow,
            Encrypted = false,
            Sanitized = true,
            Settings = clone,
        };
        return JsonSerializer.Serialize(envelope, SettingsJson.Default.SettingsBackupEnvelope);
    }

    /// <summary>使用口令加密导出完整配置（包含 API 密钥与自定义敏感词）。</summary>
    public static string ExportEncrypted(AppSettings source, string passphrase)
    {
        if (string.IsNullOrEmpty(passphrase))
            throw new ArgumentException("加密导出必须设置口令。", nameof(passphrase));
        if (source.CaptureRedactionKeywordsLocked)
            throw new InvalidOperationException("当前打码敏感词在本账户下无法解密，请先清空或重新填写后再执行完整加密导出。");

        var clone = Clone(source);
        clone.LastUpdateCheckUtc = null;
        var plaintext = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(clone, SettingsJson.Default.AppSettings));

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var tag = new byte[TagBytes];
        var ciphertext = new byte[plaintext.Length];
        var passBytes = Encoding.UTF8.GetBytes(passphrase);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            passBytes, salt, EncryptedBackupPayload.DefaultIterations, HashAlgorithmName.SHA256, KeyBytes);

        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Encrypt(nonce, plaintext, ciphertext, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(passBytes);
            CryptographicOperations.ZeroMemory(plaintext);
        }

        var envelope = new SettingsBackupEnvelope
        {
            Format = SettingsBackupEnvelope.FormatId,
            SchemaVersion = SettingsBackupEnvelope.CurrentSchemaVersion,
            AppVersion = CurrentAppVersion(),
            ExportedAt = DateTimeOffset.UtcNow,
            Encrypted = true,
            Sanitized = false,
            Payload = new EncryptedBackupPayload
            {
                Kdf = EncryptedBackupPayload.KdfName,
                Iterations = EncryptedBackupPayload.DefaultIterations,
                Cipher = EncryptedBackupPayload.CipherName,
                Salt = Convert.ToBase64String(salt),
                Nonce = Convert.ToBase64String(nonce),
                Tag = Convert.ToBase64String(tag),
                Data = Convert.ToBase64String(ciphertext),
            },
        };
        return JsonSerializer.Serialize(envelope, SettingsJson.Default.SettingsBackupEnvelope);
    }

    /// <summary>预检备份文件元信息（不解密正文，用于决定是否提示输入口令）。</summary>
    public static BackupInspection Inspect(string json)
    {
        var envelope = ParseEnvelope(json);
        return new BackupInspection(
            envelope.Encrypted,
            envelope.Sanitized,
            envelope.SchemaVersion,
            envelope.AppVersion ?? "",
            envelope.ExportedAt);
    }

    /// <summary>解析并迁移备份配置；脱敏备份会自动保留本机现有密钥，防止误清空。</summary>
    public static BackupImportResult ParseForImport(string json, AppSettings? currentLocal, string? passphrase = null)
    {
        var envelope = ParseEnvelope(json);
        AppSettings? imported;

        if (envelope.Encrypted)
        {
            if (string.IsNullOrEmpty(passphrase))
                throw new InvalidOperationException("该备份已加密，请输入口令。");
            imported = DecryptPayload(envelope.Payload!, passphrase);
        }
        else
        {
            imported = envelope.Settings;
        }

        if (imported is null)
            throw new InvalidOperationException("备份文件中不包含有效的设置内容。");
        if (imported.Version > AppSettings.CurrentVersion)
            throw new InvalidOperationException(
                $"备份配置版本（v{imported.Version}）高于当前程序支持的版本（v{AppSettings.CurrentVersion}），请先升级程序后再导入。");

        // 防御性清理可能残留的不可解密 dpapi: 密文，避免跨机导入后落盘失败
        if (imported.CaptureRedactionKeywords.StartsWith("dpapi:", StringComparison.Ordinal))
            imported.CaptureRedactionKeywords = "";
        foreach (var p in imported.Providers)
            foreach (var key in p.Options.Keys.ToList())
                if (ProviderMeta.IsSecret(key) && p.Options[key].StartsWith("dpapi:", StringComparison.Ordinal))
                    p.Options[key] = "";

        var preserved = 0;
        if (envelope.Sanitized && currentLocal is not null)
            preserved = PreserveLocalSecrets(imported, currentLocal);

        SettingsService.Migrate(imported);
        SettingsService.Normalize(imported);
        return new BackupImportResult(imported, envelope.Encrypted, envelope.Sanitized, preserved);
    }

    static SettingsBackupEnvelope ParseEnvelope(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("备份文件为空。");

        SettingsBackupEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize(json, SettingsJson.Default.SettingsBackupEnvelope);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("不是有效的 JSON 备份文件。");
        }

        if (envelope is null || !string.Equals(envelope.Format, SettingsBackupEnvelope.FormatId, StringComparison.Ordinal))
            throw new InvalidOperationException("不是闪译配置备份文件（缺少有效格式标识）。");
        if (envelope.SchemaVersion < 1 || envelope.SchemaVersion > SettingsBackupEnvelope.CurrentSchemaVersion)
            throw new InvalidOperationException($"不支持的备份格式版本（schema v{envelope.SchemaVersion}），请升级程序后重试。");
        if (envelope.Encrypted && envelope.Payload is null)
            throw new InvalidOperationException("加密备份缺少密文载荷。");
        if (!envelope.Encrypted && envelope.Settings is null)
            throw new InvalidOperationException("备份缺少配置正文。");

        return envelope;
    }

    static AppSettings DecryptPayload(EncryptedBackupPayload payload, string passphrase)
    {
        if (!string.Equals(payload.Kdf, EncryptedBackupPayload.KdfName, StringComparison.Ordinal)
            || !string.Equals(payload.Cipher, EncryptedBackupPayload.CipherName, StringComparison.Ordinal))
            throw new InvalidOperationException("不支持的备份加密算法。");
        if (payload.Iterations is < MinIterations or > MaxIterations)
            throw new InvalidOperationException("备份密钥派生参数超出安全范围。");

        byte[] salt, nonce, tag, ciphertext;
        try
        {
            salt = Convert.FromBase64String(payload.Salt ?? "");
            nonce = Convert.FromBase64String(payload.Nonce ?? "");
            tag = Convert.FromBase64String(payload.Tag ?? "");
            ciphertext = Convert.FromBase64String(payload.Data ?? "");
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("加密备份已损坏（Base64 编码无效）。");
        }

        if (salt.Length != SaltBytes || nonce.Length != NonceBytes || tag.Length != TagBytes || ciphertext.Length == 0)
            throw new InvalidOperationException("加密备份已损坏（密文参数长度无效）。");

        var passBytes = Encoding.UTF8.GetBytes(passphrase);
        var key = Rfc2898DeriveBytes.Pbkdf2(passBytes, salt, payload.Iterations, HashAlgorithmName.SHA256, KeyBytes);
        var plaintext = new byte[ciphertext.Length];

        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext);
            var settingsJson = Encoding.UTF8.GetString(plaintext);
            return JsonSerializer.Deserialize(settingsJson, SettingsJson.Default.AppSettings)
                ?? throw new InvalidOperationException("解密后的配置内容为空。");
        }
        catch (CryptographicException)
        {
            throw new InvalidOperationException("口令错误或备份文件已被篡改。");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("解密成功但配置内容格式损坏。");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(passBytes);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    static void Sanitize(AppSettings s)
    {
        s.CaptureRedactionKeywords = "";
        s.CaptureRedactionKeywordsLocked = false;
        s.LastUpdateCheckUtc = null;
        s.Proxy = SanitizeProxy(s.Proxy);

        foreach (var p in s.Providers)
            foreach (var key in p.Options.Keys.ToList())
                if (ProviderMeta.IsSecret(key))
                    p.Options[key] = "";
    }

    static string SanitizeProxy(string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy)) return "";
        var trimmed = proxy.Trim();
        if (!trimmed.Contains('@')) return trimmed;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.UserInfo))
        {
            var builder = new UriBuilder(uri) { UserName = "", Password = "" };
            return builder.Uri.GetLeftPart(UriPartial.Authority);
        }
        return "";
    }

    static int PreserveLocalSecrets(AppSettings imported, AppSettings local)
    {
        var preserved = 0;
        foreach (var target in imported.Providers)
        {
            var match = local.Providers.FirstOrDefault(p => string.Equals(p.Id, target.Id, StringComparison.Ordinal));
            if (match is null && local.Providers.Count(p => p.Kind == target.Kind) == 1
                && imported.Providers.Count(p => p.Kind == target.Kind) == 1)
            {
                match = local.Providers.First(p => p.Kind == target.Kind);
            }
            if (match is null) continue;

            foreach (var (key, value) in match.Options)
            {
                if (!ProviderMeta.IsSecret(key) || string.IsNullOrEmpty(value)) continue;
                if (!target.Options.TryGetValue(key, out var cur) || string.IsNullOrEmpty(cur))
                {
                    target.Options[key] = value;
                    preserved++;
                }
            }
        }

        if (string.IsNullOrEmpty(imported.CaptureRedactionKeywords)
            && !string.IsNullOrEmpty(local.CaptureRedactionKeywords)
            && !local.CaptureRedactionKeywordsLocked)
        {
            imported.CaptureRedactionKeywords = local.CaptureRedactionKeywords;
            preserved++;
        }
        return preserved;
    }

    static AppSettings Clone(AppSettings source)
    {
        var json = JsonSerializer.Serialize(source, SettingsJson.Default.AppSettings);
        return JsonSerializer.Deserialize(json, SettingsJson.Default.AppSettings)!;
    }
}
