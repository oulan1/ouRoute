using System.Text;
using ouRoute.Shared.Models;

namespace ouRoute.Shared.Services;

/// <summary>
/// Automatically names and numbers proxy servers per country: "<Flag> <Страна> #<N>".
/// </summary>
public static class ProxyNamingService
{
    public static readonly IReadOnlyDictionary<string, string> CountryNamesRu =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["RU"] = "Россия",
            ["DE"] = "Германия",
            ["NL"] = "Нидерланды",
            ["US"] = "США",
            ["FI"] = "Финляндия",
            ["SE"] = "Швеция",
            ["GB"] = "Великобритания",
            ["UK"] = "Великобритания",
            ["FR"] = "Франция",
            ["PL"] = "Польша",
            ["TR"] = "Турция",
            ["KZ"] = "Казахстан",
            ["SG"] = "Сингапур",
            ["JP"] = "Япония",
            ["EE"] = "Эстония",
            ["LV"] = "Латвия",
            ["LT"] = "Литва",
            ["CA"] = "Канада",
            ["CH"] = "Швейцария",
            ["AT"] = "Австрия",
            ["CZ"] = "Чехия",
            ["NO"] = "Норвегия",
            ["DK"] = "Дания",
            ["IE"] = "Ирландия",
            ["IT"] = "Италия",
            ["ES"] = "Испания",
            ["RO"] = "Румыния",
            ["BG"] = "Болгария",
            ["MD"] = "Молдова",
            ["AM"] = "Армения",
            ["GE"] = "Грузия",
            ["AE"] = "ОАЭ",
            ["IL"] = "Израиль",
            ["HK"] = "Гонконг",
            ["KR"] = "Южная Корея",
            ["UA"] = "Украина",
            ["BY"] = "Беларусь",
            ["EU"] = "Европа"
        };

    public static string ResolveCountryNameRu(string? countryCode, string? apiCountryName = null)
    {
        if (!string.IsNullOrWhiteSpace(countryCode) &&
            CountryNamesRu.TryGetValue(countryCode.Trim(), out string? mapped))
        {
            return mapped;
        }

        if (!string.IsNullOrWhiteSpace(apiCountryName))
            return apiCountryName.Trim();

        return "Европа";
    }

    public static string CountryCodeToFlagEmoji(string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
            return "🌐";

        string cc = countryCode.Trim().ToUpperInvariant();
        if (cc == "UK") cc = "GB";
        if (cc.Length != 2 || cc[0] < 'A' || cc[0] > 'Z' || cc[1] < 'A' || cc[1] > 'Z')
            return "🌐";

        if (cc == "EU")
            return "🇪🇺";

        int first = 0x1F1E6 + (cc[0] - 'A');
        int second = 0x1F1E6 + (cc[1] - 'A');
        return char.ConvertFromUtf32(first) + char.ConvertFromUtf32(second);
    }

    /// <summary>
    /// Recomputes "<Flag> <Country> #<N>" sequentially within each country while keeping existing server IDs stable.
    /// </summary>
    public static void RenumberAll(IList<ProxyServerEntry> servers)
    {
        var counters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var server in servers)
        {
            string country = string.IsNullOrWhiteSpace(server.Country)
                ? ResolveCountryNameRu(server.CountryCode)
                : server.Country.Trim();

            string flag = string.IsNullOrWhiteSpace(server.CountryFlag)
                ? CountryCodeToFlagEmoji(server.CountryCode)
                : server.CountryFlag.Trim();

            server.Country = country;
            server.CountryFlag = flag;

            counters.TryGetValue(country, out int current);
            current++;
            counters[country] = current;
            server.Name = string.IsNullOrWhiteSpace(flag)
                ? $"{country} #{current}"
                : $"{flag} {country} #{current}";
        }
    }

    public static void AddAndRenumber(IList<ProxyServerEntry> servers, ProxyServerEntry newServer)
    {
        if (string.IsNullOrWhiteSpace(newServer.Id))
            newServer.Id = Guid.NewGuid().ToString("N")[..12];

        servers.Add(newServer);
        RenumberAll(servers);
    }

    public static bool RemoveAndRenumber(IList<ProxyServerEntry> servers, string serverId)
    {
        for (int i = 0; i < servers.Count; i++)
        {
            if (string.Equals(servers[i].Id, serverId, StringComparison.OrdinalIgnoreCase))
            {
                servers.RemoveAt(i);
                RenumberAll(servers);
                return true;
            }
        }

        return false;
    }
}
