using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using ouRoute.App.Services;
using ouRoute.App.Services.TgWsProxy;

namespace ouRoute.App;

public partial class App : System.Windows.Application
{
    public const string MutexName = @"Global\ouForge_ouRoute_SingleInstance_v1";
    public const string ShowEventName = @"Global\ouForge_ouRoute_ShowWindow_v1";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private CancellationTokenSource? _ipcCts;

    private AppLogger? _logger;
    private SettingsStore? _store;
    private CoreEngineService? _coreEngine;
    private VlessTunnelService? _tunnelService;
    private PacServerService? _pacServer;
    private TgWsProxyService? _tgWsProxy;
    private MainWindow? _mainWindow;
    private bool _isHandingOverToPerf;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool isFirstInstance);
        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        if (!isFirstInstance)
        {
            // Retry briefly if handing over from --perf-host exit
            bool acquired = false;
            if (e.Args.Any(a => string.Equals(a, "--from-perf", StringComparison.OrdinalIgnoreCase)))
            {
                for (int i = 0; i < 15; i++)
                {
                    Thread.Sleep(200);
                    try
                    {
                        acquired = _singleInstanceMutex.WaitOne(0);
                        if (acquired) break;
                    }
                    catch (AbandonedMutexException)
                    {
                        acquired = true;
                        break;
                    }
                }
            }

            if (!acquired)
            {
                try { _showWindowEvent.Set(); } catch { }
                Shutdown(0);
                return;
            }
        }

        _logger = new AppLogger();
        _store = new SettingsStore();
        _store.LoadAll();

        _coreEngine = new CoreEngineService(_logger);
        _tunnelService = new VlessTunnelService(_logger);
        _pacServer = new PacServerService(_logger, _store);
        _tgWsProxy = new TgWsProxyService(_logger);

        // Orphan cleanup after crash or abrupt termination, plus cleanup of temp update installers
        CoreEngineService.KillOrphanCoreProcesses();
        _pacServer.RecoverOrphanedPacOnStartup();
        string? cleanupSetup = GetArgValue(e.Args, "--cleanup-setup");
        _ = Task.Run(async () =>
        {
            await Task.Delay(2500);
            GitHubSyncService.CleanupTempUpdateInstallers(cleanupSetup);
        });

        AppDomain.CurrentDomain.UnhandledException += (_, _) => EmergencyCleanup();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        SystemEvents.SessionEnding += (_, _) => EmergencyCleanup();
        Exit += (_, _) => EmergencyCleanup();

        bool isAutostart = e.Args.Any(a => string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase));

        ThemeService.ApplyTheme(_store.Settings.Theme, null, _store.Settings.Palette);

        _mainWindow = new MainWindow(_logger, _store, _coreEngine, _tunnelService, _pacServer, _tgWsProxy, isAutostart);
        MainWindow = _mainWindow;

        if (isAutostart && _store.Settings.StartMinimizedToTray)
        {
            _mainWindow.PrepareHiddenTrayStart();
        }
        else
        {
            _mainWindow.Show();
        }

        _ipcCts = new CancellationTokenSource();
        _ = ListenShowSignalAsync(_ipcCts.Token);
    }

    private async Task ListenShowSignalAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Run(() =>
                {
                    WaitHandle.WaitAny([_showWindowEvent!, ct.WaitHandle]);
                }, ct);

                if (ct.IsCancellationRequested) break;
                Dispatcher.Invoke(() => _mainWindow?.RestoreFromTrayOrActivate());
            }
            catch
            {
                break;
            }
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.Error($"Необработанная ошибка UI: {e.Exception.Message}");
        EmergencyCleanup();
    }

    public void EmergencyCleanup()
    {
        try { _ipcCts?.Cancel(); } catch { }
        if (!_isHandingOverToPerf)
        {
            try { _coreEngine?.Stop(); } catch { }
            try { _tunnelService?.Stop(); } catch { }
            try { _pacServer?.StopAndRestorePac(); } catch { }
            try { _tgWsProxy?.Stop(); } catch { }
        }
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        _singleInstanceMutex = null;
    }

    public void HandoverToPerfHost()
    {
        _isHandingOverToPerf = true;
        try { _ipcCts?.Cancel(); } catch { }
        try { _ipcCts?.Dispose(); } catch { }
        _ipcCts = null;
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        _singleInstanceMutex = null;

        try { _mainWindow?.Hide(); } catch { }

        string? exe = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exe))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--perf-host",
                UseShellExecute = false
            });
        }

        // Force immediate full exit of the WPF/DirectX GUI process so zero RAM stays pinned in background
        try { _mainWindow?.Close(); } catch { }
        try { Shutdown(0); } catch { }
        Environment.Exit(0);
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
