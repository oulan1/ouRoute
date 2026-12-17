using System.Collections.Concurrent;

namespace ouRoute.App.Services.TgWsProxy;

internal sealed class TgWsPool : IAsyncDisposable
{
    private readonly record struct PoolKey(int Dc, bool IsMedia, bool IsTestDc);

    private static readonly TimeSpan WsMaxAge = TimeSpan.FromSeconds(120);
    private const double BackoffInitialSec = 1.0;
    private const double BackoffMaxSec = 3600.0;

    private readonly ConcurrentDictionary<PoolKey, ConcurrentQueue<RawWebSocketClient>> _idle = new();
    private readonly ConcurrentDictionary<PoolKey, int> _refillRunning = new();
    private readonly ConcurrentDictionary<PoolKey, int> _failures = new();
    private readonly ConcurrentDictionary<PoolKey, DateTimeOffset> _retryAfter = new();
    private volatile bool _tryFrontingFirst;
    private volatile bool _disposed;

    public async Task<RawWebSocketClient?> GetAsync(int dc, bool isMedia, bool isTestDc, CancellationToken ct)
    {
        if (_disposed || !TgWsConstants.DcRedirects.TryGetValue(dc, out string? targetIp))
            return null;

        var key = new PoolKey(dc, isMedia, isTestDc);
        var queue = _idle.GetOrAdd(key, _ => new ConcurrentQueue<RawWebSocketClient>());

        while (queue.TryDequeue(out var ws))
        {
            if (ws.IsStaleOrClosed || (DateTimeOffset.UtcNow - ws.CreatedUtc) >= WsMaxAge)
            {
                _ = SafeDisposeAsync(ws);
                continue;
            }

            ScheduleRefill(key, targetIp);
            return ws;
        }

        ScheduleRefill(key, targetIp);
        return null;
    }

    public async Task<RawWebSocketClient?> TryConnectDirectOnceAsync(int dc, bool isMedia, bool isTestDc, CancellationToken ct)
    {
        if (_disposed || !TgWsConstants.DcRedirects.TryGetValue(dc, out string? targetIp))
            return null;

        string path = isTestDc ? TgWsConstants.WsPathTest : TgWsConstants.WsPath;
        return await ConnectOneAsync(targetIp, TgWsConstants.GetWsDomains(dc, isMedia), path, ct);
    }

    public void Warmup(bool isTestDc)
    {
        if (_disposed) return;
        foreach (var (dc, targetIp) in TgWsConstants.DcRedirects)
        {
            ScheduleRefill(new PoolKey(dc, false, isTestDc), targetIp);
            ScheduleRefill(new PoolKey(dc, true, isTestDc), targetIp);
        }
    }

    private void ScheduleRefill(PoolKey key, string targetIp)
    {
        if (_disposed) return;
        if (_retryAfter.TryGetValue(key, out var until) && DateTimeOffset.UtcNow < until)
            return;
        if (_refillRunning.TryAdd(key, 1))
        {
            _ = Task.Run(() => RefillAsync(key, targetIp));
        }
    }

    private async Task RefillAsync(PoolKey key, string targetIp)
    {
        try
        {
            var queue = _idle.GetOrAdd(key, _ => new ConcurrentQueue<RawWebSocketClient>());
            // Prune expired idle sockets first
            int keepCount = 0;
            var fresh = new List<RawWebSocketClient>();
            while (queue.TryDequeue(out var existing))
            {
                if (existing.IsStaleOrClosed || (DateTimeOffset.UtcNow - existing.CreatedUtc) >= WsMaxAge)
                    _ = SafeDisposeAsync(existing);
                else
                {
                    fresh.Add(existing);
                    keepCount++;
                }
            }
            foreach (var f in fresh)
                queue.Enqueue(f);

            int needed = TgWsConstants.DefaultPoolSize - keepCount;
            if (needed <= 0)
                return;

            string path = key.IsTestDc ? TgWsConstants.WsPathTest : TgWsConstants.WsPath;
            string[] domains = TgWsConstants.GetWsDomains(key.Dc, key.IsMedia);

            var tasks = Enumerable.Range(0, needed)
                .Select(_ => ConnectOneAsync(targetIp, domains, path, CancellationToken.None))
                .ToArray();

            var results = await Task.WhenAll(tasks);
            int connected = 0;
            foreach (var ws in results)
            {
                if (ws is null) continue;
                if (_disposed)
                {
                    _ = SafeDisposeAsync(ws);
                }
                else
                {
                    queue.Enqueue(ws);
                    connected++;
                }
            }

            if (connected > 0)
            {
                _failures.TryRemove(key, out _);
                _retryAfter.TryRemove(key, out _);
            }
            else
            {
                int fails = _failures.AddOrUpdate(key, 1, (_, prev) => prev + 1);
                double delaySec = Math.Min(BackoffInitialSec * Math.Pow(2, Math.Min(fails - 1, 12)), BackoffMaxSec);
                _retryAfter[key] = DateTimeOffset.UtcNow.AddSeconds(delaySec);
            }
        }
        finally
        {
            _refillRunning.TryRemove(key, out _);
        }
    }

    private async Task<RawWebSocketClient?> ConnectOneAsync(string targetIp, string[] domains, string path, CancellationToken ct)
    {
        bool[] modes = _tryFrontingFirst ? [true, false] : [false, true];
        foreach (string domain in domains)
        {
            foreach (bool fronted in modes)
            {
                try
                {
                    var ws = await RawWebSocketClient.ConnectAsync(
                        targetIp,
                        domain,
                        TimeSpan.FromSeconds(fronted ? 7 : 8),
                        path,
                        customSni: fronted ? TgWsConstants.DomainFrontingSni : null,
                        secure: true,
                        ct: ct);

                    _tryFrontingFirst = fronted;
                    return ws;
                }
                catch
                {
                    // try next mode / domain
                }
            }
        }
        return null;
    }

    private static async Task SafeDisposeAsync(RawWebSocketClient ws)
    {
        try { await ws.DisposeAsync(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        foreach (var q in _idle.Values)
        {
            while (q.TryDequeue(out var ws))
                await SafeDisposeAsync(ws);
        }
        _idle.Clear();
    }
}
