using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Newtonsoft.Json;

namespace Enabot.PC;

internal sealed class EnabotCachedCookie
{
    public string Name { get; init; } = string.Empty;
    public string Value { get; init; } = string.Empty;
    public string Domain { get; init; } = string.Empty;
    public string Path { get; init; } = "/";
    public DateTime? ExpiresUtc { get; init; }
    public bool Secure { get; init; }
    public bool HttpOnly { get; init; }
}

internal sealed class EnabotCredentialCacheEntry
{
    public int Version { get; init; } = 1;
    public string ApiBaseUrl { get; init; } = string.Empty;
    public string Region { get; init; } = string.Empty;
    public string Account { get; init; } = string.Empty;
    public string UserId { get; init; } = string.Empty;
    public DateTime CreatedUtc { get; init; }
    public List<EnabotCachedCookie> Cookies { get; init; } = new();
}

/// <summary>
/// Stores the HTTP session cookie using the Windows current-user DPAPI.
/// Passwords, app keys, TUTK tokens and user_auth_token are intentionally not
/// persisted here.
/// </summary>
internal static class EnabotCredentialCache
{
    private const int CurrentVersion = 1;
    private const int CryptProtectUiForbidden = 0x1;

    private static readonly string CacheDirectory = Path.Combine(AppContext.BaseDirectory, "Cache");

    public static string CachePath => Path.Combine(CacheDirectory, "session.dat");

    public static bool TryLoad(
        string apiBaseUrl,
        string region,
        string? expectedAccount,
        CookieContainer cookies,
        out string account,
        out string userId,
        out int restoredCookieCount)
    {
        account = string.Empty;
        userId = string.Empty;
        restoredCookieCount = 0;

        try
        {
            if (!File.Exists(CachePath))
                return false;

            var protectedBytes = File.ReadAllBytes(CachePath);
            var jsonBytes = UnprotectForCurrentUser(protectedBytes);
            var entry = JsonConvert.DeserializeObject<EnabotCredentialCacheEntry>(
                System.Text.Encoding.UTF8.GetString(jsonBytes));
            if (entry is null ||
                entry.Version != CurrentVersion ||
                !string.Equals(entry.ApiBaseUrl, apiBaseUrl, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(entry.Region, region, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(entry.UserId) ||
                string.IsNullOrWhiteSpace(entry.Account) ||
                entry.Cookies.Count == 0)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(expectedAccount) &&
                !string.Equals(
                    entry.Account.Trim(), expectedAccount.Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            foreach (var cachedCookie in entry.Cookies)
            {
                if (string.IsNullOrWhiteSpace(cachedCookie.Name) ||
                    string.IsNullOrWhiteSpace(cachedCookie.Domain))
                {
                    continue;
                }

                if (cachedCookie.ExpiresUtc is DateTime expiresUtc &&
                    expiresUtc <= DateTime.UtcNow)
                {
                    continue;
                }

                try
                {
                    var cookie = new Cookie(
                        cachedCookie.Name,
                        cachedCookie.Value ?? string.Empty,
                        string.IsNullOrWhiteSpace(cachedCookie.Path)
                            ? "/"
                            : cachedCookie.Path,
                        cachedCookie.Domain)
                    {
                        Secure = cachedCookie.Secure,
                        HttpOnly = cachedCookie.HttpOnly
                    };
                    if (cachedCookie.ExpiresUtc is DateTime cookieExpiresUtc)
                        cookie.Expires = cookieExpiresUtc.ToLocalTime();
                    cookies.Add(cookie);
                    restoredCookieCount++;
                }
                catch (CookieException)
                {
                    // Ignore one malformed/obsolete cookie; another valid
                    // cookie may still be sufficient for the API session.
                }
            }

            if (restoredCookieCount == 0)
                return false;

            account = entry.Account.Trim();
            userId = entry.UserId.Trim();
            return true;
        }
        catch
        {
            account = string.Empty;
            userId = string.Empty;
            restoredCookieCount = 0;
            return false;
        }
    }

    public static int Save(
        string apiBaseUrl,
        string region,
        string account,
        string userId,
        CookieContainer cookies,
        Uri requestUri)
    {
        var cookieEntries = cookies
            .GetCookies(requestUri)
            .Cast<Cookie>()
            .Where(static cookie => !cookie.Expired)
            .Select(static cookie => new EnabotCachedCookie
            {
                Name = cookie.Name,
                Value = cookie.Value,
                Domain = cookie.Domain,
                Path = string.IsNullOrWhiteSpace(cookie.Path) ? "/" : cookie.Path,
                ExpiresUtc = cookie.Expires == DateTime.MinValue
                    ? null
                    : cookie.Expires.ToUniversalTime(),
                Secure = cookie.Secure,
                HttpOnly = cookie.HttpOnly
            })
            .ToList();

        if (cookieEntries.Count == 0)
            return 0;

        var entry = new EnabotCredentialCacheEntry
        {
            Version = CurrentVersion,
            ApiBaseUrl = apiBaseUrl,
            Region = region,
            Account = account.Trim(),
            UserId = userId.Trim(),
            CreatedUtc = DateTime.UtcNow,
            Cookies = cookieEntries
        };
        var jsonBytes = System.Text.Encoding.UTF8.GetBytes(
            JsonConvert.SerializeObject(entry));
        var protectedBytes = ProtectForCurrentUser(jsonBytes);

        Directory.CreateDirectory(CacheDirectory);
        var temporaryPath = CachePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporaryPath, protectedBytes);
            File.Move(temporaryPath, CachePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            catch
            {
                // The successfully moved cache is still valid if cleanup fails.
            }
        }

        return cookieEntries.Count;
    }

    public static void Clear()
    {
        try
        {
            if (File.Exists(CachePath))
                File.Delete(CachePath);
        }
        catch
        {
            // Cache cleanup must not hide the original authentication error.
        }
    }

    internal static byte[] ProtectForCurrentUser(byte[] input)
    {
        var inputPointer = Marshal.AllocHGlobal(input.Length);
        try
        {
            Marshal.Copy(input, 0, inputPointer, input.Length);
            var inputBlob = new DataBlob
            {
                cbData = input.Length,
                pbData = inputPointer
            };
            if (!CryptProtectData(
                    ref inputBlob,
                    null,
                    nint.Zero,
                    nint.Zero,
                    nint.Zero,
                    CryptProtectUiForbidden,
                    out var outputBlob))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            try
            {
                var output = new byte[outputBlob.cbData];
                Marshal.Copy(outputBlob.pbData, output, 0, output.Length);
                return output;
            }
            finally
            {
                if (outputBlob.pbData != 0)
                    LocalFree(outputBlob.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inputPointer);
        }
    }

    internal static byte[] UnprotectForCurrentUser(byte[] input)
    {
        var inputPointer = Marshal.AllocHGlobal(input.Length);
        try
        {
            Marshal.Copy(input, 0, inputPointer, input.Length);
            var inputBlob = new DataBlob
            {
                cbData = input.Length,
                pbData = inputPointer
            };
            if (!CryptUnprotectData(
                    ref inputBlob,
                    nint.Zero,
                    nint.Zero,
                    nint.Zero,
                    nint.Zero,
                    CryptProtectUiForbidden,
                    out var outputBlob))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            try
            {
                var output = new byte[outputBlob.cbData];
                Marshal.Copy(outputBlob.pbData, output, 0, output.Length);
                return output;
            }
            finally
            {
                if (outputBlob.pbData != 0)
                    LocalFree(outputBlob.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inputPointer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public nint pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint hMem);
}
