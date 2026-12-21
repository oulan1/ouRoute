using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using ouRoute.App.Services.TgWsProxy;
using ouRoute.Shared.Models;

namespace ouRoute.App.Services;

/// <summary>
/// Headless Win32 console host for Performance Mode (--perf-host / --perf-autostart).
/// Runs strictly before WPF / DirectX initialization to minimize RAM/CPU usage.
/// </summary>
public static class PerfConsoleHost
{
    private const int STD_OUTPUT_HANDLE = -11;
    private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;

    private const uint CTRL_C_EVENT = 0;
    private const uint CTRL_BREAK_EVENT = 1;
    private const uint CTRL_CLOSE_EVENT = 2;
    private const uint CTRL_LOGOFF_EVENT = 5;
    private const uint CTRL_SHUTDOWN_EVENT = 6;

    private delegate bool ConsoleCtrlDelegate(uint ctrlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetConsoleTitle(string lpConsoleTitle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate HandlerRoutine, bool Add);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    private static readonly ManualResetEventSlim ExitEvent = new(false);
    private static readonly object LifecycleSync = new();
    private static bool _cleanedUp;
    private static bool _reopenGuiOnExit = true;
    private static ConsoleCtrlDelegate? _ctrlHandlerRef;

    private static CoreEngineService? _engine;
    private static VlessTunnelService? _tunnel;
    private static PacServerService? _pac;
    private static TgWsProxyService? _tgWsProxy;
    private static SettingsStore? _store;
    private static SubscriptionService? _subscription;
    private static DpiStrategy? _activeStrategy;
    private static ProxyServerEntry? _activeProxy;
    private static List<ProxyServerEntry> _proxies = [];
    private static readonly HashSet<string> _failedProxyIds = new(StringComparer.OrdinalIgnoreCase);

    public static int Run(bool isAutostart)
    {
        Mutex? mutex = AcquireMutexWithHandoverWait();
        if (mutex is null)
            return 0;

        AllocConsole();
        SetConsoleTitle("ouCore — Режим производительности");
        EnableAnsiOutput();

        var logger = new AppLogger { IsEnabled = false };
        _store = new SettingsStore();
        _store.LoadAll();

        _subscription = new SubscriptionService(logger, _store);
        _subscription.RefreshClockAndExpiration();

        var syncService = new GitHubSyncService(logger, _store);
        _engine = new CoreEngineService(logger);
        _tunnel = new VlessTunnelService(logger);
        _pac = new PacServerService(logger, _store);
        _tgWsProxy = new TgWsProxyService(logger);

        CoreEngineService.StopCompetingZapret(logger);
        CoreEngineService.KillOrphanCoreProcesses();
        _pac.RecoverOrphanedPacOnStartup();

        _ctrlHandlerRef = OnConsoleCtrl;
        SetConsoleCtrlHandler(_ctrlHandlerRef, true);

        CancellationTokenSource debounceCts = new();
        void ScheduleSoftRestart(string reason)
        {
            lock (LifecycleSync)
            {
                if (_cleanedUp) return;
                debounceCts.Cancel();
                debounceCts.Dispose();
                debounceCts = new CancellationTokenSource();
                var token = debounceCts.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(2500, token);
                        if (!token.IsCancellationRequested && !_cleanedUp)
                        {
                            Console.WriteLine($"\x1b[38;2;161;161;170m[{DateTime.Now:HH:mm:ss}] Переподключение ({reason})...\x1b[0m");
                            await RestartServicesAsync(token);
                        }
                    }
                    catch { }
                }, token);
            }
        }

        PowerModeChangedEventHandler onPowerChanged = (_, e) =>
        {
            if (e.Mode == PowerModes.Resume)
                ScheduleSoftRestart("выход из сна");
        };
        NetworkAddressChangedEventHandler onNetAddrChanged = (_, _) => ScheduleSoftRestart("смена сети");
        NetworkAvailabilityChangedEventHandler onNetAvailChanged = (_, e) =>
        {
            if (e.IsAvailable) ScheduleSoftRestart("сеть восстановлена");
        };

        SystemEvents.PowerModeChanged += onPowerChanged;
        NetworkChange.NetworkAddressChanged += onNetAddrChanged;
        NetworkChange.NetworkAvailabilityChanged += onNetAvailChanged;

        _tunnel.UnexpectedExit += _msg => _ = Task.Run(FailoverTunnelAsync);
        _engine.ProcessExitedUnexpectedly += _ =>
        {
            if (!_cleanedUp && _activeStrategy is not null && _store.Settings.Mode is ConnectionMode.Dpi or ConnectionMode.Smart)
                ScheduleSoftRestart("перезапуск ouCore");
        };

        try
        {
            var freeStrategies = syncService.LoadFreeStrategies();
            var allStrategies = new List<DpiStrategy>(freeStrategies);
            if (_subscription.State.HasProAccess)
                allStrategies.AddRange(_subscription.DecryptedProStrategies);

            _proxies = _subscription.DecryptedProxies.ToList();

            var mode = _store.Settings.Mode;
            if (mode is ConnectionMode.Proxy or ConnectionMode.Smart && !_subscription.State.HasProAccess)
                mode = ConnectionMode.Dpi;

            _activeStrategy = allStrategies.FirstOrDefault(s =>
                string.Equals(s.Id, _store.Settings.SelectedStrategyId, StringComparison.OrdinalIgnoreCase))
                ?? allStrategies.FirstOrDefault();

            if (_activeStrategy is not null && _activeStrategy.IsPro && !_subscription.State.HasProAccess)
                _activeStrategy = freeStrategies.FirstOrDefault();

            RenderPurpleBanner(mode, _activeStrategy?.Name ?? "—", "запуск...");

            StartInitialAsync(mode).GetAwaiter().GetResult();

            if (_store.Settings.TgWsProxyEnabled)
            {
                string tgSecret = TgWsProxyService.EnsureOrCreateSecret(_store.Settings.TgWsProxySecret);
                _store.Settings.TgWsProxySecret = tgSecret;
                int tgPort = _store.Settings.TgWsProxyPort is >= 1024 and <= 65535 ? _store.Settings.TgWsProxyPort : 1443;
                _tgWsProxy.StartAsync(tgPort, tgSecret, _store.Settings.TgWsProxyCompatMode).GetAwaiter().GetResult();
            }

            RenderPurpleBanner(
                mode,
                _activeStrategy?.Name ?? "—",
                _activeProxy?.Name ?? (mode == ConnectionMode.Dpi ? "Не требуется" : "—"),
                running: true);

            // Drop temporary strategy catalog references & trim working set to minimize RAM footprint
            freeStrategies = null!;
            allStrategies = null!;
            syncService = null!;
            TrimWorkingSet();

            // Non-blocking keyboard listener for 'Q' while waiting for exit signal
            while (!ExitEvent.IsSet)
            {
                try
                {
                    if (Console.KeyAvailable)
                    {
                        var key = Console.ReadKey(intercept: true);
                        if (key.Key == ConsoleKey.Q || key.Key == ConsoleKey.Escape)
                        {
                            _reopenGuiOnExit = true;
                            ExitEvent.Set();
                            break;
                        }
                    }
                }
                catch { }
                ExitEvent.Wait(150);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\x1b[38;2;248;113;113mОшибка запуска: {ex.Message}\x1b[0m");
            Console.WriteLine("\x1b[38;2;161;161;170mНажмите Q или закройте окно, чтобы вернуться в интерфейс.\x1b[0m");
            while (!ExitEvent.IsSet)
            {
                try
                {
                    if (Console.KeyAvailable && Console.ReadKey(true).Key is ConsoleKey.Q or ConsoleKey.Enter)
                        break;
                }
                catch { }
                ExitEvent.Wait(150);
            }
        }
        finally
        {
            SystemEvents.PowerModeChanged -= onPowerChanged;
            NetworkChange.NetworkAddressChanged -= onNetAddrChanged;
            NetworkChange.NetworkAvailabilityChanged -= onNetAvailChanged;
            debounceCts.Cancel();
            PerformCleanupAndMaybeLaunchGui(mutex);
        }

        return 0;
    }

    private static async Task StartInitialAsync(ConnectionMode mode)
    {
        if (mode is ConnectionMode.Proxy or ConnectionMode.Smart)
        {
            _activeProxy = await ResolveProxyForConnectAsync();
            if (_activeProxy is null)
                throw new InvalidOperationException("Нет доступных VLESS-серверов для запуска Proxy/Smart.");

            await _tunnel!.StartAsync(_activeProxy);
            _pac!.StartAndApplyPac(_tunnel.ListenPort, _activeProxy.Host);
        }

        if (mode is ConnectionMode.Dpi or ConnectionMode.Smart)
        {
            if (_activeStrategy is null)
                throw new InvalidOperationException("Не найдена стратегия DPI.");

            await _engine!.StartAsync(
                _activeStrategy,
                _store!.Settings,
                extraExcludeHost: mode == ConnectionMode.Smart ? _activeProxy?.Host : null,
                lightPerfFilter: true);
        }

        _store!.Settings.WasBypassActiveBeforeShutdown = true;
        _store.SaveSettings();

        // Start deferred Pro countdown if first Pro traffic succeeds
        if (_subscription!.State.Status == SubscriptionStatus.PendingActivation)
        {
            if (mode is ConnectionMode.Proxy or ConnectionMode.Smart)
            {
                var probe = await _tunnel!.ProbeActiveHttpAsync();
                if (probe.Success)
                    _subscription.TryStartDeferredCountdown();
            }
            else if (_activeStrategy is { IsPro: true })
            {
                if (await DeepCheckService.CheckQuickConnectivityAsync())
                    _subscription.TryStartDeferredCountdown();
            }
        }
    }

    private static async Task<ProxyServerEntry?> ResolveProxyForConnectAsync()
    {
        string? selId = _store!.Settings.SelectedServerId;
        if (string.IsNullOrWhiteSpace(selId) || string.Equals(selId, "auto", StringComparison.OrdinalIgnoreCase))
        {
            var (best, latency) = await VlessTunnelService.SelectBestServerAsync(_proxies, _failedProxyIds);
            if (best is not null && latency.HasValue)
                Console.WriteLine($"\x1b[38;2;196;181;253m[Авто] Выбран {best.Name} ({latency} мс)\x1b[0m");
            return best;
        }

        return _proxies.FirstOrDefault(p => string.Equals(p.Id, selId, StringComparison.OrdinalIgnoreCase))
            ?? _proxies.FirstOrDefault();
    }

    private static async Task FailoverTunnelAsync()
    {
        if (_cleanedUp || _store!.Settings.Mode == ConnectionMode.Dpi)
            return;

        if (_activeProxy is not null)
            _failedProxyIds.Add(_activeProxy.Id);

        var (next, latency) = await VlessTunnelService.SelectBestServerAsync(_proxies, _failedProxyIds);
        if (next is null)
        {
            _failedProxyIds.Clear();
            (next, latency) = await VlessTunnelService.SelectBestServerAsync(_proxies);
        }

        if (next is null)
            return;

        try
        {
            _activeProxy = next;
            await _tunnel!.StartAsync(next);
            _pac!.StartAndApplyPac(_tunnel.ListenPort, next.Host);
            Console.WriteLine($"\x1b[38;2;167;139;250m[Failover] Переключено на {next.Name}{(latency.HasValue ? $" ({latency} мс)" : "")}\x1b[0m");
        }
        catch { }
    }

    private static async Task RestartServicesAsync(CancellationToken ct)
    {
        if (_cleanedUp || _store is null)
            return;

        var mode = _store.Settings.Mode;
        if (mode is ConnectionMode.Proxy or ConnectionMode.Smart && _activeProxy is not null)
        {
            await _tunnel!.StartAsync(_activeProxy, ct);
            _pac!.StartAndApplyPac(_tunnel.ListenPort, _activeProxy.Host);
        }

        if (mode is ConnectionMode.Dpi or ConnectionMode.Smart && _activeStrategy is not null)
        {
            await _engine!.StartAsync(
                _activeStrategy,
                _store.Settings,
                extraExcludeHost: mode == ConnectionMode.Smart ? _activeProxy?.Host : null,
                ct: ct,
                lightPerfFilter: true);
        }

        TrimWorkingSet();
    }

    private static void TrimWorkingSet()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
        }
        catch { }
    }

    private static bool OnConsoleCtrl(uint ctrlType)
    {
        _reopenGuiOnExit = ctrlType is CTRL_C_EVENT or CTRL_BREAK_EVENT or CTRL_CLOSE_EVENT;
        PerformCleanupAndMaybeLaunchGui(null);
        ExitEvent.Set();
        return true;
    }

    private static void PerformCleanupAndMaybeLaunchGui(Mutex? mutex)
    {
        lock (LifecycleSync)
        {
            if (_cleanedUp)
                return;
            _cleanedUp = true;

            try { _engine?.Stop(); } catch { }
            try { _tunnel?.Stop(); } catch { }
            try { _pac?.StopAndRestorePac(); } catch { }
            try { _tgWsProxy?.Stop(); } catch { }

            if (_store is not null)
            {
                try
                {
                    _store.Settings.WasBypassActiveBeforeShutdown = false;
                    _store.SaveSettings();
                }
                catch { }
            }

            try { mutex?.ReleaseMutex(); } catch { }
            try { mutex?.Dispose(); } catch { }

            if (_reopenGuiOnExit)
            {
                try
                {
                    string? exe = Environment.ProcessPath;
                    if (!string.IsNullOrWhiteSpace(exe))
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = exe,
                            Arguments = "--from-perf",
                            UseShellExecute = false
                        });
                    }
                }
                catch { }
            }
        }
    }

    private static Mutex? AcquireMutexWithHandoverWait()
    {
        var mutex = new Mutex(true, App.MutexName, out bool created);
        if (created)
            return mutex;

        for (int i = 0; i < 15; i++)
        {
            Thread.Sleep(200);
            try
            {
                if (mutex.WaitOne(0))
                    return mutex;
            }
            catch (AbandonedMutexException)
            {
                return mutex;
            }
        }

        mutex.Dispose();
        return null;
    }

    private static void EnableAnsiOutput()
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            IntPtr hOut = GetStdHandle(STD_OUTPUT_HANDLE);
            if (GetConsoleMode(hOut, out uint mode))
                SetConsoleMode(hOut, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
        }
        catch { }
    }

    private static void RenderPurpleBanner(ConnectionMode mode, string strategyName, string proxyName, bool running = false)
    {
        try { Console.Clear(); } catch { }

        const string p1 = "\x1b[38;2;196;181;253m"; // #C4B5FD
        const string p2 = "\x1b[38;2;167;139;250m"; // #A78BFA
        const string p3 = "\x1b[38;2;139;92;246m";  // #8B5CF6
        const string ok = "\x1b[38;2;74;222;128m";  // #4ADE80
        const string dim = "\x1b[38;2;161;161;170m";
        const string rst = "\x1b[0m";

        Console.WriteLine();
        Console.WriteLine($"{p1}               ____                 {rst}");
        Console.WriteLine($"{p1}   ___  _   _ / ___|___  _ __ ___   {rst}");
        Console.WriteLine($"{p2}  / _ \\| | | | |   / _ \\| '__/ _ \\  {rst}");
        Console.WriteLine($"{p2} | (_) | |_| | |__| (_) | | |  __/  {rst}");
        Console.WriteLine($"{p3}  \\___/ \\__,_|\\____\\___/|_|  \\___|  {rst}");
        Console.WriteLine($"{dim}  by ouForge · Performance Mode (No-GUI){rst}");
        Console.WriteLine();
        Console.WriteLine($"  Статус:    {(running ? $"{ok}● Активно (лёгкий WinDivert-фильтр){rst}" : $"{p2}◌ Подключение...{rst}")}");
        Console.WriteLine($"  Режим:     {p1}{mode}{rst}");
        if (mode is ConnectionMode.Dpi or ConnectionMode.Smart)
            Console.WriteLine($"  Профиль:   {p1}{strategyName}{rst}");
        if (mode is ConnectionMode.Proxy or ConnectionMode.Smart)
            Console.WriteLine($"  VLESS:     {p1}{proxyName}{rst}");
        if (_tgWsProxy is { IsRunning: true })
            Console.WriteLine($"  TG Proxy:  {ok}● 127.0.0.1:{_tgWsProxy.Port}{rst}");
        Console.WriteLine();
        Console.WriteLine($"{dim}  Нажмите {p1}[Q]{dim} или закройте окно {p1}[X]{dim}, чтобы остановить обход{rst}");
        Console.WriteLine($"{dim}  и вернуться в интерфейс ouRoute.{rst}");
        Console.WriteLine();
    }
}
