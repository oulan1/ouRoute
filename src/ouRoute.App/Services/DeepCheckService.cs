using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using ouRoute.Shared.Models;

namespace ouRoute.App.Services;

public sealed record DeepCheckProgress(int CompletedProfiles, int TotalProfiles, string CurrentProfileId, string CurrentProfileName, DeepCheckResult? LatestResult);

/// <summary>
/// Runs zapret-accurate 12-target deep DPI checks (curl.exe HEAD HTTP/1.1 + TLS 1.2 + TLS 1.3),
/// 4-target quick auto-selection, and Pro connection verification.
/// </summary>
public sealed class DeepCheckService
{
    private readonly AppLogger _logger;
    private readonly CoreEngineService _engine;
    private readonly SettingsStore _store;

    private static readonly string CurlPath = Path.Combine(Environment.SystemDirectory, "curl.exe");

    private static readonly (string Name, string Url)[] DeepTargets =
    [
        ("DiscordMain", "https://discord.com"),
        ("DiscordGateway", "https://gateway.discord.gg"),
        ("DiscordCDN", "https://cdn.discordapp.com"),
        ("DiscordUpdates", "https://updates.discord.com"),
        ("YouTubeWeb", "https://www.youtube.com"),
        ("YouTubeShort", "https://youtu.be"),
        ("YouTubeImage", "https://i.ytimg.com"),
        ("YouTubeVideoRedirect", "https://redirector.googlevideo.com"),
        ("GoogleMain", "https://www.google.com"),
        ("GoogleGstatic", "https://www.gstatic.com"),
        ("CloudflareWeb", "https://www.cloudflare.com"),
        ("CloudflareCDN", "https://cdnjs.cloudflare.com")
    ];

    private static readonly (string Name, string Url)[] QuickTargets =
    [
        ("YouTubeWeb", "https://www.youtube.com"),
        ("YouTubeImage", "https://i.ytimg.com"),
        ("DiscordMain", "https://discord.com"),
        ("DiscordGateway", "https://gateway.discord.gg")
    ];

    public DeepCheckService(AppLogger logger, CoreEngineService engine, SettingsStore store)
    {
        _logger = logger;
        _engine = engine;
        _store = store;
    }

    public async Task<Dictionary<string, DeepCheckResult>> RunDeepCheckAsync(
        IReadOnlyList<DpiStrategy> strategies,
        IProgress<DeepCheckProgress>? progress,
        CancellationToken ct)
    {
        var results = new Dictionary<string, DeepCheckResult>(StringComparer.OrdinalIgnoreCase);

        try
        {
            for (int i = 0; i < strategies.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var strat = strategies[i];
                progress?.Report(new DeepCheckProgress(i, strategies.Count, strat.Id, strat.Name, null));

                var (errors, avgMs) = await TestSingleStrategyAsync(strat, DeepTargets, isFirstIteration: i == 0, ct);
                var res = new DeepCheckResult
                {
                    StrategyId = strat.Id,
                    Errors = errors,
                    TotalChecks = DeepTargets.Length,
                    AverageLatencyMs = avgMs,
                    CheckedAtUtc = DateTimeOffset.UtcNow
                };
                results[strat.Id] = res;
                if (_store.Settings.DeepCheckResults.TryGetValue(strat.Id, out var prevRes))
                    _store.Settings.PreviousDeepCheckErrors[strat.Id] = prevRes.Errors;
                _store.Settings.DeepCheckResults[strat.Id] = res;
                _store.SaveSettings();

                string msInfo = avgMs > 0 ? $" · ~{avgMs} мс" : string.Empty;
                _logger.Info($"Глубокая проверка [{strat.Name}]: {errors} ошибок из {DeepTargets.Length}{msInfo}.");
                progress?.Report(new DeepCheckProgress(i + 1, strategies.Count, strat.Id, strat.Name, res));
            }
        }
        finally
        {
            _engine.Stop(unloadDriver: true);
        }

        return results;
    }

    public async Task<DpiStrategy?> RunQuickAutoSelectAsync(
        IReadOnlyList<DpiStrategy> strategies,
        IProgress<DeepCheckProgress>? progress,
        CancellationToken ct)
    {
        DpiStrategy? bestFallback = null;
        int bestErrors = int.MaxValue;

        try
        {
            for (int i = 0; i < strategies.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var strat = strategies[i];
                progress?.Report(new DeepCheckProgress(i, strategies.Count, strat.Id, strat.Name, null));

                var (errors, _) = await TestSingleStrategyAsync(strat, QuickTargets, isFirstIteration: i == 0, ct);
                if (errors < bestErrors)
                {
                    bestErrors = errors;
                    bestFallback = strat;
                }

                if (errors == 0)
                {
                    _logger.Info($"Автоподбор: найден рабочий профиль «{strat.Name}» (0 ошибок).");
                    return strat;
                }
            }
        }
        finally
        {
            _engine.Stop(unloadDriver: true);
        }

        if (bestFallback is not null)
            _logger.Info($"Автоподбор завершён: лучший профиль «{bestFallback.Name}» ({bestErrors} ошибок).");
        return bestFallback;
    }

    public async Task<bool> ConfirmLiveHttpTrafficAsync(int? localProxyPort, CancellationToken ct)
    {
        string[] probeUrls =
        [
            "https://www.gstatic.com/generate_204",
            "https://www.youtube.com",
            "https://discord.com"
        ];

        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = localProxyPort.HasValue,
            Proxy = localProxyPort.HasValue ? new WebProxy($"http://127.0.0.1:{localProxyPort.Value}") : null,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };

        foreach (string url in probeUrls)
        {
            try
            {
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                int code = (int)resp.StatusCode;
                if (code is 200 or 204 or 301 or 302)
                    return true;
            }
            catch { }
        }

        return false;
    }

    public static async Task<bool> CheckQuickConnectivityAsync(CancellationToken ct = default)
    {
        try
        {
            using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(4) };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            using var resp = await http.GetAsync("https://www.gstatic.com/generate_204", HttpCompletionOption.ResponseHeadersRead, ct);
            return (int)resp.StatusCode is 200 or 204 or 301 or 302;
        }
        catch
        {
            return false;
        }
    }

    private async Task<(int Errors, int AvgMs)> TestSingleStrategyAsync(
        DpiStrategy strategy,
        (string Name, string Url)[] targets,
        bool isFirstIteration,
        CancellationToken ct)
    {
        try
        {
            await _engine.StartAsync(strategy, _store.Settings, null, ct, lightPerfFilter: false, unloadDriverBeforeStart: isFirstIteration);
            await Task.Delay(500, ct);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Ошибка запуска {strategy.Name} при проверке: {ex.Message}");
            return (targets.Length, 0);
        }

        var tasks = targets.Select(t => ProbeTargetZapretStyleAsync(t.Url, ct));
        var outcomes = await Task.WhenAll(tasks);
        int errors = outcomes.Count(o => !o.Ok);
        var okLatencies = outcomes.Where(o => o.Ok && o.AvgMs > 0).Select(o => o.AvgMs).ToList();
        int avgMs = okLatencies.Count > 0 ? (int)Math.Round(okLatencies.Average()) : 0;
        return (errors, avgMs);
    }

    /// <summary>
    /// Mirrors zapret's test zapret.ps1 standard target checks:
    /// runs Windows curl.exe HEAD probes across HTTP/1.1, TLS 1.2, and TLS 1.3;
    /// UNSUP is ignored (just like YouTubeVideoRedirect HTTP:UNSUP in zapret),
    /// while SSL hijacks or connection failures count as target errors.
    /// </summary>
    private static async Task<(bool Ok, int AvgMs)> ProbeTargetZapretStyleAsync(string url, CancellationToken ct)
    {
        if (!File.Exists(CurlPath))
            return await ProbeWithHttpClientFallbackAsync(url, ct);

        string[][] protocolArgs =
        [
            ["--http1.1"],
            ["--tlsv1.2", "--tls-max", "1.2"],
            ["--tlsv1.3", "--tls-max", "1.3"]
        ];

        int validSuccesses = 0;
        int failures = 0;
        long totalMs = 0;

        foreach (var proto in protocolArgs)
        {
            var (exit, stderr, elapsedMs) = await RunCurlHeadAsync(url, proto, ct);

            bool dnsOrSslHijack = Regex.IsMatch(
                stderr,
                @"Could not resolve host|certificate|SSL certificate problem|self[- ]?signed|certificate verify failed|unable to get local issuer certificate",
                RegexOptions.IgnoreCase);
            if (dnsOrSslHijack)
            {
                failures++;
                continue;
            }

            bool unsupported = exit == 35 || Regex.IsMatch(
                stderr,
                @"does not support|not supported|protocol\s+'?.+'?\s+not\s+supported|unsupported protocol|TLS.*not supported|Unrecognized option|Unknown option|unsupported option|unsupported feature|schannel",
                RegexOptions.IgnoreCase);
            if (unsupported)
                continue; // UNSUP is not an error in zapret

            if (exit == 0)
            {
                validSuccesses++;
                totalMs += elapsedMs;
            }
            else
            {
                failures++;
            }
        }

        // Target is considered passing if it had no errors (and at least one protocol succeeded)
        bool ok = failures == 0 && validSuccesses > 0;
        int avg = validSuccesses > 0 ? (int)Math.Max(1, totalMs / validSuccesses) : 0;
        return (ok, avg);
    }

    private static async Task<(int ExitCode, string Stderr, long ElapsedMs)> RunCurlHeadAsync(string url, string[] extraArgs, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = CurlPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-q");
        psi.ArgumentList.Add("--noproxy");
        psi.ArgumentList.Add("*");
        psi.ArgumentList.Add("-I");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add("-m");
        psi.ArgumentList.Add("4");
        psi.ArgumentList.Add("--connect-timeout");
        psi.ArgumentList.Add("2");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("NUL");
        psi.ArgumentList.Add("-w");
        psi.ArgumentList.Add("%{http_code}");
        psi.ArgumentList.Add("--show-error");
        foreach (string a in extraArgs)
            psi.ArgumentList.Add(a);
        psi.ArgumentList.Add(url);

        try
        {
            var sw = Stopwatch.StartNew();
            using var proc = Process.Start(psi);
            if (proc is null) return (-1, "Failed to start curl", 0);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            string err = await proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);
            sw.Stop();
            return (proc.ExitCode, err, sw.ElapsedMilliseconds);
        }
        catch
        {
            return (-1, "Timeout", 0);
        }
    }

    private static async Task<(bool Ok, int AvgMs)> ProbeWithHttpClientFallbackAsync(string url, CancellationToken ct)
    {
        try
        {
            using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(3.5) };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            var sw = Stopwatch.StartNew();
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            sw.Stop();
            return ((int)resp.StatusCode < 500, (int)sw.ElapsedMilliseconds);
        }
        catch
        {
            return (false, 0);
        }
    }
}
