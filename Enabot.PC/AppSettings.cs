using System.Text;
using Newtonsoft.Json;

namespace Enabot.PC;

internal sealed record ServiceProfile(string Url, string LoginKey, string SigningKey, string License, string AuthKey);

internal sealed class AppSettings : ITutkSettings
{
    public string LoginRegion { get; set; } = "CN";
    public ServiceProfile? InactiveProfile { get; set; }

    private ServiceProfile Snapshot() =>
        new(ApiBaseUrl, BodyEncryptKeyS2, AccessKeySecretS2, TutkLicense, TutkAuthKey);

    public void SwitchRegion(AccountRegion region)
    {
        if (AccountRegion.Resolve(LoginRegion).IsChina != region.IsChina)
        {
            var next = InactiveProfile ?? new AppSettings { ApiBaseUrl = region.DefaultApi }.Snapshot();
            InactiveProfile = Snapshot();
            ApiBaseUrl = next.Url;
            BodyEncryptKeyS2 = next.LoginKey;
            AccessKeySecretS2 = next.SigningKey;
            TutkLicense = next.License;
            TutkAuthKey = next.AuthKey;
        }
        LoginRegion = region.Code;
        TutkRegionCode = region.Code.ToLowerInvariant();
    }

    public string ApiBaseUrl { get; set; } = "https://ebo.enabotserver.com";
    public string BodyEncryptKeyS2 { get; set; } = string.Empty;
    public string AccessKeySecretS2 { get; set; } = string.Empty;
    public string TutkLicense { get; set; } = string.Empty;

    public AppSettings()
    {
        LoadMissingKeysFromEnvironment();
        var key = Environment.GetEnvironmentVariable("FAKEROLA_TUTK_AUTH_KEY")?.Trim();
        if (IsValidAuthKey(key)) TutkAuthKey = key!;
    }

    [System.Runtime.Serialization.OnDeserialized]
    private void LoadEnvironmentDefaults(System.Runtime.Serialization.StreamingContext context) => LoadMissingKeysFromEnvironment();

    // Only fill empty settings from explicitly configured environment variables.
    private void LoadMissingKeysFromEnvironment()
    {
        if (string.IsNullOrWhiteSpace(BodyEncryptKeyS2))
            BodyEncryptKeyS2 = InitialValue("FAKEROLA_BODY_KEY_S2");
        if (string.IsNullOrWhiteSpace(AccessKeySecretS2))
            AccessKeySecretS2 = InitialValue("FAKEROLA_ACCESS_KEY_S2");
        if (string.IsNullOrWhiteSpace(TutkLicense))
            TutkLicense = InitialValue("FAKEROLA_TUTK_LICENSE");
    }

    private static string InitialValue(string variable)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        return value?.Trim() ?? string.Empty;
    }

    [JsonProperty("IotcAuthKey")]
    public string TutkAuthKey { get; set; } = string.Empty;

    // Older settings stored a placeholder that the connection code ignored.
    [JsonProperty("TutkAuthKey")]
    private string? LegacyAuthKey
    {
        set
        {
            if (!string.IsNullOrWhiteSpace(value) && value.Trim() != "00000000")
                TutkAuthKey = value.Trim();
        }
    }

    internal static bool IsValidAuthKey(string? key) =>
        key is { Length: 8 } && key.All(char.IsAsciiLetterOrDigit);

    public string TutkDirectory { get; set; } = string.Empty;
    public string DiagnosticLogPath { get; set; } = string.Empty;
    public string TutkRegionCode { get; set; } = "cn";
    public string NativeLogPath { get; set; } = string.Empty;
    public int AvChannel { get; set; } = 0;
    public int AvTimeoutSeconds { get; set; } = 10;
    public int AvResend { get; set; } = 1;
    public int AvBufferBytes { get; set; } = 10 * 1024 * 1024;
    public int AvSecurityMode { get; set; } = 2;
    public int AvAuthType { get; set; } = 1;
    public string AvTextEncoding { get; set; } = "ansi";
    public int TutkInitUdpPort { get; set; } = 0;
    public int TutkAvMaxChannels { get; set; } = 64;
    public string RdtHeartbeatMode { get; set; } = "heartbeat";
    public int VideoTargetBufferMs { get; set; } = 125;

    public static AppSettings Load()
    {
        var settings = AppSettingsStore.TryLoad(out var saved)
            ? saved
            : new AppSettings();
        settings.ApplyEnvironmentOverrides();
        settings.Normalize();
        return settings;
    }

    public AppSettings Clone() => (AppSettings)MemberwiseClone();

    internal void ApplyEnvironmentOverrides()
    {
        ApplyStringOverride("FAKEROLA_API_BASE", value => ApiBaseUrl = value);
        ApplyStringOverride("FAKEROLA_TUTK_DIR", value => TutkDirectory = value);
        ApplyStringOverride("FAKEROLA_TUTK_DIAGNOSTIC_LOG", value => DiagnosticLogPath = value);
        ApplyStringOverride("FAKEROLA_TUTK_REGION_CODE", value => TutkRegionCode = value);
        ApplyStringOverride("FAKEROLA_TUTK_NATIVE_LOG_PATH", value => NativeLogPath = value);
        ApplyStringOverride("FAKEROLA_TUTK_AV_TEXT_ENCODING", value => AvTextEncoding = value);
        ApplyStringOverride("FAKEROLA_TUTK_RDT_MODE", value => RdtHeartbeatMode = value);

        ApplyIntOverride("FAKEROLA_TUTK_AV_CHANNEL", 0, 127, value => AvChannel = value);
        ApplyIntOverride("FAKEROLA_TUTK_AV_TIMEOUT", 1, 120, value => AvTimeoutSeconds = value);
        ApplyIntOverride("FAKEROLA_TUTK_AV_RESEND", 0, 1, value => AvResend = value);
        ApplyIntOverride("FAKEROLA_TUTK_AV_BUFFER_BYTES", 0, 64 * 1024 * 1024,
            value => AvBufferBytes = value);
        ApplyIntOverride("FAKEROLA_TUTK_AV_SECURITY_MODE", 0, 2,
            value => AvSecurityMode = value);
        ApplyIntOverride("FAKEROLA_TUTK_AV_AUTH_TYPE", 0, 2, value => AvAuthType = value);
        ApplyIntOverride("FAKEROLA_TUTK_INIT_UDP_PORT", 0, 65_535,
            value => TutkInitUdpPort = value);
        ApplyIntOverride("FAKEROLA_TUTK_AV_MAX_CHANNELS", 1, 128,
            value => TutkAvMaxChannels = value);
        ApplyIntOverride("FAKEROLA_VIDEO_TARGET_BUFFER_MS", 100, 150,
            value => VideoTargetBufferMs = value);
    }

    private static string LocalLogPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path.Trim()));
        if (name is "" or "." or "..") return string.Empty;
        return Path.Combine(AppContext.BaseDirectory, "Logs", name);
    }

    public void Normalize()
    {
        LoginRegion = AccountRegion.Resolve(LoginRegion).Code;
        ApiBaseUrl = ApiBaseUrl.Trim();
        BodyEncryptKeyS2 = BodyEncryptKeyS2.Trim();
        AccessKeySecretS2 = AccessKeySecretS2.Trim();
        TutkDirectory = TutkDirectory.Trim();
        TutkLicense = TutkLicense.Trim();
        TutkAuthKey = TutkAuthKey.Trim();
        DiagnosticLogPath = LocalLogPath(DiagnosticLogPath);
        TutkRegionCode = (TutkRegionCode ?? string.Empty).Trim();
        NativeLogPath = LocalLogPath(NativeLogPath);
        AvTextEncoding = AvTextEncoding.Trim().ToLowerInvariant() switch
        {
            "utf8" or "utf-8" => "utf8",
            _ => "ansi"
        };
        AvChannel = Math.Clamp(AvChannel, 0, 127);
        AvTimeoutSeconds = Math.Clamp(AvTimeoutSeconds, 1, 120);
        AvResend = Math.Clamp(AvResend, 0, 1);
        AvBufferBytes = Math.Clamp(AvBufferBytes, 0, 64 * 1024 * 1024);
        AvSecurityMode = Math.Clamp(AvSecurityMode, 0, 2);
        AvAuthType = Math.Clamp(AvAuthType, 0, 2);
        TutkInitUdpPort = Math.Clamp(TutkInitUdpPort, 0, 65_535);
        TutkAvMaxChannels = Math.Clamp(TutkAvMaxChannels, 1, 128);
        VideoTargetBufferMs = Math.Clamp(VideoTargetBufferMs, 100, 150);
        RdtHeartbeatMode = (RdtHeartbeatMode ?? "heartbeat").Trim().ToLowerInvariant();
        if (RdtHeartbeatMode is not ("off" or "read" or "heartbeat"))
            RdtHeartbeatMode = "heartbeat";
    }

    public void Save()
    {
        Normalize();
        AppSettingsStore.Save(this);
    }

    private static void ApplyStringOverride(string name, Action<string> setter)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (value is not null)
            setter(value.Trim());
    }

    private static void ApplyIntOverride(
        string name, int min, int max, Action<int> setter)
    {
        var value = Environment.GetEnvironmentVariable(name)?.Trim();
        if (int.TryParse(value, out var parsed) && parsed >= min && parsed <= max)
            setter(parsed);
    }
}

internal static class AppSettingsStore
{
    private static readonly string DirectoryPath = Path.Combine(AppContext.BaseDirectory, "Config");
    private static readonly string FilePath = Path.Combine(DirectoryPath, "settings.dat");

    public static bool TryLoad(out AppSettings settings)
    {
        settings = new AppSettings();
        try
        {
            if (!File.Exists(FilePath)) return false;
            var json = Encoding.UTF8.GetString(
                EnabotCredentialCache.UnprotectForCurrentUser(File.ReadAllBytes(FilePath)));
            settings = JsonConvert.DeserializeObject<AppSettings>(json)
                       ?? new AppSettings();
            return true;
        }
        catch
        {
            settings = new AppSettings();
            return false;
        }
    }

    public static void Save(AppSettings settings)
    {
        var protectedBytes = EnabotCredentialCache.ProtectForCurrentUser(
            Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(settings)));
        Directory.CreateDirectory(DirectoryPath);
        var temporaryPath = FilePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporaryPath, protectedBytes);
            File.Move(temporaryPath, FilePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
            catch
            {
            }
        }
    }
}

