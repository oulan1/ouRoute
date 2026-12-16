using System.Text.Json.Serialization;

namespace ouRoute.Shared.Models;

public enum ConnectionMode
{
    Dpi,
    Proxy,
    Smart
}

public enum IpSetMode
{
    Loaded,
    Any,
    None
}

public enum ThemePreference
{
    System,
    Dark,
    Light
}

public enum SubscriptionStatus
{
    None,
    PendingActivation,
    Active,
    Expired
}

public enum DeepCheckSeverity
{
    Untested,
    Green,   // 0 errors
    Yellow,  // 1-2 errors
    Orange,  // 3-4 errors
    Red,     // 5-6 errors
    Black    // 7+ errors
}

public sealed class DpiStrategy
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("sourceBat")]
    public string? SourceBat { get; set; }

    [JsonPropertyName("isPro")]
    public bool IsPro { get; set; }

    [JsonPropertyName("argumentsTemplate")]
    public string ArgumentsTemplate { get; set; } = string.Empty;
}

public sealed class StrategyCatalog
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("generatedFrom")]
    public string GeneratedFrom { get; set; } = "ouForge";

    [JsonPropertyName("strategies")]
    public List<DpiStrategy> Strategies { get; set; } = new();
}

public sealed class ProxyServerEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("country")]
    public string Country { get; set; } = "Европа";

    [JsonPropertyName("countryCode")]
    public string CountryCode { get; set; } = "EU";

    [JsonPropertyName("orderNote")]
    public string? OrderNote { get; set; }

    [JsonPropertyName("host")]
    public string Host { get; set; } = string.Empty;

    [JsonPropertyName("httpPort")]
    public int? HttpPort { get; set; }

    [JsonPropertyName("socks5Port")]
    public int? Socks5Port { get; set; }

    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("password")]
    public string Password { get; set; } = string.Empty;

    [JsonIgnore]
    public bool HasSocks5 => Socks5Port is > 0 and <= 65535;

    [JsonIgnore]
    public bool HasHttp => HttpPort is > 0 and <= 65535;

    [JsonIgnore]
    public string PrimaryProtocolLabel => HasSocks5 && HasHttp
        ? "SOCKS5 + HTTP"
        : HasSocks5 ? "SOCKS5" : "HTTP";

    [JsonIgnore]
    public string EndpointSummary => HasSocks5
        ? $"{Host}:{Socks5Port}" + (HasHttp ? $" (HTTP :{HttpPort})" : string.Empty)
        : $"{Host}:{HttpPort}";
}

public sealed class ProxyCatalog
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("servers")]
    public List<ProxyServerEntry> Servers { get; set; } = new();
}

public sealed class SubscriptionState
{
    [JsonPropertyName("status")]
    public SubscriptionStatus Status { get; set; } = SubscriptionStatus.None;

    [JsonPropertyName("durationDays")]
    public int DurationDays { get; set; }

    [JsonPropertyName("activatedAtUtc")]
    public DateTimeOffset? ActivatedAtUtc { get; set; }

    [JsonPropertyName("startedAtUtc")]
    public DateTimeOffset? StartedAtUtc { get; set; }

    [JsonPropertyName("lastSeenUtc")]
    public DateTimeOffset? LastSeenUtc { get; set; }

    [JsonPropertyName("proMasterSecretBase64")]
    public string? ProMasterSecretBase64 { get; set; }

    [JsonPropertyName("lastKeyId")]
    public string? LastKeyId { get; set; }

    [JsonPropertyName("customThankYou")]
    public string? CustomThankYou { get; set; }

    [JsonPropertyName("clockTamperDetected")]
    public bool ClockTamperDetected { get; set; }

    [JsonIgnore]
    public bool HasProAccess => Status is SubscriptionStatus.PendingActivation or SubscriptionStatus.Active && !ClockTamperDetected;

    [JsonIgnore]
    public DateTimeOffset? ExpiresAtUtc => StartedAtUtc?.AddDays(DurationDays);

    public int GetRemainingDays(DateTimeOffset nowUtc)
    {
        if (Status == SubscriptionStatus.PendingActivation)
            return DurationDays;

        var rem = GetRemainingTime(nowUtc);
        if (rem <= TimeSpan.Zero)
            return 0;

        return Math.Max(1, (int)Math.Ceiling(rem.TotalDays));
    }

    public TimeSpan GetRemainingTime(DateTimeOffset nowUtc)
    {
        if (Status == SubscriptionStatus.PendingActivation)
            return TimeSpan.FromDays(Math.Max(0, DurationDays));

        if (Status != SubscriptionStatus.Active || ExpiresAtUtc is null)
            return TimeSpan.Zero;

        var rem = ExpiresAtUtc.Value - nowUtc;
        return rem > TimeSpan.Zero ? rem : TimeSpan.Zero;
    }

    public string FormatRemainingCountdown(DateTimeOffset nowUtc)
    {
        var rem = GetRemainingTime(nowUtc);
        int days = (int)rem.TotalDays;
        return $"{days} дн. {rem.Hours:00} ч. {rem.Minutes:00} мин.";
    }
}

public sealed class DeepCheckResult
{
    [JsonPropertyName("strategyId")]
    public string StrategyId { get; set; } = string.Empty;

    [JsonPropertyName("errors")]
    public int Errors { get; set; }

    [JsonPropertyName("totalChecks")]
    public int TotalChecks { get; set; }

    [JsonPropertyName("checkedAtUtc")]
    public DateTimeOffset CheckedAtUtc { get; set; }

    [JsonIgnore]
    public DeepCheckSeverity Severity => Errors switch
    {
        0 => DeepCheckSeverity.Green,
        <= 2 => DeepCheckSeverity.Yellow,
        <= 4 => DeepCheckSeverity.Orange,
        <= 6 => DeepCheckSeverity.Red,
        _ => DeepCheckSeverity.Black
    };
}

public sealed class AppSettings
{
    public ConnectionMode Mode { get; set; } = ConnectionMode.Dpi;
    public string SelectedStrategyId { get; set; } = "profile-01";
    public string? SelectedServerId { get; set; }
    public bool GameFilterEnabled { get; set; }
    public IpSetMode IpSetMode { get; set; } = IpSetMode.Loaded;
    public bool ProxyAllBrowserTraffic { get; set; }
    public bool StartMinimizedToTray { get; set; }
    public bool ShowTrafficAnalytics { get; set; }
    public bool EnableDiagnosticsLog { get; set; }
    public bool WasBypassActiveBeforeShutdown { get; set; }
    public ThemePreference Theme { get; set; } = ThemePreference.System;
    public DateTimeOffset? LastListsSyncUtc { get; set; }
    public int CachedDomainCount { get; set; }
    public int CachedIpCount { get; set; }
    public Dictionary<string, DeepCheckResult> DeepCheckResults { get; set; } = new();
    public string? PreviousAutoConfigUrl { get; set; }
    public bool HadPreviousAutoConfigUrl { get; set; }
    public bool HasActivePacOverride { get; set; }
    public int? PreviousWinInetFlags { get; set; }
    public int? PreviousProxyEnable { get; set; }
    public string? PreviousProxyServer { get; set; }
    public string? PreviousProxyOverride { get; set; }
}

public sealed class AnalyticsData
{
    public long TotalConnectedSeconds { get; set; }
    public long TotalBytesReceived { get; set; }
    public long TotalBytesSent { get; set; }
    public long TotalBypassedConnections { get; set; }
}
