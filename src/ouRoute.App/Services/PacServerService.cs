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
    private const int INTERNET_OPTION_REFRESH = 37;
    private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
    private const int INTERNET_OPTION_PER_CONNECTION_OPTION = 75;
    private const int INTERNET_PER_CONN_FLAGS = 1;
    private const int INTERNET_PER_CONN_AUTOCONFIG_URL = 4;
    private const int PROXY_TYPE_DIRECT = 0x00000001;
    private const int PROXY_TYPE_AUTO_PROXY_URL = 0x00000004;

    [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool InternetQueryOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, ref int lpdwBufferLength);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct INTERNET_PER_CONN_OPTION_LIST
    {
        public int dwSize;
        public IntPtr pszConnection;
        public int dwOptionCount;
        public int dwOptionError;
        public IntPtr pOptions;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INTERNET_PER_CONN_OPTION_VALUE
    {
        [FieldOffset(0)]
        public int dwValue;
        [FieldOffset(0)]
        public IntPtr pszValue;
        [FieldOffset(0)]
        public System.Runtime.InteropServices.ComTypes.FILETIME ftValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INTERNET_PER_CONN_OPTION
    {
        public int dwOption;
        public INTERNET_PER_CONN_OPTION_VALUE Value;
    }

    private readonly AppLogger _logger;
    private readonly SettingsStore _settingsStore;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private string _pacScript = string.Empty;
    private int _pacVersion;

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

        string pacUrl = $"http://127.0.0.1:{PacPort}/proxy.pac?v={++_pacVersion}";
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

        if (IsActive && PacPort > 0)
        {
            string refreshedUrl = $"http://127.0.0.1:{PacPort}/proxy.pac?v={++_pacVersion}";
            ApplyWindowsPacUrl(refreshedUrl);
            _logger.Info($"PAC обновлён: {refreshedUrl}");
        }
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
                current.Contains("/proxy.pac", StringComparison.OrdinalIgnoreCase);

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
            _settingsStore.Settings.PreviousWinInetFlags = QueryWinInetFlags();
            _settingsStore.Settings.HasActivePacOverride = true;
            _settingsStore.SaveSettings();
        }

        key?.SetValue("AutoConfigURL", pacUrl, RegistryValueKind.String);
        SetWinInetPacOptions(PROXY_TYPE_DIRECT | PROXY_TYPE_AUTO_PROXY_URL, pacUrl);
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
                (current is not null && current.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) && current.Contains("/proxy.pac", StringComparison.OrdinalIgnoreCase));

            if (!ownsCurrent) return;

            string? prevUrl = _settingsStore.Settings.HadPreviousAutoConfigUrl && !string.IsNullOrWhiteSpace(_settingsStore.Settings.PreviousAutoConfigUrl)
                ? _settingsStore.Settings.PreviousAutoConfigUrl
                : null;
            int restoreFlags = _settingsStore.Settings.PreviousWinInetFlags ?? PROXY_TYPE_DIRECT;

            if (prevUrl is not null)
                key.SetValue("AutoConfigURL", prevUrl, RegistryValueKind.String);
            else
                key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);

            SetWinInetPacOptions(restoreFlags, prevUrl);

            _settingsStore.Settings.HasActivePacOverride = false;
            _settingsStore.Settings.PreviousAutoConfigUrl = null;
            _settingsStore.Settings.HadPreviousAutoConfigUrl = false;
            _settingsStore.Settings.PreviousWinInetFlags = null;
            _settingsStore.SaveSettings();

            NotifyWinInetSettingsChanged();
            _logger.Info("Системный PAC (AutoConfigURL) восстановлен.");
        }
        catch (Exception ex)
        {
            _logger.Warn($"Не удалось откатить AutoConfigURL: {ex.Message}");
        }
    }

    private static int? QueryWinInetFlags()
    {
        try
        {
            var opt = new INTERNET_PER_CONN_OPTION { dwOption = INTERNET_PER_CONN_FLAGS };
            int optSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTION>();
            IntPtr optPtr = Marshal.AllocHGlobal(optSize);
            IntPtr listPtr = IntPtr.Zero;
            try
            {
                Marshal.StructureToPtr(opt, optPtr, false);
                var list = new INTERNET_PER_CONN_OPTION_LIST
                {
                    dwSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTION_LIST>(),
                    pszConnection = IntPtr.Zero,
                    dwOptionCount = 1,
                    dwOptionError = 0,
                    pOptions = optPtr
                };
                int listSize = list.dwSize;
                listPtr = Marshal.AllocHGlobal(listSize);
                Marshal.StructureToPtr(list, listPtr, false);
                if (InternetQueryOption(IntPtr.Zero, INTERNET_OPTION_PER_CONNECTION_OPTION, listPtr, ref listSize))
                {
                    var res = Marshal.PtrToStructure<INTERNET_PER_CONN_OPTION>(optPtr);
                    return res.Value.dwValue;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(optPtr);
                if (listPtr != IntPtr.Zero) Marshal.FreeHGlobal(listPtr);
            }
        }
        catch { }
        return null;
    }

    private static void SetWinInetPacOptions(int flags, string? pacUrl)
    {
        try
        {
            int count = pacUrl is not null ? 2 : 1;
            int optSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTION>();
            IntPtr optsPtr = Marshal.AllocHGlobal(optSize * count);
            IntPtr urlPtr = pacUrl is not null ? Marshal.StringToHGlobalUni(pacUrl) : IntPtr.Zero;
            IntPtr listPtr = IntPtr.Zero;
            try
            {
                var opt0 = new INTERNET_PER_CONN_OPTION
                {
                    dwOption = INTERNET_PER_CONN_FLAGS,
                    Value = new INTERNET_PER_CONN_OPTION_VALUE { dwValue = flags }
                };
                Marshal.StructureToPtr(opt0, optsPtr, false);

                if (pacUrl is not null)
                {
                    var opt1 = new INTERNET_PER_CONN_OPTION
                    {
                        dwOption = INTERNET_PER_CONN_AUTOCONFIG_URL,
                        Value = new INTERNET_PER_CONN_OPTION_VALUE { pszValue = urlPtr }
                    };
                    Marshal.StructureToPtr(opt1, IntPtr.Add(optsPtr, optSize), false);
                }

                var list = new INTERNET_PER_CONN_OPTION_LIST
                {
                    dwSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTION_LIST>(),
                    pszConnection = IntPtr.Zero,
                    dwOptionCount = count,
                    dwOptionError = 0,
                    pOptions = optsPtr
                };
                listPtr = Marshal.AllocHGlobal(list.dwSize);
                Marshal.StructureToPtr(list, listPtr, false);
                InternetSetOption(IntPtr.Zero, INTERNET_OPTION_PER_CONNECTION_OPTION, listPtr, list.dwSize);
            }
            finally
            {
                if (listPtr != IntPtr.Zero) Marshal.FreeHGlobal(listPtr);
                if (urlPtr != IntPtr.Zero) Marshal.FreeHGlobal(urlPtr);
                Marshal.FreeHGlobal(optsPtr);
            }
        }
        catch { }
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
                        byte[] buf = new byte[2048];
                        int read = await stream.ReadAsync(buf, ct);
                        string reqHead = read > 0 ? Encoding.ASCII.GetString(buf, 0, read) : string.Empty;
                        bool isHead = reqHead.StartsWith("HEAD ", StringComparison.OrdinalIgnoreCase);

                        byte[] body = Encoding.UTF8.GetBytes(_pacScript);
                        string headers =
                            "HTTP/1.1 200 OK\r\n" +
                            "Content-Type: application/x-ns-proxy-autoconfig; charset=utf-8\r\n" +
                            $"Content-Length: {body.Length}\r\n" +
                            "Cache-Control: no-store, no-cache, must-revalidate\r\n" +
                            "Connection: close\r\n\r\n";

                        byte[] hdrBytes = Encoding.ASCII.GetBytes(headers);
                        await stream.WriteAsync(hdrBytes, ct);
                        if (!isHead)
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
