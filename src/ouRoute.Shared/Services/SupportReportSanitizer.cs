using System.Text.RegularExpressions;

namespace ouRoute.Shared.Services;

/// <summary>
/// Redacts sensitive identifiers/secrets from support reports and parses SHA256SUMS.txt manifests.
/// </summary>
public static partial class SupportReportSanitizer
{
    [GeneratedRegex(@"vless://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex VlessRegex();

    [GeneratedRegex(@"OUR1-[A-Za-z0-9\-_]+", RegexOptions.IgnoreCase)]
    private static partial Regex LicenseKeyRegex();

    [GeneratedRegex(@"(secret=)(?:dd)?[0-9a-f]{16,}", RegexOptions.IgnoreCase)]
    private static partial Regex TgSecretRegex();

    [GeneratedRegex(@"(RID\s*[:=]\s*)[A-Z0-9\-]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex RidRegex();

    [GeneratedRegex(@"(pbk|sid|uuid|password|pass|token)(\s*[:=]\s*)[^\s&,;""]+", RegexOptions.IgnoreCase)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"\b[0-9a-f]{32,}\b", RegexOptions.IgnoreCase)]
    private static partial Regex LongHexRegex();

    public static string SanitizeLogText(string input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        string s = input;
        s = VlessRegex().Replace(s, "vless://[REDACTED]");
        s = LicenseKeyRegex().Replace(s, "OUR1-[REDACTED]");
        s = TgSecretRegex().Replace(s, "$1[REDACTED]");
        s = RidRegex().Replace(s, "$1[REDACTED]");
        s = KeyValueSecretRegex().Replace(s, "$1$2[REDACTED]");
        s = LongHexRegex().Replace(s, "[HEX-REDACTED]");
        return s;
    }

    public static string? ExtractSha256ForFile(string sumsContent, string fileName)
    {
        if (string.IsNullOrWhiteSpace(sumsContent) || string.IsNullOrWhiteSpace(fileName))
            return null;

        foreach (string rawLine in sumsContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length < 66 || line.StartsWith('#'))
                continue;

            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                continue;

            string hash = parts[0].Trim().ToLowerInvariant();
            string name = parts[^1].Trim().TrimStart('*');
            if (hash.Length == 64 && hash.All(Uri.IsHexDigit) &&
                string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
            {
                return hash;
            }
        }

        return null;
    }
}
