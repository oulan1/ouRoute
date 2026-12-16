using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using ouRoute.Shared.Models;
using ouRoute.Shared.Services;

namespace ouRoute.App.Services;

/// <summary>
/// Serves /proxy.pac on 127.0.0.1:&lt;port&gt; and cleanly manages Windows Internet Settings AutoConfigURL.
/// </summary>
public sealed class PacServerService : IDisposable
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
    private const int INTERNET_OPTION_REFRESH = 37;

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    private readonly AppLogger _logger;
    private readonly SettingsStore _settingsStore;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private string _pacScript = string.Empty;

    public int PacPort { get; private set; }
    public bool IsActive => _listener is not null;

    public PacServerService(AppLogger logger, SettingsStore settingsStore)
    {
        _logger = logger;
        _settingsStore = settingsStore;
    }

    public void StartAndApplyPac(int localProxyPort, string? activeUpstreamHost)
    {
        StopAndRestorePac();

        UpdatePacScript(localProxyPort, activeUpstreamHost);

        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(32);
        PacPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _ = ServeLoopAsync(_listener, _cts.Token);

        string pacUrl = $"http://127.0.0.1:{PacPort}/proxy.pac";
        ApplyWindowsPacUrl(pacUrl);
        _logger.Info($"Системный PAC активирован: {pacUrl}");
    }

    public void UpdatePacScript(int localProxyPort, string? activeUpstreamHost)
    {
        var baseProxyDomains = PacScriptGenerator.NormalizeDomains(
            SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedProxyDomainsPath, "proxy-domains.txt")
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

        var customProxyDomains = PacScriptGenerator.NormalizeDomains(
            File.Exists(AppPaths.CustomProxyDomainsPath)
                ? File.ReadAllLines(AppPaths.CustomProxyDomainsPath, Encoding.UTF8)
                : []);

        var excludeDomains = PacScriptGenerator.NormalizeDomains(
            SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedListExcludePath, "list-exclude.txt")
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

        _pacScript = PacScriptGenerator.Generate(
            localProxyPort,
            baseProxyDomains.Concat(customProxyDomains),
            excludeDomains,
            _settingsStore.Settings.ProxyAllBrowserTraffic,
            activeUpstreamHost);
    }

    public void StopAndRestorePac()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _listener = null;
        PacPort = 0;

        RestoreWindowsPacIfOwned();
    }

    public void RecoverOrphanedPacOnStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, writable: true);
            string? current = key?.GetValue("AutoConfigURL")?.ToString();
            bool looksLikeOurPac = current is not null &&
                current.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) &&
                current.EndsWith("/proxy.pac", StringComparison.OrdinalIgnoreCase);

            if (_settingsStore.Settings.HasActivePacOverride || looksLikeOurPac)
            {
                RestoreWindowsPacIfOwned();
                _logger.Warn("Обнаружен и откачен незакрытый PAC-прокси после предыдущего сбоя.");
            }
        }
        catch
        {
            // Best-effort startup cleanup
        }
    }

    private void ApplyWindowsPacUrl(string pacUrl)
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(InternetSettingsKey, writable: true);

        if (!_settingsStore.Settings.HasActivePacOverride)
        {
            object? prev = key?.GetValue("AutoConfigURL");
            _settingsStore.Settings.HadPreviousAutoConfigUrl = prev is not null;
            _settingsStore.Settings.PreviousAutoConfigUrl = prev?.ToString();
            _settingsStore.Settings.HasActivePacOverride = true;
            _settingsStore.SaveSettings();
        }

        key?.SetValue("AutoConfigURL", pacUrl, RegistryValueKind.String);
        NotifyWinInetSettingsChanged();
    }

    private void RestoreWindowsPacIfOwned()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, writable: true);
            if (key is null) return;

            string? current = key.GetValue("AutoConfigURL")?.ToString();
            bool ownsCurrent = _settingsStore.Settings.HasActivePacOverride ||
                (current is not null && current.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) && current.EndsWith("/proxy.pac", StringComparison.OrdinalIgnoreCase));

            if (!ownsCurrent) return;

            if (_settingsStore.Settings.HadPreviousAutoConfigUrl &&
                !string.IsNullOrWhiteSpace(_settingsStore.Settings.PreviousAutoConfigUrl))
            {
                key.SetValue("AutoConfigURL", _settingsStore.Settings.PreviousAutoConfigUrl, RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
            }

            _settingsStore.Settings.HasActivePacOverride = false;
            _settingsStore.Settings.PreviousAutoConfigUrl = null;
            _settingsStore.Settings.HadPreviousAutoConfigUrl = false;
            _settingsStore.SaveSettings();

            NotifyWinInetSettingsChanged();
            _logger.Info("Системный PAC (AutoConfigURL) восстановлен.");
        }
        catch (Exception ex)
        {
            _logger.Warn($"Не удалось откатить AutoConfigURL: {ex.Message}");
        }
    }

    public static void NotifyWinInetSettingsChanged()
    {
        InternetSetOption(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
    }

    private async Task ServeLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch
            {
                break;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        byte[] buf = new byte[1024];
                        _ = await stream.ReadAsync(buf, ct);

                        byte[] body = Encoding.UTF8.GetBytes(_pacScript);
                        string headers =
                            "HTTP/1.1 200 OK\r\n" +
                            "Content-Type: application/x-ns-proxy-autoconfig; charset=utf-8\r\n" +
                            $"Content-Length: {body.Length}\r\n" +
                            "Cache-Control: no-store\r\n" +
                            "Connection: close\r\n\r\n";

                        byte[] hdrBytes = Encoding.ASCII.GetBytes(headers);
                        await stream.WriteAsync(hdrBytes, ct);
                        await stream.WriteAsync(body, ct);
                        await stream.FlushAsync(ct);
                    }
                    catch { }
                }
            }, ct);
        }
    }

    public void Dispose() => StopAndRestorePac();
}
