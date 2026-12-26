using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ouRoute.Shared.Models;
using ouRoute.Shared.Services;

namespace ouRoute.App.Services;

public sealed record ReleaseUpdateInfo(string TagVersion, string DownloadUrl, string ReleaseNotes, string? Sha256Url = null);

/// <summary>
/// Syncs public lists, strategies, and encrypted Pro vaults from oulan1/ouRoute
/// (jsDelivr primary -> raw.githubusercontent.com fallback) and checks GitHub Releases.
/// </summary>
public sealed class GitHubSyncService
{
    private const string JsDelivrBase = "https://cdn.jsdelivr.net/gh/oulan1/ouRoute@main/data/";
    private const string RawGitHubBase = "https://raw.githubusercontent.com/oulan1/ouRoute/main/data/";
    private const string LatestReleaseApi = "https://api.github.com/repos/oulan1/ouRoute/releases/latest";

    private static readonly (string FileName, Func<string> TargetPath)[] SyncTargets =
    [
        ("list-general.txt", () => AppPaths.CachedListGeneralPath),
        ("list-google.txt", () => AppPaths.CachedListGooglePath),
        ("list-exclude.txt", () => AppPaths.CachedListExcludePath),
        ("ipset.txt", () => AppPaths.CachedIpSetPath),
        ("ipset-exclude.txt", () => AppPaths.CachedIpSetExcludePath),
        ("proxy-domains.txt", () => AppPaths.CachedProxyDomainsPath),
        ("strategies.json", () => AppPaths.CachedStrategiesPath),
        ("proxies.enc", () => AppPaths.CachedProxiesEncPath),
        ("pro_strategies.enc", () => AppPaths.CachedProStrategiesEncPath)
    ];

    private readonly AppLogger _logger;
    private readonly SettingsStore _store;
    private readonly HttpClient _http;

    public GitHubSyncService(AppLogger logger, SettingsStore store)
    {
        _logger = logger;
        _store = store;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ouRoute-Updater", "1.0.0"));
    }

    public async Task<(bool AllSucceeded, DateTimeOffset? NetworkUtc)> SyncAllAsync(CancellationToken ct = default)
    {
        AppPaths.EnsureDataDirectories();
        bool allOk = true;
        DateTimeOffset? networkUtc = null;

        foreach (var (fileName, getTarget) in SyncTargets)
        {
            var (content, dateHdr) = await DownloadWithFallbackAsync(fileName, ct);
            if (dateHdr.HasValue)
                networkUtc = dateHdr;

            if (content is not null)
            {
                File.WriteAllText(getTarget(), content, new UTF8Encoding(false));
            }
            else
            {
                allOk = false;
                _logger.Warn($"Не удалось обновить {fileName}; используется кэш/встроенная копия.");
            }
        }

        var (domains, ips) = CoreEngineService.CountSyncedEntries();
        _store.Settings.LastListsSyncUtc = DateTimeOffset.Now;
        _store.Settings.CachedDomainCount = domains;
        _store.Settings.CachedIpCount = ips;
        _store.SaveSettings();

        _logger.Info($"Синхронизация завершена: доменов {domains}, IP/подсетей {ips}.");
        return (allOk, networkUtc);
    }

    public List<DpiStrategy> LoadFreeStrategies()
    {
        string raw = SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedStrategiesPath, "strategies.json");
        try
        {
            var catalog = JsonSerializer.Deserialize<StrategyCatalog>(raw);
            if (catalog?.Strategies is { Count: > 0 })
                return catalog.Strategies;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Ошибка чтения strategies.json: {ex.Message}");
        }

        string embedded = SettingsStore.ReadFallbackResource("strategies.json");
        var fallback = JsonSerializer.Deserialize<StrategyCatalog>(embedded);
        return fallback?.Strategies ?? [];
    }

    public async Task<ReleaseUpdateInfo?> CheckForUpdateAsync(string currentVersion, CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync(LatestReleaseApi, ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag))
                return null;

            string cleanRemote = tag.TrimStart('v', 'V');
            if (!Version.TryParse(cleanRemote, out var remoteVer) ||
                !Version.TryParse(currentVersion.TrimStart('v', 'V'), out var localVer))
                return null;

            if (remoteVer <= localVer)
                return null;

            string? downloadUrl = null;
            string? sha256Url = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string? name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                    string? url = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() : null;
                    if (string.Equals(name, "ouRoute-Setup.exe", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(url))
                        downloadUrl = url;
                    else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(url))
                        sha256Url = url;
                }
            }

            if (string.IsNullOrWhiteSpace(downloadUrl))
                return null;

            string notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;
            return new ReleaseUpdateInfo(tag, downloadUrl, notes, sha256Url);
        }
        catch
        {
            return null;
        }
    }

    public async Task<string> DownloadInstallerToTempAsync(string downloadUrl, IProgress<double>? progress, CancellationToken ct = default)
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"ouRoute-Setup-{Guid.NewGuid():N}.exe");

        // Dedicated HttpClient with extended timeout for ~145 MB installer download
        using var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        downloadClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ouRoute-Updater", "1.0.2"));

        using var resp = await downloadClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        long? totalBytes = resp.Content.Headers.ContentLength;
        await using var remoteStream = await resp.Content.ReadAsStreamAsync(ct);
        await using var fileStream = File.Create(tempPath);

        byte[] buffer = new byte[65536];
        long totalRead = 0;
        long lastReportTicks = Environment.TickCount64;
        while (true)
        {
            int read = await remoteStream.ReadAsync(buffer, ct);
            if (read <= 0) break;
            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
            totalRead += read;
            long nowTicks = Environment.TickCount64;
            if (totalBytes is > 0 && (nowTicks - lastReportTicks >= 60 || totalRead == totalBytes.Value))
            {
                lastReportTicks = nowTicks;
                progress?.Report(Math.Clamp((double)totalRead / totalBytes.Value, 0, 1));
            }
        }

        progress?.Report(1.0);
        return tempPath;
    }

    public async Task<bool> VerifySha256IfAvailableAsync(string filePath, string? sha256Url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sha256Url))
            return true;

        try
        {
            string sumsText = await _http.GetStringAsync(sha256Url, ct);
            string? expected = SupportReportSanitizer.ExtractSha256ForFile(sumsText, "ouRoute-Setup.exe");
            if (string.IsNullOrWhiteSpace(expected))
                return true;

            await using var fs = File.OpenRead(filePath);
            byte[] digest = await System.Security.Cryptography.SHA256.HashDataAsync(fs, ct);
            string actual = Convert.ToHexString(digest).ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                _logger.Error($"SHA-256 не совпал: ожидалось {expected[..12]}..., получено {actual[..12]}...");
                try { File.Delete(filePath); } catch { }
                return false;
            }
            _logger.Info($"SHA-256 установщика подтверждён ({actual[..12]}...).");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Не удалось загрузить SHA256SUMS.txt для сверки ({ex.Message}) — продолжаем установку.");
            return true;
        }
    }

    public static void LaunchSilentUpdate(string setupExePath, string installDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = setupExePath,
            Arguments = $"--silent-update --target \"{installDirectory.TrimEnd('\\')}\" --pid {Environment.ProcessId}",
            UseShellExecute = true
        };
        Process.Start(psi);
    }

    public static void CleanupTempUpdateInstallers(string? explicitPath = null)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
                File.Delete(explicitPath);
        }
        catch { }

        try
        {
            foreach (string file in Directory.GetFiles(Path.GetTempPath(), "ouRoute-Setup-*.exe"))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }

        // Clean stale .NET single-file native extraction folders from earlier builds/updates
        try
        {
            string netDir = Path.Combine(Path.GetTempPath(), ".net");
            if (Directory.Exists(netDir))
            {
                string currentAppDir = AppContext.BaseDirectory.TrimEnd('\\');
                foreach (string sub in Directory.GetDirectories(netDir, "ouRoute*"))
                {
                    try
                    {
                        if (!string.Equals(sub.TrimEnd('\\'), currentAppDir, StringComparison.OrdinalIgnoreCase) &&
                            Directory.GetLastWriteTimeUtc(sub) < DateTime.UtcNow.AddMinutes(-2))
                        {
                            Directory.Delete(sub, recursive: true);
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    private async Task<(string? Content, DateTimeOffset? NetworkDate)> DownloadWithFallbackAsync(string fileName, CancellationToken ct)
    {
        string ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        string[] urls =
        [
            $"{JsDelivrBase}{fileName}?t={ts}",
            $"{RawGitHubBase}{fileName}?t={ts}"
        ];

        foreach (string url in urls)
        {
            try
            {
                using var resp = await _http.GetAsync(url, ct);
                if (resp.IsSuccessStatusCode)
                {
                    string content = await resp.Content.ReadAsStringAsync(ct);
                    if (!string.IsNullOrWhiteSpace(content))
                        return (content, resp.Headers.Date);
                }
            }
            catch
            {
                // Try fallback
            }
        }

        return (null, null);
    }
}
