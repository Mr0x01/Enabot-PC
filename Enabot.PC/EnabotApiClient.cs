using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Enabot.PC;

internal sealed record EnabotRegionSettings(
    string ApiBaseUrl,
    AccountRegion Region,
    string Language,
    string AccessKeySecretS2,
    string BodyEncryptKeyS2);

internal sealed record EnabotRobot(
    int RobotId,
    string RobotName,
    string Model,
    string MachineVersion,
    int State) : ITutkDevice
{
    public string Udid { get; init; } = string.Empty;
    public string Account { get; init; } = string.Empty;
    public string Password { get; init; } = string.Empty;
    public string Tkid { get; init; } = string.Empty;

    public string VideoTransport => "TUTK/P2P";

    public override string ToString()
    {
        var rawId = RobotId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var maskedId = SensitiveDataMasker.MaskRobotId(RobotId);
        var displayName = SensitiveDataMasker.RedactKnownValue(RobotName, rawId, maskedId);
        return string.IsNullOrWhiteSpace(displayName)
            ? $"Robot {maskedId}"
            : $"{displayName} (ID: {maskedId})";
    }
}

internal sealed record LoginResult(string UserId, JToken Response);

internal sealed class EnabotSessionExpiredException : InvalidOperationException
{
    public EnabotSessionExpiredException(string message) : base(message)
    {
    }
}

/// <summary>
/// The subset of the Enabot cloud protocol needed by the Enabot PC.
/// Login uses the APK's AES-GCM encrypted S2 request format.
/// </summary>
internal sealed class EnabotApiClient : IDisposable
{
    private const string AppKind = "Android";
    private const string SignatureVersion = "1.1";
    private const string SignatureMethod = "SHA1";

    private readonly HttpClient _httpClient;
    private readonly TutkDiagnosticLog _diagnosticLog;
    private readonly CookieContainer _cookies = new();
    private readonly AppSettings _appSettings;
    private readonly EnabotRegionSettings _settings;
    private readonly Uri _apiBaseUri;
    private string _userId = string.Empty;
    private bool _disposed;

    public EnabotApiClient(
        AppSettings settings)
    {
        _appSettings = settings.Clone();
        _settings = CreateRegionSettings(_appSettings);
        _diagnosticLog = new TutkDiagnosticLog(_appSettings.DiagnosticLogPath);
        _apiBaseUri = new Uri(_settings.ApiBaseUrl);

        var handler = new HttpClientHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.All
        };

        _httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri(_settings.ApiBaseUrl),
            Timeout = TimeSpan.FromSeconds(30)
        };
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", _settings.Language);
    }

    public string UserId => _userId;

    public bool TryRestoreCachedSession(
        string? expectedAccount,
        out string cachedAccount)
    {
        var restored = EnabotCredentialCache.TryLoad(
            _settings.ApiBaseUrl,
            _settings.Region.Code,
            expectedAccount,
            _cookies,
            out cachedAccount,
            out var userId,
            out var cookieCount);
        if (!restored)
        {
            cachedAccount = string.Empty;
            return false;
        }

        _userId = userId;
        _diagnosticLog.Write("credential_cache_restored", new Dictionary<string, object?>
        {
            ["accountPresent"] = !string.IsNullOrWhiteSpace(cachedAccount),
            ["userIdBytes"] = Encoding.UTF8.GetByteCount(_userId),
            ["cookieCount"] = cookieCount
        });
        return true;
    }

    public void ClearCachedSession()
    {
        EnabotCredentialCache.Clear();
        _userId = string.Empty;
    }
    public async Task<IReadOnlyList<EnabotRobot>> GetRobotsAsync(
        CancellationToken cancellationToken = default)
    {
        // MeViewModel.d() in APK 2.1.33 calls GET /api/v1/robots/robot/.
        var response = await GetJsonAsync("/api/v1/robots/robot/", cancellationToken);
        // Some server responses return the binding item directly instead of
        // wrapping it in { "data": ... }. Accept both shapes.
        ThrowIfSessionExpired(response);
        var data = TryGetDataToken(response);
        if (data is null)
        {
            data = response is JObject direct && direct["robot"] is JObject
                ? direct
                : throw new InvalidOperationException("robots/robot response missing data or robot field.");
        }
        var robots = new List<EnabotRobot>();

        foreach (var item in UnwrapCollection(data))
        {
            // The robots/robot response used by 2.1.33 wraps the actual
            // DeviceInfo fields in an outer "robot" object on some servers.
            var robotObject = item["robot"] as JObject ?? item;
            var robotId = FindInt(robotObject, "robot_id")
                          ?? FindInt(robotObject, "robotId")
                          ?? FindInt(robotObject, "id")
                          ?? FindInt(item, "robot_id")
                          ?? FindInt(item, "robotId")
                          ?? FindInt(item, "id")
                          ?? FindInt(item, "device_id");
            if (robotId is null || robotId <= 0)
                continue;

            var robotName = FindString(robotObject, "robot_name")
                            ?? FindString(robotObject, "robotName")
                            ?? FindString(robotObject, "name")
                            ?? FindString(item, "robot_name")
                            ?? FindString(item, "robotName")
                            ?? FindString(item, "name")
                            ?? string.Empty;
            var model = FindStringAny(robotObject, "model_marketing_name", "model", "machine_model")
                        ?? FindStringAny(item, "model_marketing_name", "model", "machine_model")
                        ?? string.Empty;
            var machineVersion = FindString(robotObject, "machine_version")
                                  ?? FindString(robotObject, "machineVersion")
                                  ?? FindString(item, "machine_version")
                                  ?? FindString(item, "machineVersion")
                                  ?? string.Empty;
            var state = FindInt(robotObject, "state")
                        ?? FindInt(robotObject, "status")
                        ?? FindInt(item, "state")
                        ?? FindInt(item, "status")
                        ?? 0;

            // In the current robots/robot response:
            //   robot.tutk_uid                 -> device UID
            //   robot.tutk_token_identity       -> AV auth identity
            //   robot.tutk_token_value          -> AV auth token
            //   tutk_token_tkid (binding level) -> token id/metadata
            // Do not use device_id here; that is the Umeng app device id.
            var udid = FindStringAny(robotObject,
                                     "tutk_uid", "udid", "UDID", "uid",
                                     "device_uid", "deviceUid", "deviceUID")
                       ?? FindStringAny(item,
                                        "tutk_uid", "udid", "UDID", "uid",
                                        "device_uid", "deviceUid", "deviceUID")
                       ?? string.Empty;
            var account = FindStringAny(robotObject,
                                        "tutk_token_identity",
                                        "account", "view_account", "viewAccount",
                                        "tutk_account")
                          ?? FindStringAny(item,
                                           "tutk_token_identity",
                                           "account", "view_account", "viewAccount",
                                           "tutk_account")
                          ?? string.Empty;
            var password = FindStringAny(robotObject,
                                         "tutk_token_value",
                                         "pwd", "password", "view_pwd",
                                         "viewPasswd", "view_passwd", "tutk_password")
                           ?? FindStringAny(item,
                                            "tutk_token_value",
                                            "pwd", "password", "view_pwd",
                                            "viewPasswd", "view_passwd", "tutk_password")
                           ?? string.Empty;
            var tkid = FindStringAny(item,
                                     "tutk_token_tkid", "tkid", "tutk_id", "tutkId")
                       ?? FindStringAny(robotObject,
                                        "tutk_token_tkid", "tkid", "tutk_id", "tutkId")
                       ?? string.Empty;
            robots.Add(new EnabotRobot(robotId.Value, robotName, model, machineVersion, state)
            {
                Udid = udid,
                Account = account,
                Password = password,
                Tkid = tkid
            });
        }
        return robots;
    }

    internal Dictionary<string, object?> CreateLoginBody(string account, string password)
    {
        account = account.Trim();
        var body = new Dictionary<string, object?>
        {
            ["app_kind"] = AppKind,
            // Keep the API field for request-shape compatibility; the Enabot PC
            // does not use or expose an app token.
            ["app_token"] = string.Empty,
            ["language"] = _settings.Language,
            ["account"] = account.Trim(),
            ["password"] = password,
            ["login_region"] = _settings.Region.Code
        };
        if (account.Length >= 6 && account.All(char.IsAsciiDigit))
            body["phone_area"] = _settings.Region.DialCode;
        return body;
    }

    public async Task<LoginResult> LoginAsync(
        string account,
        string password,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(account))
            throw new ArgumentException("Enter your account.", nameof(account));
        if (string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("Enter your password.", nameof(password));

        var body = CreateLoginBody(account, password);

        var response = await PostEncryptedAsync("/api/v1/s1/users/login/", body, cancellationToken);
        // Some server responses return the binding item directly instead of
        // wrapping it in { "data": ... }. Accept both shapes.
        var data = TryGetDataToken(response);
        if (data is null)
        {
            data = response is JObject direct && direct["robot"] is JObject
                ? direct
                : throw new InvalidOperationException("robots/robot response missing data or robot field.");
        }
        var userId = FindString(response, "user_id")
                     ?? (data is not null ? FindString(data, "user_id") : null)
                     ?? FindString(response, "uid")
                     ?? string.Empty;
        _userId = userId;
        SaveCachedSession(account);
        return new LoginResult(userId, response);
    }

    private void SaveCachedSession(string account)
    {
        if (string.IsNullOrWhiteSpace(_userId))
            return;

        try
        {
            var cookieCount = EnabotCredentialCache.Save(
                _settings.ApiBaseUrl,
                _settings.Region.Code,
                account,
                _userId,
                _cookies,
                _apiBaseUri);
            _diagnosticLog.Write("credential_cache_saved", new Dictionary<string, object?>
            {
                ["accountPresent"] = !string.IsNullOrWhiteSpace(account),
                ["userIdBytes"] = Encoding.UTF8.GetByteCount(_userId),
                ["cookieCount"] = cookieCount
            });
        }
        catch (Exception exception)
        {
            _diagnosticLog.Write("credential_cache_save_error", new Dictionary<string, object?>
            {
                ["exceptionType"] = exception.GetType().FullName,
                ["message"] = exception.Message.Length > 240
                    ? exception.Message[..240]
                    : exception.Message
            });
        }
    }

    private async Task<JToken> PostEncryptedAsync(
        string path,
        IReadOnlyDictionary<string, object?> body,
        CancellationToken cancellationToken)
    {
        var encryptedBody = EncryptBody(body);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nonce = CreateNonce(11);
        var values = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["app_type"] = 2,
            ["data"] = encryptedBody,
            ["e_ver"] = "1.0",
            ["nonce"] = nonce,
            ["signature_method"] = SignatureMethod,
            ["signature_version"] = SignatureVersion,
            ["timestamp"] = timestamp
        };

        var canonicalWithLeadingAmpersand = new StringBuilder();
        foreach (var pair in values)
        {
            if (pair.Value is null) continue;
            AppendSignaturePair(canonicalWithLeadingAmpersand, pair.Key, pair.Value.ToString()!);
        }

        // The Android implementation starts every pair with '&' and removes only
        // the first one before constructing METHOD&PATH&QUERY.
        var canonical = canonicalWithLeadingAmpersand.ToString()[1..];
        var signatureInput = $"POST&{Encode(path)}&{Encode(canonical)}";
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(_settings.AccessKeySecretS2));
        // Android Base64 flag 2 is NO_WRAP; it keeps the trailing '=' padding.
        var signature = Convert.ToBase64String(
            hmac.ComputeHash(Encoding.UTF8.GetBytes(signatureInput)));

        var wrapper = new Dictionary<string, object?>
        {
            ["data"] = encryptedBody,
            ["app_type"] = 2,
            ["e_ver"] = "1.0",
            ["nonce"] = nonce,
            ["timestamp"] = timestamp,
            ["signature_version"] = SignatureVersion,
            ["signature_method"] = SignatureMethod,
            ["sign"] = signature
        };

        using var response = await _httpClient.PostAsync(path, JsonContent(wrapper), cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureHttpSuccess(response, text);

        var document = ParseJson(text, "Sign in");
        var encryptedResponse = FindString(document, "data");
        if (string.IsNullOrWhiteSpace(encryptedResponse))
            throw new InvalidOperationException("Missing encrypted field data field.");

        var decrypted = DecryptBody(encryptedResponse);
        var result = ParseJson(decrypted, "Decrypt response");
        var code = FindString(result, "code");
        if (!string.Equals(code, "193100", StringComparison.Ordinal))
        {
            var message = FindString(result, "message") ?? FindString(result, "msg");
            throw new InvalidOperationException(
                $"Sign-in failed. Server code={code ?? "unknown"}{(string.IsNullOrWhiteSpace(message) ? string.Empty : ": " + message)}");
        }

        return result;
    }

    private async Task<JToken> GetJsonAsync(
        string path,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(path, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureHttpSuccess(response, text);
        return ParseJson(text, path);
    }
    private string EncryptBody(IReadOnlyDictionary<string, object?> body)
    {
        var plaintext = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(body, JsonSettings));
        var iv = RandomNumberGenerator.GetBytes(16);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        // The APK uses a 16-byte GCM IV. AesGcm on this runtime only accepts
        // a 12-byte nonce, so use the compatibility implementation below.
        AesGcmCompat.Encrypt(GetBodyKey(), iv, plaintext, ciphertext, tag);

        var output = new byte[iv.Length + ciphertext.Length + tag.Length];
        Buffer.BlockCopy(iv, 0, output, 0, iv.Length);
        Buffer.BlockCopy(ciphertext, 0, output, iv.Length, ciphertext.Length);
        Buffer.BlockCopy(tag, 0, output, iv.Length + ciphertext.Length, tag.Length);
        // Android Base64 flag 2 is NO_WRAP; it keeps '=' padding.
        return Convert.ToBase64String(output);
    }

    private string DecryptBody(string encoded)
    {
        var input = Convert.FromBase64String(PadBase64(encoded));
        if (input.Length < 32)
            throw new InvalidOperationException("Invalid encrypted response length.");

        var iv = input[..16];
        var tag = input[^16..];
        var ciphertext = input[16..^16];
        var plaintext = new byte[ciphertext.Length];
        AesGcmCompat.Decrypt(GetBodyKey(), iv, ciphertext, tag, plaintext);
        return Encoding.UTF8.GetString(plaintext);
    }

    private byte[] GetBodyKey()
    {
        var utf8 = Encoding.UTF8.GetBytes(_settings.BodyEncryptKeyS2);
        if (utf8.Length is not (16 or 24 or 32))
            throw new InvalidOperationException("bodyEncryptKeyS2 invalid length for AES key.");
        return utf8;
    }

    private static EnabotRegionSettings CreateRegionSettings(AppSettings appSettings)
    {
        var region = AccountRegion.Resolve(appSettings.LoginRegion);
        var bodyKey = appSettings.BodyEncryptKeyS2;
        var accessKey = appSettings.AccessKeySecretS2;
        if (string.IsNullOrWhiteSpace(bodyKey) || string.IsNullOrWhiteSpace(accessKey))
            throw new InvalidOperationException("In Settings, enter bodyEncryptKeyS2 and accessKeySecretS2.");

        return new EnabotRegionSettings(
            string.IsNullOrWhiteSpace(appSettings.ApiBaseUrl)
                ? region.DefaultApi
                : appSettings.ApiBaseUrl,
            region,
            region.IsChina ? "zh-hans" : "en",
            accessKey,
            bodyKey);
    }

    private static StringContent JsonContent(object value) => new(
        JsonConvert.SerializeObject(value, JsonSettings), Encoding.UTF8, "application/json");

    private static JToken ParseJson(string text, string operation)
    {
        try
        {
            return JToken.Parse(text);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                $"{operation}response is invalid JSON.Response: {Limit(text)}", exception);
        }
    }

    private static JToken GetDataToken(JToken root)
    {
        var data = TryGetDataToken(root);
        if (data is null)
            throw new InvalidOperationException("Server response missing data field.");
        return data;
    }

    private static JToken? TryGetDataToken(JToken root)
    {
        if (root is not JObject rootObject)
            return null;

        var data = rootObject["data"];
        if (data is null)
            return null;
        if (data is JObject dataObject && dataObject["data"] is JToken nested)
            return nested;
        return data;
    }

    private static string? FindString(JToken element, string propertyName)
    {
        if (element is not JObject objectValue)
            return null;

        var property = objectValue[propertyName];
        if (property is null || property.Type is JTokenType.Null or JTokenType.Undefined)
            return null;

        return property.Type switch
        {
            JTokenType.String => property.Value<string>(),
            JTokenType.Integer or JTokenType.Float => property.ToString(Formatting.None),
            _ => null
        };
    }

    private static string? FindStringAny(JToken element, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            var value = FindString(element, propertyName);
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }
    private static int? FindInt(JToken element, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            var text = FindString(element, propertyName);
            if (text is not null && int.TryParse(text, out var number))
                return number;
        }

        return null;
    }

    private static IReadOnlyList<JToken> UnwrapCollection(JToken element)
    {
        if (element is JArray array)
            return array.Children().ToArray();

        if (element is not JObject objectValue)
            return Array.Empty<JToken>();

        // Accept the common list wrappers used by the API and by different
        // server revisions, while still supporting a single robot object.
        foreach (var propertyName in new[]
                 { "results", "list", "robots", "robot_list", "devices", "items", "data" })
        {
            var nested = objectValue[propertyName];
            if (nested is not null)
                return UnwrapCollection(nested);
        }

        return new[] { element };
    }
    private static void EnsureHttpSuccess(HttpResponseMessage response, string text)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}.Response: {Limit(text)}");
        }
    }

    private static string CreateNonce(int length)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        var bytes = RandomNumberGenerator.GetBytes(length);
        return new string(bytes.Select(value => alphabet[value % alphabet.Length]).ToArray());
    }

    private static void AppendSignaturePair(StringBuilder builder, string key, string value)
    {
        builder.Append('&').Append(Encode(key)).Append('=').Append(Encode(value));
    }

    // Mirrors the APK h3.b(): RFC3986 encoding after Java URLEncoder normalization.
    private static string Encode(string value)
    {
        const string hex = "0123456789ABCDEF";
        var bytes = Encoding.UTF8.GetBytes(value);
        var builder = new StringBuilder(bytes.Length);
        foreach (var valueByte in bytes)
        {
            var character = (char)valueByte;
            if ((character is >= 'A' and <= 'Z') ||
                (character is >= 'a' and <= 'z') ||
                (character is >= '0' and <= '9') ||
                character is '-' or '_' or '.' or '~')
            {
                builder.Append(character);
            }
            else
            {
                builder.Append('%')
                    .Append(hex[valueByte >> 4])
                    .Append(hex[valueByte & 0x0F]);
            }
        }

        return builder.ToString();
    }

    private static string PadBase64(string value)
    {
        var normalized = value.Replace('-', '+').Replace('_', '/');
        return normalized.PadRight(normalized.Length + ((4 - normalized.Length % 4) % 4), '=');
    }

    private static string Limit(string value) => value.Length <= 500 ? value : value[..500] + "…";

    private static void ThrowIfSessionExpired(JToken response)
    {
        if (string.Equals(
                FindString(response, "code"),
                "193111",
                StringComparison.Ordinal))
        {
            var message = FindString(response, "msg") ?? FindString(response, "message");
            throw new EnabotSessionExpiredException(
                "Session expired"
                + (string.IsNullOrWhiteSpace(message) ? string.Empty : $": {message}"));
        }
    }

    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        Formatting = Formatting.None,
        NullValueHandling = NullValueHandling.Include,
        MissingMemberHandling = MissingMemberHandling.Ignore
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _httpClient.Dispose();
    }
}

internal static class AesGcmCompat
{
    public static void Encrypt(
        byte[] key,
        byte[] nonce,
        byte[] plaintext,
        byte[] ciphertext,
        byte[] tag)
    {
        if (ciphertext.Length != plaintext.Length)
            throw new ArgumentException("Ciphertext and plaintext lengths must match.", nameof(ciphertext));
        if (tag.Length != 16)
            throw new ArgumentException("GCM tag must be 16 bytes.", nameof(tag));

        using var aes = CreateAes(key);
        var hashSubkey = EncryptBlock(aes, new byte[16]);
        var j0 = ComputeInitialCounter(nonce, hashSubkey);
        Crypt(aes, j0, plaintext, ciphertext);

        var hash = ComputeHash(hashSubkey, ReadOnlySpan<byte>.Empty, ciphertext);
        var encryptedJ0 = EncryptBlock(aes, j0);
        for (var i = 0; i < tag.Length; i++)
            tag[i] = (byte)(encryptedJ0[i] ^ hash[i]);
    }

    public static void Decrypt(
        byte[] key,
        byte[] nonce,
        byte[] ciphertext,
        byte[] tag,
        byte[] plaintext)
    {
        if (plaintext.Length != ciphertext.Length)
            throw new ArgumentException("Plaintext and ciphertext lengths must match.", nameof(plaintext));
        if (tag.Length != 16)
            throw new ArgumentException("GCM tag must be 16 bytes.", nameof(tag));

        using var aes = CreateAes(key);
        var hashSubkey = EncryptBlock(aes, new byte[16]);
        var j0 = ComputeInitialCounter(nonce, hashSubkey);
        var hash = ComputeHash(hashSubkey, ReadOnlySpan<byte>.Empty, ciphertext);
        var encryptedJ0 = EncryptBlock(aes, j0);
        Span<byte> expectedTag = stackalloc byte[16];
        for (var i = 0; i < expectedTag.Length; i++)
            expectedTag[i] = (byte)(encryptedJ0[i] ^ hash[i]);

        if (!CryptographicOperations.FixedTimeEquals(expectedTag, tag))
            throw new CryptographicException("GCM authentication tag verification failed.");

        Crypt(aes, j0, ciphertext, plaintext);
    }

    private static Aes CreateAes(byte[] key)
    {
        var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        return aes;
    }

    private static byte[] EncryptBlock(Aes aes, byte[] block)
    {
        var output = new byte[16];
        using var encryptor = aes.CreateEncryptor();
        encryptor.TransformBlock(block, 0, 16, output, 0);
        return output;
    }

    private static void Crypt(Aes aes, byte[] j0, ReadOnlySpan<byte> input, byte[] output)
    {
        var counter = (byte[])j0.Clone();
        using var encryptor = aes.CreateEncryptor();
        var block = new byte[16];
        var offset = 0;
        while (offset < input.Length)
        {
            IncrementCounter(counter);
            encryptor.TransformBlock(counter, 0, 16, block, 0);
            var count = Math.Min(16, input.Length - offset);
            for (var i = 0; i < count; i++)
                output[offset + i] = (byte)(input[offset + i] ^ block[i]);
            offset += count;
        }
    }

    private static byte[] ComputeInitialCounter(byte[] nonce, byte[] hashSubkey)
    {
        if (nonce.Length == 12)
        {
            var j0 = new byte[16];
            Buffer.BlockCopy(nonce, 0, j0, 0, nonce.Length);
            j0[15] = 1;
            return j0;
        }

        var paddedLength = ((nonce.Length + 15) / 16) * 16;
        var ivData = new byte[paddedLength + 16];
        Buffer.BlockCopy(nonce, 0, ivData, 0, nonce.Length);
        BinaryPrimitives.WriteUInt64BigEndian(
            ivData.AsSpan(paddedLength + 8, 8), (ulong)nonce.Length * 8);
        return GHash(hashSubkey, ivData);
    }

    private static byte[] ComputeHash(
        byte[] hashSubkey,
        ReadOnlySpan<byte> additionalAuthenticatedData,
        ReadOnlySpan<byte> ciphertext)
    {
        var aadPaddedLength = ((additionalAuthenticatedData.Length + 15) / 16) * 16;
        var ciphertextPaddedLength = ((ciphertext.Length + 15) / 16) * 16;
        var data = new byte[aadPaddedLength + ciphertextPaddedLength + 16];
        additionalAuthenticatedData.CopyTo(data.AsSpan());
        ciphertext.CopyTo(data.AsSpan(aadPaddedLength));
        BinaryPrimitives.WriteUInt64BigEndian(
            data.AsSpan(aadPaddedLength + ciphertextPaddedLength, 8),
            (ulong)additionalAuthenticatedData.Length * 8);
        BinaryPrimitives.WriteUInt64BigEndian(
            data.AsSpan(aadPaddedLength + ciphertextPaddedLength + 8, 8),
            (ulong)ciphertext.Length * 8);
        return GHash(hashSubkey, data);
    }

    private static byte[] GHash(byte[] hashSubkey, byte[] data)
    {
        var state = new byte[16];
        var block = new byte[16];
        for (var offset = 0; offset < data.Length; offset += 16)
        {
            Array.Clear(block, 0, block.Length);
            var count = Math.Min(16, data.Length - offset);
            Buffer.BlockCopy(data, offset, block, 0, count);
            XorInto(state, block);
            Multiply(state, hashSubkey);
        }
        return state;
    }

    private static void XorInto(byte[] target, byte[] value)
    {
        for (var i = 0; i < 16; i++)
            target[i] ^= value[i];
    }

    private static void Multiply(byte[] x, byte[] y)
    {
        var z = new byte[16];
        var v = (byte[])y.Clone();
        for (var bit = 0; bit < 128; bit++)
        {
            if ((x[bit / 8] & (1 << (7 - bit % 8))) != 0)
                XorInto(z, v);

            var leastSignificantBit = (v[15] & 1) != 0;
            for (var i = 15; i > 0; i--)
                v[i] = (byte)((v[i] >> 1) | ((v[i - 1] & 1) << 7));
            v[0] >>= 1;
            if (leastSignificantBit)
                v[0] ^= 0xE1;
        }
        Buffer.BlockCopy(z, 0, x, 0, 16);
    }

    private static void IncrementCounter(byte[] counter)
    {
        for (var i = 15; i >= 12; i--)
        {
            if (++counter[i] != 0)
                break;
        }
    }
}
