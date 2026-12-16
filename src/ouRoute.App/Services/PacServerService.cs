using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using ouRoute.Shared.Models;
using ouRoute.Shared.Services;

namespace ouRoute.App.Services;

/// <summary>
/// Serves /proxy.pac on 127.0.0.1:&lt;port&gt; and cleanly manages Windows Internet Settings
/// (selective AutoConfigURL PAC in normal mode, or native ProxyServer when "proxy all" is enabled).
/// </summary>
public sealed class PacServerService : IDisposable
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string GlobalProxyOverride = "localhost;127.*;10.*;172.16.*;192.168.*;169.254.*;<local>;*.ru;*.su;*.рф";

    private const int INTERNET_OPTION_REFRESH = 37;
    private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
    private const int INTERNET_OPTION_PER_CONNECTION_OPTION = 75;
    private const int INTERNET_PER_CONN_FLAGS = 1;
    private const int INTERNET_PER_CONN_PROXY_SERVER = 2;
    private const int INTERNET_PER_CONN_PROXY_BYPASS = 3;
    private const int INTERNET_PER_CONN_AUTOCONFIG_URL = 4;
    private const int PROXY_TYPE_DIRECT = 0x00000001;
    private const int PROXY_TYPE_PROXY = 0x00000002;
    private const int PROXY_TYPE_AUTO_PROXY_URL = 0x00000004;

    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool InternetQueryOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, ref int lpdwBufferLength);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint Msg,
        IntPtr wParam,
        string lParam,
        uint fuFlags,
        uint uTimeout,
        out UIntPtr lpdwResult);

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
    private int _localProxyPort;
    private int _loggedFirstPacFetch;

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

        _localProxyPort = localProxyPort;
        Interlocked.Exchange(ref _loggedFirstPacFetch, 0);
        UpdatePacScript(localProxyPort, activeUpstreamHost);

        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(64);
        PacPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _ = ServeLoopAsync(_listener, _cts.Token);

        ApplyCurrentProxyMode();
    }

    public void UpdatePacScript(int localProxyPort, string? activeUpstreamHost)
    {
        _localProxyPort = localProxyPort;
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
            ApplyCurrentProxyMode();
            _logger.Info("Конфигурация системного прокси обновлена.");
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
        _localProxyPort = 0;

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
                _logger.Warn("Обнаружен и откачен незакрытый системный прокси после предыдущего сбоя.");
            }
        }
        catch
        {
            // Best-effort startup cleanup
        }
    }

    private void ApplyCurrentProxyMode()
    {
        if (_settingsStore.Settings.ProxyAllBrowserTraffic && _localProxyPort > 0)
        {
            ApplyWindowsGlobalProxy($"127.0.0.1:{_localProxyPort}");
            _logger.Info($"Включён глобальный прокси браузера: 127.0.0.1:{_localProxyPort}");
        }
        else
        {
            string pacUrl = $"http://127.0.0.1:{PacPort}/proxy.pac?v={++_pacVersion}";
            ApplyWindowsPacUrl(pacUrl);
            _logger.Info($"Системный PAC активирован: {pacUrl}");
        }
    }

    private void SavePreviousProxySnapshotIfNeeded(RegistryKey? key)
    {
        if (_settingsStore.Settings.HasActivePacOverride || key is null)
            return;

        object? prevPac = key.GetValue("AutoConfigURL");
        _settingsStore.Settings.HadPreviousAutoConfigUrl = prevPac is not null;
        _settingsStore.Settings.PreviousAutoConfigUrl = prevPac?.ToString();
        _settingsStore.Settings.PreviousWinInetFlags = QueryWinInetFlags();
        _settingsStore.Settings.PreviousProxyEnable = key.GetValue("ProxyEnable") is int pe ? pe : null;
        _settingsStore.Settings.PreviousProxyServer = key.GetValue("ProxyServer")?.ToString();
        _settingsStore.Settings.PreviousProxyOverride = key.GetValue("ProxyOverride")?.ToString();
        _settingsStore.Settings.HasActivePacOverride = true;
        _settingsStore.SaveSettings();
    }

    private void ApplyWindowsPacUrl(string pacUrl)
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(InternetSettingsKey, writable: true);

        SavePreviousProxySnapshotIfNeeded(key);

        key?.SetValue("AutoConfigURL", pacUrl, RegistryValueKind.String);
        key?.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
        SetWinInetOptions(PROXY_TYPE_DIRECT | PROXY_TYPE_AUTO_PROXY_URL, pacUrl: pacUrl, proxyServer: null, proxyBypass: null);
        NotifyWinInetSettingsChanged();
    }

    private void ApplyWindowsGlobalProxy(string proxyEndpoint)
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(InternetSettingsKey, writable: true);

        SavePreviousProxySnapshotIfNeeded(key);

        key?.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
        key?.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
        key?.SetValue("ProxyServer", proxyEndpoint, RegistryValueKind.String);
        key?.SetValue("ProxyOverride", GlobalProxyOverride, RegistryValueKind.String);
        SetWinInetOptions(PROXY_TYPE_DIRECT | PROXY_TYPE_PROXY, pacUrl: null, proxyServer: proxyEndpoint, proxyBypass: GlobalProxyOverride);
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
            int prevEnable = _settingsStore.Settings.PreviousProxyEnable ?? 0;
            string? prevServer = _settingsStore.Settings.PreviousProxyServer;
            string? prevOverride = _settingsStore.Settings.PreviousProxyOverride;

            if (prevUrl is not null)
                key.SetValue("AutoConfigURL", prevUrl, RegistryValueKind.String);
            else
                key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);

            key.SetValue("ProxyEnable", prevEnable, RegistryValueKind.DWord);
            if (prevServer is not null)
                key.SetValue("ProxyServer", prevServer, RegistryValueKind.String);
            else
                key.DeleteValue("ProxyServer", throwOnMissingValue: false);

            if (prevOverride is not null)
                key.SetValue("ProxyOverride", prevOverride, RegistryValueKind.String);
            else
                key.DeleteValue("ProxyOverride", throwOnMissingValue: false);

            SetWinInetOptions(restoreFlags, pacUrl: prevUrl, proxyServer: prevServer, proxyBypass: prevOverride);

            _settingsStore.Settings.HasActivePacOverride = false;
            _settingsStore.Settings.PreviousAutoConfigUrl = null;
            _settingsStore.Settings.HadPreviousAutoConfigUrl = false;
            _settingsStore.Settings.PreviousWinInetFlags = null;
            _settingsStore.Settings.PreviousProxyEnable = null;
            _settingsStore.Settings.PreviousProxyServer = null;
            _settingsStore.Settings.PreviousProxyOverride = null;
            _settingsStore.SaveSettings();

            NotifyWinInetSettingsChanged();
            _logger.Info("Системный прокси/PAC (AutoConfigURL) восстановлен.");
        }
        catch (Exception ex)
        {
            _logger.Warn($"Не удалось откатить системный прокси: {ex.Message}");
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

    private static void SetWinInetOptions(int flags, string? pacUrl, string? proxyServer, string? proxyBypass)
    {
        var allocatedStrings = new List<IntPtr>();
        try
        {
            var options = new List<INTERNET_PER_CONN_OPTION>
            {
                new()
                {
                    dwOption = INTERNET_PER_CONN_FLAGS,
                    Value = new INTERNET_PER_CONN_OPTION_VALUE { dwValue = flags }
                }
            };

            if (pacUrl is not null)
            {
                IntPtr p = Marshal.StringToHGlobalUni(pacUrl);
                allocatedStrings.Add(p);
                options.Add(new INTERNET_PER_CONN_OPTION
                {
                    dwOption = INTERNET_PER_CONN_AUTOCONFIG_URL,
                    Value = new INTERNET_PER_CONN_OPTION_VALUE { pszValue = p }
                });
            }

            if (proxyServer is not null)
            {
                IntPtr p = Marshal.StringToHGlobalUni(proxyServer);
                allocatedStrings.Add(p);
                options.Add(new INTERNET_PER_CONN_OPTION
                {
                    dwOption = INTERNET_PER_CONN_PROXY_SERVER,
                    Value = new INTERNET_PER_CONN_OPTION_VALUE { pszValue = p }
                });
            }

            if (proxyBypass is not null)
            {
                IntPtr p = Marshal.StringToHGlobalUni(proxyBypass);
                allocatedStrings.Add(p);
                options.Add(new INTERNET_PER_CONN_OPTION
                {
                    dwOption = INTERNET_PER_CONN_PROXY_BYPASS,
                    Value = new INTERNET_PER_CONN_OPTION_VALUE { pszValue = p }
                });
            }

            int optSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTION>();
            IntPtr optsPtr = Marshal.AllocHGlobal(optSize * options.Count);
            IntPtr listPtr = IntPtr.Zero;
            try
            {
                for (int i = 0; i < options.Count; i++)
                    Marshal.StructureToPtr(options[i], IntPtr.Add(optsPtr, optSize * i), false);

                var list = new INTERNET_PER_CONN_OPTION_LIST
                {
                    dwSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTION_LIST>(),
                    pszConnection = IntPtr.Zero,
                    dwOptionCount = options.Count,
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
                Marshal.FreeHGlobal(optsPtr);
            }
        }
        catch { }
        finally
        {
            foreach (IntPtr ptr in allocatedStrings)
                Marshal.FreeHGlobal(ptr);
        }
    }

    public static void NotifyWinInetSettingsChanged()
    {
        InternetSetOption(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
        try { SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, IntPtr.Zero, "Internet Settings", SMTO_ABORTIFHUNG, 500, out _); } catch { }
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

                        if (Interlocked.Exchange(ref _loggedFirstPacFetch, 1) == 0)
                            _logger.Info("Браузер/система получили PAC-конфигурацию (/proxy.pac).");
                    }
                    catch { }
                }
            }, ct);
        }
    }

    public void Dispose() => StopAndRestorePac();
}
