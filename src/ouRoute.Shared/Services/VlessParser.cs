using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ouRoute.Shared.Services;

public sealed record VlessUriConfig(
    string Uuid,
    string Host,
    int Port,
    string Security,
    string Encryption,
    string Type,
    string Flow,
    string Sni,
    string Fingerprint,
    string PublicKey,
    string ShortId,
    string SpiderX,
    string HeaderType,
    string Path,
    string HostHeader,
    string ServiceName,
    bool AllowInsecure,
    string RawFragment,
    string? ExtractedCountryCode,
    string? ExtractedCountryFlag,
    string NormalizedUri);

/// <summary>
/// Parses vless:// links (extracting country code & flag from #fragment) and builds
/// Xray-core JSON configs in memory for local HTTP inbound mode (no TUN driver).
/// </summary>
public static class VlessParser
{
    public static bool TryParse(string? rawUri, out VlessUriConfig? config, out string error)
    {
        config = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rawUri))
        {
            error = "Введите vless:// ссылку.";
            return false;
        }

        string trimmed = rawUri.Trim();
        if (!trimmed.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
        {
            error = "Ссылка должна начинаться с vless://.";
            return false;
        }

        string body = trimmed["vless://".Length..];
        string fragmentRaw = string.Empty;
        int hashIdx = body.IndexOf('#');
        if (hashIdx >= 0)
        {
            fragmentRaw = body[(hashIdx + 1)..];
            body = body[..hashIdx];
        }

        string queryRaw = string.Empty;
        int qIdx = body.IndexOf('?');
        if (qIdx >= 0)
        {
            queryRaw = body[(qIdx + 1)..];
            body = body[..qIdx];
        }

        int atIdx = body.IndexOf('@');
        if (atIdx <= 0 || atIdx >= body.Length - 1)
        {
            error = "Отсутствует UUID или адрес сервера в vless:// ссылке.";
            return false;
        }

        string uuid = Uri.UnescapeDataString(body[..atIdx].Trim());
        if (string.IsNullOrWhiteSpace(uuid))
        {
            error = "Пустой UUID в vless:// ссылке.";
            return false;
        }

        string hostPort = body[(atIdx + 1)..].Trim();
        if (!TrySplitHostPort(hostPort, out string host, out int port))
        {
            error = "Некорректный host:port в vless:// ссылке.";
            return false;
        }

        var query = ParseQuery(queryRaw);
        string security = GetParam(query, "security", "none").ToLowerInvariant();
        string encryption = GetParam(query, "encryption", "none");
        string netType = GetParam(query, "type", "tcp").ToLowerInvariant();
        string flow = GetParam(query, "flow", "");
        string sni = GetParam(query, "sni", "");
        string fp = GetParam(query, "fp", "firefox");
        string pbk = GetParam(query, "pbk", "");
        string sid = GetParam(query, "sid", "");
        string spx = GetParam(query, "spx", "");
        string headerType = GetParam(query, "headerType", "none").ToLowerInvariant();
        string path = GetParam(query, "path", "/");
        string hostHeader = GetParam(query, "host", "");
        string serviceName = GetParam(query, "serviceName", "");
        string allowInsecureStr = GetParam(query, "allowInsecure", GetParam(query, "allowinsecure", "0"));
        bool allowInsecure = allowInsecureStr is "1" or "true";

        if (security == "reality" && string.IsNullOrWhiteSpace(pbk))
        {
            error = "Для Reality-ссылки отсутствует параметр pbk (public key).";
            return false;
        }

        string decodedFragment = DecodeFragment(fragmentRaw);
        var (countryCode, flagEmoji) = ExtractCountryFromFragment(decodedFragment);

        config = new VlessUriConfig(
            uuid,
            host,
            port,
            security,
            string.IsNullOrWhiteSpace(encryption) ? "none" : encryption,
            netType,
            flow,
            string.IsNullOrWhiteSpace(sni) ? host : sni,
            string.IsNullOrWhiteSpace(fp) ? "firefox" : fp,
            pbk,
            sid,
            spx,
            headerType,
            path,
            hostHeader,
            serviceName,
            allowInsecure,
            decodedFragment,
            countryCode,
            flagEmoji,
            trimmed);

        return true;
    }

    public static string BuildXrayHttpConfigJson(VlessUriConfig cfg, int localHttpPort)
    {
        var userObj = new Dictionary<string, object?>
        {
            ["id"] = cfg.Uuid,
            ["encryption"] = cfg.Encryption
        };
        if (!string.IsNullOrWhiteSpace(cfg.Flow))
            userObj["flow"] = cfg.Flow;

        var streamSettings = new Dictionary<string, object?>
        {
            ["network"] = cfg.Type,
            ["security"] = cfg.Security
        };

        if (cfg.Security == "reality")
        {
            streamSettings["realitySettings"] = new Dictionary<string, object?>
            {
                ["serverName"] = cfg.Sni,
                ["fingerprint"] = cfg.Fingerprint,
                ["show"] = false,
                ["publicKey"] = cfg.PublicKey,
                ["shortId"] = cfg.ShortId,
                ["spiderX"] = cfg.SpiderX
            };
        }
        else if (cfg.Security == "tls")
        {
            streamSettings["tlsSettings"] = new Dictionary<string, object?>
            {
                ["serverName"] = cfg.Sni,
                ["fingerprint"] = cfg.Fingerprint,
                ["allowInsecure"] = cfg.AllowInsecure
            };
        }

        if (cfg.Type == "ws")
        {
            var ws = new Dictionary<string, object?> { ["path"] = cfg.Path };
            if (!string.IsNullOrWhiteSpace(cfg.HostHeader))
                ws["headers"] = new Dictionary<string, string> { ["Host"] = cfg.HostHeader };
            streamSettings["wsSettings"] = ws;
        }
        else if (cfg.Type == "grpc")
        {
            streamSettings["grpcSettings"] = new Dictionary<string, object?>
            {
                ["serviceName"] = cfg.ServiceName
            };
        }
        else if (cfg.Type == "xhttp")
        {
            var xhttp = new Dictionary<string, object?> { ["path"] = cfg.Path };
            if (!string.IsNullOrWhiteSpace(cfg.HostHeader))
                xhttp["host"] = cfg.HostHeader;
            streamSettings["xhttpSettings"] = xhttp;
        }

        var root = new
        {
            log = new { loglevel = "warning" },
            inbounds = new object[]
            {
                new
                {
                    tag = "http-in",
                    listen = "127.0.0.1",
                    port = localHttpPort,
                    protocol = "http",
                    settings = new { allowTransparent = false },
                    sniffing = new
                    {
                        enabled = true,
                        destOverride = new[] { "http", "tls" }
                    }
                }
            },
            outbounds = new object[]
            {
                new
                {
                    tag = "proxy",
                    protocol = "vless",
                    settings = new
                    {
                        vnext = new[]
                        {
                            new
                            {
                                address = cfg.Host,
                                port = cfg.Port,
                                users = new[] { userObj }
                            }
                        }
                    },
                    streamSettings
                },
                new { tag = "direct", protocol = "freedom" }
            }
        };

        return JsonSerializer.Serialize(root);
    }

    public static (string? CountryCode, string? FlagEmoji) ExtractCountryFromFragment(string fragment)
    {
        if (string.IsNullOrWhiteSpace(fragment))
            return (null, null);

        // 1. Look for Unicode Regional Indicator flag pair (U+1F1E6..U+1F1FF)
        string? foundFlag = null;
        string? flagCode = null;
        var runes = fragment.EnumerateRunes().ToArray();
        for (int i = 0; i < runes.Length - 1; i++)
        {
            int a = runes[i].Value;
            int b = runes[i + 1].Value;
            if (a is >= 0x1F1E6 and <= 0x1F1FF && b is >= 0x1F1E6 and <= 0x1F1FF)
            {
                char c1 = (char)('A' + (a - 0x1F1E6));
                char c2 = (char)('A' + (b - 0x1F1E6));
                flagCode = new string([c1, c2]);
                foundFlag = runes[i].ToString() + runes[i + 1].ToString();
                break;
            }
        }

        // 2. Look for standalone 2-letter ISO code tokens (RU, DE, NL, US, ...)
        string? tokenCode = null;
        foreach (Match m in Regex.Matches(fragment, @"\b([A-Za-z]{2})\b"))
        {
            string candidate = m.Groups[1].Value.ToUpperInvariant();
            if (ProxyNamingService.CountryNamesRu.ContainsKey(candidate))
            {
                tokenCode = candidate;
                break;
            }
        }

        string? code = flagCode ?? tokenCode;
        if (code is not null && string.IsNullOrEmpty(foundFlag))
            foundFlag = ProxyNamingService.CountryCodeToFlagEmoji(code);

        return (code, foundFlag);
    }

    private static string DecodeFragment(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        try
        {
            return Uri.UnescapeDataString(raw.Replace('+', ' ')).Trim();
        }
        catch
        {
            return raw;
        }
    }

    private static bool TrySplitHostPort(string input, out string host, out int port)
    {
        host = string.Empty;
        port = 0;

        if (input.StartsWith('['))
        {
            int close = input.IndexOf(']');
            if (close <= 1) return false;
            host = input[1..close];
            if (close + 1 < input.Length && input[close + 1] == ':')
                return int.TryParse(input[(close + 2)..], out port) && port is > 0 and <= 65535;
            return false;
        }

        int colon = input.LastIndexOf(':');
        if (colon <= 0) return false;
        host = input[..colon].Trim();
        return !string.IsNullOrWhiteSpace(host) &&
               int.TryParse(input[(colon + 1)..], out port) &&
               port is > 0 and <= 65535;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query)) return dict;

        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string k = Uri.UnescapeDataString(part[..eq]);
            string v = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            dict[k] = v;
        }
        return dict;
    }

    private static string GetParam(Dictionary<string, string> dict, string key, string fallback)
        => dict.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : fallback;
}
