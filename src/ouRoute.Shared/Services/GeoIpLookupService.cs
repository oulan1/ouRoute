using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ouRoute.Shared.Services;

public sealed record GeoIpResult(string CountryCode, string CountryNameRu, bool FromOnlineLookup);

/// <summary>
/// Looks up country by proxy host/IP via ip-api.com -> ipwho.is -> local dictionary fallback.
/// </summary>
public static class GeoIpLookupService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    public static async Task<GeoIpResult> LookupAsync(string hostOrIp, CancellationToken ct = default)
    {
        string targetIp = hostOrIp.Trim();
        if (!IPAddress.TryParse(targetIp, out _))
        {
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(targetIp, ct);
                var ipv4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (ipv4 is not null)
                    targetIp = ipv4.ToString();
                else if (addresses.Length > 0)
                    targetIp = addresses[0].ToString();
            }
            catch
            {
                return new GeoIpResult("EU", "Европа", false);
            }
        }

        // Primary: ip-api.com
        try
        {
            using var resp = await Http.GetAsync($"http://ip-api.com/json/{Uri.EscapeDataString(targetIp)}?lang=ru&fields=status,country,countryCode", ct);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("status", out var statusEl) &&
                    string.Equals(statusEl.GetString(), "success", StringComparison.OrdinalIgnoreCase))
                {
                    string code = doc.RootElement.TryGetProperty("countryCode", out var cc) ? cc.GetString() ?? "EU" : "EU";
                    string? apiCountry = doc.RootElement.TryGetProperty("country", out var cn) ? cn.GetString() : null;
                    string ruName = ProxyNamingService.ResolveCountryNameRu(code, apiCountry);
                    return new GeoIpResult(code.ToUpperInvariant(), ruName, true);
                }
            }
        }
        catch
        {
            // Fallback to ipwho.is
        }

        // Fallback: ipwho.is
        try
        {
            using var resp = await Http.GetAsync($"https://ipwho.is/{Uri.EscapeDataString(targetIp)}", ct);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("success", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                {
                    string code = doc.RootElement.TryGetProperty("country_code", out var cc) ? cc.GetString() ?? "EU" : "EU";
                    string? apiCountry = doc.RootElement.TryGetProperty("country", out var cn) ? cn.GetString() : null;
                    string ruName = ProxyNamingService.ResolveCountryNameRu(code, apiCountry);
                    return new GeoIpResult(code.ToUpperInvariant(), ruName, true);
                }
            }
        }
        catch
        {
            // Fallback offline
        }

        return new GeoIpResult("EU", "Европа", false);
    }
}
