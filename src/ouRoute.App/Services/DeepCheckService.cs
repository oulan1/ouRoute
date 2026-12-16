using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using ouRoute.Shared.Models;

namespace ouRoute.App.Services;

public sealed record DeepCheckProgress(int CompletedProfiles, int TotalProfiles, string CurrentProfileName, DeepCheckResult? LatestResult);

/// <summary>
/// Runs 12-target deep DPI checks, 4-target quick auto-selection, and Pro connection verification.
/// </summary>
public sealed class DeepCheckService
{
    private readonly AppLogger _logger;
    private readonly CoreEngineService _engine;
    private readonly SettingsStore _store;

    private static readonly (string Name, string Target, bool TlsOnly)[] DeepTargets =
    [
        ("DiscordMain", "https://discord.com", false),
        ("DiscordGateway", "https://gateway.discord.gg", false),
        ("DiscordCDN", "https://cdn.discordapp.com", false),
        ("DiscordUpdates", "https://updates.discord.com", false),
        ("YouTubeWeb", "https://www.youtube.com", false),
        ("YouTubeShort", "https://youtu.be", false),
        ("YouTubeImage", "https://i.ytimg.com", false),
        ("YouTubeVideoRedirect", "redirector.googlevideo.com", true),
        ("GoogleMain", "https://www.google.com", false),
        ("GoogleGstatic", "https://www.gstatic.com", false),
        ("CloudflareWeb", "https://www.cloudflare.com", false),
        ("CloudflareCDN", "https://cdnjs.cloudflare.com", false)
    ];

    private static readonly (string Name, string Target, bool TlsOnly)[] QuickTargets =
    [
        ("YouTubeWeb", "https://www.youtube.com", false),
        ("YouTubeImage", "https://i.ytimg.com", false),
        ("DiscordMain", "https://discord.com", false),
        ("DiscordGateway", "https://gateway.discord.gg", false)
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

        for (int i = 0; i < strategies.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var strat = strategies[i];
            progress?.Report(new DeepCheckProgress(i, strategies.Count, strat.Name, null));

            int errors = await TestSingleStrategyAsync(strat, DeepTargets, ct);
            var res = new DeepCheckResult
            {
                StrategyId = strat.Id,
                Errors = errors,
                TotalChecks = DeepTargets.Length,
                CheckedAtUtc = DateTimeOffset.UtcNow
            };
            results[strat.Id] = res;
            _store.Settings.DeepCheckResults[strat.Id] = res;
            _store.SaveSettings();

            _logger.Info($"Глубокая проверка [{strat.Name}]: {errors} ошибок из {DeepTargets.Length}.");
            progress?.Report(new DeepCheckProgress(i + 1, strategies.Count, strat.Name, res));
        }

        _engine.Stop();
        return results;
    }

    public async Task<DpiStrategy?> RunQuickAutoSelectAsync(
        IReadOnlyList<DpiStrategy> strategies,
        IProgress<DeepCheckProgress>? progress,
        CancellationToken ct)
    {
        DpiStrategy? bestFallback = null;
        int bestErrors = int.MaxValue;

        for (int i = 0; i < strategies.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var strat = strategies[i];
            progress?.Report(new DeepCheckProgress(i, strategies.Count, strat.Name, null));

            int errors = await TestSingleStrategyAsync(strat, QuickTargets, ct);
            if (errors < bestErrors)
            {
                bestErrors = errors;
                bestFallback = strat;
            }

            if (errors == 0)
            {
                _logger.Info($"Автоподбор: найден рабочий профиль «{strat.Name}» (0 ошибок).");
                _engine.Stop();
                return strat;
            }
        }

        _engine.Stop();
        if (bestFallback is not null)
            _logger.Info($"Автоподбор завершён: лучший профиль «{bestFallback.Name}» ({bestErrors} ошибок).");
        return bestFallback;
    }

    /// <summary>
    /// Confirms at least one 200/204/301/302 HTTP response (via local proxy if active, or direct)
    /// to safely trigger deferred Pro activation countdown.
    /// </summary>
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
            catch
            {
                // Try next probe
            }
        }

        return false;
    }

    private async Task<int> TestSingleStrategyAsync(
        DpiStrategy strategy,
        (string Name, string Target, bool TlsOnly)[] targets,
        CancellationToken ct)
    {
        try
        {
            await _engine.StartAsync(strategy, _store.Settings, null, ct);
            await Task.Delay(500, ct);
        }
        catch (Exception ex)
        {
            _logger.Warn($"Ошибка запуска {strategy.Name} при проверке: {ex.Message}");
            return targets.Length;
        }

        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(3500)
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(3800) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) ouRoute/1.0");

        var tasks = targets.Select(t => ProbeSingleTargetAsync(http, t.Target, t.TlsOnly, ct));
        bool[] outcomes = await Task.WhenAll(tasks);
        return outcomes.Count(ok => !ok);
    }

    private static async Task<bool> ProbeSingleTargetAsync(HttpClient http, string target, bool tlsOnly, CancellationToken ct)
    {
        try
        {
            if (tlsOnly)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(3500);
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(target, 443, cts.Token);
                using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = target }, cts.Token);
                return true;
            }

            using var resp = await http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, ct);
            return (int)resp.StatusCode < 500;
        }
        catch
        {
            return false;
        }
    }
}
