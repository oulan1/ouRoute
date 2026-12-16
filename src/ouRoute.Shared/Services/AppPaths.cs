namespace ouRoute.Shared.Services;

/// <summary>
/// Centralizes user data paths under %AppData%\ouForge\ouRoute\data regardless of install folder.
/// </summary>
public static class AppPaths
{
    public static string AppDataRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ouForge", "ouRoute");

    public static string DataDir => Path.Combine(AppDataRoot, "data");
    public static string CacheDir => Path.Combine(DataDir, "cache");
    public static string RuntimeListsDir => Path.Combine(DataDir, "runtime");

    public static string SettingsPath => Path.Combine(DataDir, "settings.json");
    public static string SubscriptionPath => Path.Combine(DataDir, "subscription.dat");
    public static string UsedKeysPath => Path.Combine(DataDir, "used_keys.dat");
    public static string AnalyticsPath => Path.Combine(DataDir, "analytics.json");

    public static string CustomDpiDomainsPath => Path.Combine(DataDir, "custom_dpi_domains.txt");
    public static string CustomProxyDomainsPath => Path.Combine(DataDir, "custom_proxy_domains.txt");
    public static string CustomIpSetPath => Path.Combine(DataDir, "custom_ipset.txt");

    public static string CachedListGeneralPath => Path.Combine(CacheDir, "list-general.txt");
    public static string CachedListGooglePath => Path.Combine(CacheDir, "list-google.txt");
    public static string CachedListExcludePath => Path.Combine(CacheDir, "list-exclude.txt");
    public static string CachedIpSetPath => Path.Combine(CacheDir, "ipset.txt");
    public static string CachedIpSetExcludePath => Path.Combine(CacheDir, "ipset-exclude.txt");
    public static string CachedProxyDomainsPath => Path.Combine(CacheDir, "proxy-domains.txt");
    public static string CachedStrategiesPath => Path.Combine(CacheDir, "strategies.json");
    public static string CachedProxiesEncPath => Path.Combine(CacheDir, "proxies.enc");
    public static string CachedProStrategiesEncPath => Path.Combine(CacheDir, "pro_strategies.enc");

    public static void EnsureDataDirectories()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(RuntimeListsDir);

        EnsureFileIfMissing(CustomDpiDomainsPath, "# Пользовательские домены для DPI-обхода (по одному на строку)\r\n");
        EnsureFileIfMissing(CustomProxyDomainsPath, "# Пользовательские домены для точечного Proxy-режима (по одному на строку)\r\n");
        EnsureFileIfMissing(CustomIpSetPath, "# Пользовательские IP и CIDR-подсети для DPI-обхода (по одному на строку)\r\n");
    }

    private static void EnsureFileIfMissing(string path, string initialContent)
    {
        if (!File.Exists(path))
            File.WriteAllText(path, initialContent);
    }
}
