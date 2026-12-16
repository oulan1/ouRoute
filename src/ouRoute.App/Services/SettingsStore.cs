using System.Reflection;
using System.Text;
using System.Text.Json;
using ouRoute.Shared.Crypto;
using ouRoute.Shared.Models;
using ouRoute.Shared.Services;

namespace ouRoute.App.Services;

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly object _sync = new();

    public AppSettings Settings { get; private set; } = new();
    public SubscriptionState Subscription { get; private set; } = new();
    public AnalyticsData Analytics { get; private set; } = new();

    public void LoadAll()
    {
        AppPaths.EnsureDataDirectories();

        lock (_sync)
        {
            Settings = LoadJsonOrDefault(AppPaths.SettingsPath, new AppSettings());
            Subscription = DpapiStore.LoadProtectedJson<SubscriptionState>(AppPaths.SubscriptionPath)
                ?? new SubscriptionState();
            Analytics = LoadJsonOrDefault(AppPaths.AnalyticsPath, new AnalyticsData());
        }
    }

    public void SaveSettings()
    {
        lock (_sync)
        {
            SaveJson(AppPaths.SettingsPath, Settings);
        }
    }

    public void SaveSubscription()
    {
        lock (_sync)
        {
            DpapiStore.SaveProtectedJson(AppPaths.SubscriptionPath, Subscription);
        }
    }

    public void SaveAnalytics()
    {
        lock (_sync)
        {
            SaveJson(AppPaths.AnalyticsPath, Analytics);
        }
    }

    public static string ReadFallbackResource(string fileName)
    {
        var asm = Assembly.GetExecutingAssembly();
        string? resName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith($".{fileName}", StringComparison.OrdinalIgnoreCase));

        if (resName is null)
            return string.Empty;

        using var stream = asm.GetManifestResourceStream(resName);
        if (stream is null)
            return string.Empty;

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public static string ReadCachedOrFallbackText(string cachedPath, string fallbackFileName)
    {
        if (File.Exists(cachedPath))
        {
            try
            {
                return File.ReadAllText(cachedPath, Encoding.UTF8);
            }
            catch
            {
                // Fallback below
            }
        }

        return ReadFallbackResource(fallbackFileName);
    }

    private static T LoadJsonOrDefault<T>(string path, T fallback)
    {
        if (!File.Exists(path))
            return fallback;

        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<T>(json, JsonOpts) ?? fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private static void SaveJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string json = JsonSerializer.Serialize(value, JsonOpts);
        File.WriteAllText(path, json, new UTF8Encoding(false));
    }
}
