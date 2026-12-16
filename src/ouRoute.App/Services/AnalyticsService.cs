using System.Net.NetworkInformation;
using ouRoute.Shared.Models;

namespace ouRoute.App.Services;

public readonly record struct TrafficSample(long RxDelta, long TxDelta);

/// <summary>
/// Tracks session & cumulative uptime, exact Proxy bridge bytes/connections,
/// lightweight NetworkInterface delta in DPI mode, and recent samples for bar charts.
/// </summary>
public sealed class AnalyticsService
{
    private readonly SettingsStore _store;
    private readonly LocalProxyServer _proxyServer;
    private readonly Queue<TrafficSample> _history = new();
    private const int MaxSamples = 12;

    private DateTimeOffset? _sessionStartedUtc;
    private long _lastProxyRx;
    private long _lastProxyTx;
    private long _lastProxyConns;
    private long _lastNicRx;
    private long _lastNicTx;
    private int _lastTcpEstablished;
    private long _lastTickEpochSeconds;

    public TimeSpan CurrentSessionDuration =>
        _sessionStartedUtc.HasValue ? DateTimeOffset.UtcNow - _sessionStartedUtc.Value : TimeSpan.Zero;

    public long SessionBytesReceived { get; private set; }
    public long SessionBytesSent { get; private set; }
    public long SessionConnections { get; private set; }
    public IReadOnlyList<TrafficSample> RecentSamples => [.. _history];

    public AnalyticsService(SettingsStore store, LocalProxyServer proxyServer)
    {
        _store = store;
        _proxyServer = proxyServer;
    }

    public void BeginSession()
    {
        _sessionStartedUtc = DateTimeOffset.UtcNow;
        _lastTickEpochSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        SessionBytesReceived = 0;
        SessionBytesSent = 0;
        SessionConnections = 0;
        _history.Clear();

        _lastProxyRx = _proxyServer.BytesReceived;
        _lastProxyTx = _proxyServer.BytesSent;
        _lastProxyConns = _proxyServer.ConnectionsHandled;

        (_lastNicRx, _lastNicTx) = ReadActiveNicBytes();
        _lastTcpEstablished = ReadTcpEstablishedCount();
    }

    public void EndSession()
    {
        Tick(ConnectionMode.Dpi, isConnected: false, trackTraffic: false);
        _sessionStartedUtc = null;
        _store.SaveAnalytics();
    }

    public void Tick(ConnectionMode mode, bool isConnected, bool trackTraffic)
    {
        if (!isConnected || !_sessionStartedUtc.HasValue)
            return;

        long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long dt = Math.Max(0, Math.Min(10, nowSec - _lastTickEpochSeconds));
        _lastTickEpochSeconds = nowSec;
        _store.Analytics.TotalConnectedSeconds += dt;

        if (!trackTraffic)
            return;

        long pRx = _proxyServer.BytesReceived;
        long pTx = _proxyServer.BytesSent;
        long pConns = _proxyServer.ConnectionsHandled;
        long dProxyRx = Math.Max(0, pRx - _lastProxyRx);
        long dProxyTx = Math.Max(0, pTx - _lastProxyTx);
        long dProxyConns = Math.Max(0, pConns - _lastProxyConns);
        _lastProxyRx = pRx;
        _lastProxyTx = pTx;
        _lastProxyConns = pConns;

        if (mode == ConnectionMode.Proxy)
        {
            ApplyDelta(dProxyRx, dProxyTx, dProxyConns);
        }
        else
        {
            var (nicRx, nicTx) = ReadActiveNicBytes();
            long dNicRx = Math.Max(0, nicRx - _lastNicRx);
            long dNicTx = Math.Max(0, nicTx - _lastNicTx);
            _lastNicRx = nicRx;
            _lastNicTx = nicTx;

            int tcpCount = ReadTcpEstablishedCount();
            long dTcp = Math.Max(0, tcpCount - _lastTcpEstablished);
            _lastTcpEstablished = tcpCount;

            long rx = Math.Max(dNicRx, dProxyRx);
            long tx = Math.Max(dNicTx, dProxyTx);
            long conns = mode == ConnectionMode.Smart ? dProxyConns + dTcp : dTcp;
            ApplyDelta(rx, tx, conns);
        }

        _store.SaveAnalytics();
    }

    private void ApplyDelta(long rx, long tx, long conns)
    {
        SessionBytesReceived += rx;
        SessionBytesSent += tx;
        SessionConnections += conns;

        _store.Analytics.TotalBytesReceived += rx;
        _store.Analytics.TotalBytesSent += tx;
        _store.Analytics.TotalBypassedConnections += conns;

        if (_history.Count >= MaxSamples)
            _history.Dequeue();
        _history.Enqueue(new TrafficSample(rx, tx));
    }

    private static (long Rx, long Tx) ReadActiveNicBytes()
    {
        long rx = 0, tx = 0;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var stats = nic.GetIPStatistics();
                rx += stats.BytesReceived;
                tx += stats.BytesSent;
            }
        }
        catch { }

        return (rx, tx);
    }

    private static int ReadTcpEstablishedCount()
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpConnections()
                .Count(c => c.State == TcpState.Established);
        }
        catch
        {
            return 0;
        }
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }

        return idx == 0 ? $"{bytes} {units[idx]}" : $"{val:0.0} {units[idx]}";
    }

    public static string FormatDuration(TimeSpan span)
    {
        if (span.TotalHours >= 1)
            return $"{(int)span.TotalHours:D2}:{span.Minutes:D2}:{span.Seconds:D2}";
        return $"{span.Minutes:D2}:{span.Seconds:D2}";
    }
}
