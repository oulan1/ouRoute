using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ouRoute.Shared.Models;
using ouRoute.Shared.Services;

namespace ouRoute.App.Services;

public sealed class PortableConfigBundle
{
    [JsonPropertyName("format")]
    public string Format { get; set; } = "ouRoute-config-v1";

    [JsonPropertyName("mode")]
    public ConnectionMode Mode { get; set; } = ConnectionMode.Dpi;

    [JsonPropertyName("selectedStrategyId")]
    public string SelectedStrategyId { get; set; } = "profile-01";

    [JsonPropertyName("gameFilterEnabled")]
    public bool GameFilterEnabled { get; set; }

    [JsonPropertyName("ipSetMode")]
    public IpSetMode IpSetMode { get; set; } = IpSetMode.Loaded;

    [JsonPropertyName("proxyAllBrowserTraffic")]
    public bool ProxyAllBrowserTraffic { get; set; }

    [JsonPropertyName("startMinimizedToTray")]
    public bool StartMinimizedToTray { get; set; }

    [JsonPropertyName("showTrafficAnalytics")]
    public bool ShowTrafficAnalytics { get; set; }

    [JsonPropertyName("enableDiagnosticsLog")]
    public bool EnableDiagnosticsLog { get; set; }

    [JsonPropertyName("performanceModeEnabled")]
    public bool PerformanceModeEnabled { get; set; }

    [JsonPropertyName("sortStrategiesByBest")]
    public bool SortStrategiesByBest { get; set; }

    [JsonPropertyName("showMascot")]
    public bool ShowMascot { get; set; } = true;

    [JsonPropertyName("dpiWatchdogEnabled")]
    public bool DpiWatchdogEnabled { get; set; }

    [JsonPropertyName("globalHotkeyEnabled")]
    public bool GlobalHotkeyEnabled { get; set; } = true;

    [JsonPropertyName("globalHotkeyGesture")]
    public string GlobalHotkeyGesture { get; set; } = "Ctrl+Alt+O";

    [JsonPropertyName("tgWsProxyPort")]
    public int TgWsProxyPort { get; set; } = 1443;

    [JsonPropertyName("tgWsProxyCompatMode")]
    public bool TgWsProxyCompatMode { get; set; }

    [JsonPropertyName("theme")]
    public ThemePreference Theme { get; set; } = ThemePreference.System;

    [JsonPropertyName("palette")]
    public ThemePalette Palette { get; set; } = ThemePalette.System;

    [JsonPropertyName("customDpiDomains")]
    public string CustomDpiDomains { get; set; } = string.Empty;

    [JsonPropertyName("customProxyDomains")]
    public string CustomProxyDomains { get; set; } = string.Empty;

    [JsonPropertyName("customIpSet")]
    public string CustomIpSet { get; set; } = string.Empty;
}

/// <summary>
/// Exports/imports portable settings and custom user lists WITHOUT secrets, Pro keys, or TG DD secret.
/// </summary>
public static class ConfigTransferService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static void ExportToFile(string filePath, AppSettings settings)
    {
        AppPaths.EnsureDataDirectories();
        var bundle = new PortableConfigBundle
        {
            Mode = settings.Mode,
            SelectedStrategyId = settings.SelectedStrategyId,
            GameFilterEnabled = settings.GameFilterEnabled,
            IpSetMode = settings.IpSetMode,
            ProxyAllBrowserTraffic = settings.ProxyAllBrowserTraffic,
            StartMinimizedToTray = settings.StartMinimizedToTray,
            ShowTrafficAnalytics = settings.ShowTrafficAnalytics,
            EnableDiagnosticsLog = settings.EnableDiagnosticsLog,
            PerformanceModeEnabled = settings.PerformanceModeEnabled,
            SortStrategiesByBest = settings.SortStrategiesByBest,
            ShowMascot = settings.ShowMascot,
            DpiWatchdogEnabled = settings.DpiWatchdogEnabled,
            GlobalHotkeyEnabled = settings.GlobalHotkeyEnabled,
            GlobalHotkeyGesture = settings.GlobalHotkeyGesture,
            TgWsProxyPort = settings.TgWsProxyPort,
            TgWsProxyCompatMode = settings.TgWsProxyCompatMode,
            Theme = settings.Theme,
            Palette = settings.Palette,
            CustomDpiDomains = SafeRead(AppPaths.CustomDpiDomainsPath),
            CustomProxyDomains = SafeRead(AppPaths.CustomProxyDomainsPath),
            CustomIpSet = SafeRead(AppPaths.CustomIpSetPath)
        };

        File.WriteAllText(filePath, JsonSerializer.Serialize(bundle, JsonOpts), Encoding.UTF8);
    }

    public static void ImportFromFile(string filePath, SettingsStore store)
    {
        AppPaths.EnsureDataDirectories();
        string json = File.ReadAllText(filePath, Encoding.UTF8);
        var bundle = JsonSerializer.Deserialize<PortableConfigBundle>(json)
            ?? throw new InvalidDataException("Файл конфигурации повреждён или пуст.");

        if (!string.Equals(bundle.Format, "ouRoute-config-v1", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Неподдерживаемый формат файла настроек ouRoute.");

        var s = store.Settings;
        s.Mode = bundle.Mode;
        if (!string.IsNullOrWhiteSpace(bundle.SelectedStrategyId))
            s.SelectedStrategyId = bundle.SelectedStrategyId;
        s.GameFilterEnabled = bundle.GameFilterEnabled;
        s.IpSetMode = bundle.IpSetMode;
        s.ProxyAllBrowserTraffic = bundle.ProxyAllBrowserTraffic;
        s.StartMinimizedToTray = bundle.StartMinimizedToTray;
        s.ShowTrafficAnalytics = bundle.ShowTrafficAnalytics;
        s.EnableDiagnosticsLog = bundle.EnableDiagnosticsLog;
        s.PerformanceModeEnabled = bundle.PerformanceModeEnabled;
        s.SortStrategiesByBest = bundle.SortStrategiesByBest;
        s.ShowMascot = bundle.ShowMascot;
        s.DpiWatchdogEnabled = bundle.DpiWatchdogEnabled;
        s.GlobalHotkeyEnabled = bundle.GlobalHotkeyEnabled;
        s.GlobalHotkeyGesture = string.IsNullOrWhiteSpace(bundle.GlobalHotkeyGesture) ? "Ctrl+Alt+O" : bundle.GlobalHotkeyGesture;
        if (bundle.TgWsProxyPort is >= 1024 and <= 65535)
            s.TgWsProxyPort = bundle.TgWsProxyPort;
        s.TgWsProxyCompatMode = bundle.TgWsProxyCompatMode;
        s.Theme = bundle.Theme;
        s.Palette = bundle.Palette;
        store.SaveSettings();

        if (!string.IsNullOrWhiteSpace(bundle.CustomDpiDomains))
            File.WriteAllText(AppPaths.CustomDpiDomainsPath, bundle.CustomDpiDomains, Encoding.UTF8);
        if (!string.IsNullOrWhiteSpace(bundle.CustomProxyDomains))
            File.WriteAllText(AppPaths.CustomProxyDomainsPath, bundle.CustomProxyDomains, Encoding.UTF8);
        if (!string.IsNullOrWhiteSpace(bundle.CustomIpSet))
            File.WriteAllText(AppPaths.CustomIpSetPath, bundle.CustomIpSet, Encoding.UTF8);
    }

    private static string SafeRead(string path) => File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : string.Empty;
}
