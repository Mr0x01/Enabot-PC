using System.Globalization;
using System.Text.RegularExpressions;

namespace Enabot.Tutk;

internal static class SensitiveDataMasker
{
    private static readonly HashSet<string> IdentifierFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "robotId", "robot_id", "deviceId", "device_id", "userId", "user_id"
    };

    private static readonly HashSet<string> SecretFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "token", "appToken", "app_token", "userAuthToken",
        "user_auth_token", "userAuthTokenKey", "user_auth_token_key"
    };

    public static string MaskRobotId(int robotId) =>
        MaskIdentifier(robotId.ToString(CultureInfo.InvariantCulture));

    public static string MaskAccount(string? account) => MaskIdentifier(account);

    public static string MaskIdentifier(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        if (value.Length <= 2)
            return new string('*', value.Length);

        return string.Concat(value[0], new string('*', value.Length - 2), value[^1]);
    }

    public static string RedactKnownValue(
        string text,
        string? value,
        string replacement,
        bool ignoreCase = false)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(value) || value.Length < 3)
            return text;

        if (value.All(char.IsDigit))
        {
            if (value.Length < 5)
                return text;

            var pattern = $"(?<!\\d){Regex.Escape(value)}(?!\\d)";
            return Regex.Replace(text, pattern, replacement, RegexOptions.CultureInvariant);
        }

        return text.Replace(
            value,
            replacement,
            ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    public static object? SanitizeDiagnosticField(string name, object? value)
    {
        if (value is null)
            return null;

        if (IdentifierFields.Contains(name) && value is IFormattable formattable)
            return MaskIdentifier(formattable.ToString(null, CultureInfo.InvariantCulture));

        if (value is not string && value is IFormattable scalar)
        {
            var scalarText = scalar.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty;
            if (string.Equals(name, "account", StringComparison.OrdinalIgnoreCase))
                return MaskAccount(scalarText);
            if (SecretFields.Contains(name))
                return string.IsNullOrEmpty(scalarText)
                    ? string.Empty
                    : new string('*', Math.Max(3, scalarText.Length));
        }

        if (value is string text)
        {
            if (IdentifierFields.Contains(name))
                return MaskIdentifier(text);
            if (string.Equals(name, "account", StringComparison.OrdinalIgnoreCase))
                return MaskAccount(text);
            if (SecretFields.Contains(name))
                return string.IsNullOrEmpty(text) ? string.Empty : new string('*', Math.Max(3, text.Length));
            if (string.Equals(name, "path", StringComparison.OrdinalIgnoreCase))
                return MaskRobotIdInApiPath(text);
            return text;
        }

        if (value is IReadOnlyDictionary<string, object?> readOnlyDictionary)
        {
            return readOnlyDictionary.ToDictionary(
                pair => pair.Key,
                pair => SanitizeDiagnosticField(pair.Key, pair.Value));
        }

        if (value is IDictionary<string, object?> dictionary)
        {
            return dictionary.ToDictionary(
                pair => pair.Key,
                pair => SanitizeDiagnosticField(pair.Key, pair.Value));
        }

        return value;
    }

    private static string MaskRobotIdInApiPath(string path)
    {
        // The endpoint shape is /api/v1/robots/robot/{id}/... . Mask only
        // that route segment; keep the actual request path unchanged.
        return Regex.Replace(
            path,
            @"(?<=/robots/robot/)(\d+)(?=/|$)",
            match => match.Value.Length >= 5 ? MaskIdentifier(match.Value) : match.Value,
            RegexOptions.CultureInvariant);
    }
}
