using System.Net.Http;

namespace ouRoute.App.Services;

/// <summary>
/// Lightweight background watchdog for active DPI/Smart sessions.
/// After 3 consecutive failed connectivity probes (spaced 2.5 min apart), requests switching
/// to the next best working strategy from DeepCheckResults.
/// </summary>
public sealed class DpiWatchdogService : IDisposable
{
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromMinutes(2.5);
    private const int ConsecutiveFailuresThreshold = 3;

    private readonly AppLogger _logger;
    private readonly HttpClient _http;
    private CancellationTokenSource? _cts;
    private int _consecutiveFailures;

    public event Action? FallbackRequested;

    public DpiWatchdogService(AppLogger logger)
    {
        _logger = logger;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(4)
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
    }

    public void Start()
    {
        Stop();
        _consecutiveFailures = 0;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() => LoopAsync(ct), ct);
    }

    public void Stop()
    {
        var cts = _cts;
        _cts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        string[] urls = ["https://www.youtube.com", "https://discord.com"];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(ProbeInterval, ct);
                bool anyOk = false;
                foreach (string url in urls)
                {
                    if (ct.IsCancellationRequested) return;
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Head, url);
                        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                        anyOk = true;
                        break;
                    }
                    catch { }
                }

                if (anyOk)
                {
                    _consecutiveFailures = 0;
                    continue;
                }

                _consecutiveFailures++;
                _logger.Warn($"DPI Watchdog: сбой проверки доступа ({_consecutiveFailures}/{ConsecutiveFailuresThreshold}).");
                if (_consecutiveFailures >= ConsecutiveFailuresThreshold)
                {
                    _consecutiveFailures = 0;
                    FallbackRequested?.Invoke();
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch { }
        }
    }

    public void Dispose()
    {
        Stop();
        _http.Dispose();
    }
}
