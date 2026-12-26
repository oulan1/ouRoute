using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using ouRoute.App.Services;
using ouRoute.App.Services.TgWsProxy;
using ouRoute.Shared.Crypto;
using ouRoute.Shared.Models;
using ouRoute.Shared.Services;
using Forms = System.Windows.Forms;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace ouRoute.App;

public partial class MainWindow : Window
{
    private readonly AppLogger _logger;
    private readonly SettingsStore _store;
    private readonly CoreEngineService _engine;
    private readonly VlessTunnelService _tunnelService;
    private readonly PacServerService _pacServer;
    private readonly TgWsProxyService _tgWsProxy;
    private readonly SubscriptionService _subscription;
    private readonly GitHubSyncService _syncService;
    private readonly DeepCheckService _deepCheckService;
    private readonly AnalyticsService _analytics;
    private readonly DpiWatchdogService _watchdog;
    private readonly GlobalHotkeyService _hotkey;
    private readonly DispatcherTimer _tickTimer;
    private readonly bool _startedFromAutostart;
    private readonly HashSet<string> _failedProxyIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _watchdogTriedIds = new(StringComparer.OrdinalIgnoreCase);

    private Forms.NotifyIcon? _trayIcon;
    private Icon? _baseTrayIcon;
    private Icon? _currentTrayIcon;
    private Forms.ToolStripMenuItem? _trayTgProxyItem;
    private int _suggestedFreeTgPort = 1444;
    private bool _suppressHotkeyCombo;
    private List<DpiStrategy> _freeStrategies = [];
    private List<ProxyServerEntry> _proxies = [];
    private ProxyServerEntry? _activeProxy;
    private readonly Dictionary<string, int?> _proxyLatencies = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedStrategyIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedServiceIds = new(StringComparer.OrdinalIgnoreCase);

    private bool _isConnected;
    private bool _isBusyConnecting;
    private bool _isRailExpanded;
    private bool _isClosingConfirmed;
    private int _selectedCustomListTab;
    private int _buySelectedDays = 30;
    private bool _suppressSelectionEvents;
    private CancellationTokenSource? _deepCheckCts;
    private CancellationTokenSource? _recoveryDebounceCts;
    private ReleaseUpdateInfo? _pendingUpdate;
    private string? _checkingStrategyId;

    private enum NavPage { Home = 0, TgProxy = 1, Services = 2, Settings = 3 }
    private NavPage _activePage = NavPage.Home;

    public MainWindow(
        AppLogger logger,
        SettingsStore store,
        CoreEngineService engine,
        VlessTunnelService tunnelService,
        PacServerService pacServer,
        TgWsProxyService tgWsProxy,
        bool startedFromAutostart)
    {
        _logger = logger;
        _store = store;
        _engine = engine;
        _tunnelService = tunnelService;
        _pacServer = pacServer;
        _tgWsProxy = tgWsProxy;
        _startedFromAutostart = startedFromAutostart;

        _subscription = new SubscriptionService(_logger, _store);
        _syncService = new GitHubSyncService(_logger, _store);
        _deepCheckService = new DeepCheckService(_logger, _engine, _store);
        _analytics = new AnalyticsService(_store);
        _watchdog = new DpiWatchdogService(_logger);
        _watchdog.FallbackRequested += () => Dispatcher.BeginInvoke(() => _ = HandleWatchdogFallbackAsync());
        _hotkey = new GlobalHotkeyService();
        _hotkey.Pressed += () => Dispatcher.BeginInvoke(() =>
        {
            if (!_isBusyConnecting)
            {
                if (_isConnected) _ = DisconnectAsync();
                else _ = ConnectAsync();
            }
        });

        InitializeComponent();

        _logger.IsEnabled = _store.Settings.EnableDiagnosticsLog;
        _logger.Updated += () => Dispatcher.BeginInvoke(RefreshDiagnosticsText);
        _engine.ProcessExitedUnexpectedly += msg => Dispatcher.BeginInvoke(() =>
        {
            _logger.Error(msg);
            if (_isConnected)
                _ = DisconnectAsync(unexpected: true);
        });
        _tunnelService.UnexpectedExit += msg => Dispatcher.BeginInvoke(() =>
        {
            _logger.Warn(msg);
            if (_isConnected)
                _ = HandleTunnelFailoverAsync();
        });
        _tgWsProxy.StateChanged += () => Dispatcher.BeginInvoke(UpdateTgProxyUi);

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _tickTimer.Tick += (_, _) => OnAnalyticsTick();
        if (!_store.Settings.PerformanceModeEnabled)
            _tickTimer.Start();

        SourceInitialized += (_, _) =>
        {
            ThemeService.ApplyTheme(_store.Settings.Theme, this, _store.Settings.Palette);
            _hotkey.Attach(this);
            _hotkey.Apply(_store.Settings.GlobalHotkeyEnabled, _store.Settings.GlobalHotkeyGesture);
        };
        Loaded += MainWindow_Loaded;

        InitializeTrayIcon();
        LoadInitialUiState();
    }

    public void PrepareHiddenTrayStart()
    {
        ShowInTaskbar = false;
        WindowState = WindowState.Minimized;
        Hide();
        if (_trayIcon is not null)
            _trayIcon.Visible = true;
    }

    public void RestoreFromTrayOrActivate()
    {
        if (!IsVisible) Show();
        ShowInTaskbar = true;
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void InitializeTrayIcon()
    {
        try
        {
            var resUri = new Uri("pack://application:,,,/Assets/ouRoute.ico", UriKind.Absolute);
            using var stream = System.Windows.Application.GetResourceStream(resUri)?.Stream;
            _baseTrayIcon = stream is not null ? new Icon(stream) : SystemIcons.Shield;

            var menu = new Forms.ContextMenuStrip();
            menu.Opening += (_, _) => RebuildTrayContextMenu(menu);

            _trayIcon = new Forms.NotifyIcon
            {
                Icon = _baseTrayIcon,
                Text = "ouRoute — by ouForge",
                Visible = true,
                ContextMenuStrip = menu
            };
            _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTrayOrActivate);
            UpdateTrayStatusIcon();
        }
        catch { }
    }

    private void RebuildTrayContextMenu(Forms.ContextMenuStrip menu)
    {
        menu.Items.Clear();
        menu.Items.Add("Открыть ouRoute", null, (_, _) => Dispatcher.Invoke(RestoreFromTrayOrActivate));
        menu.Items.Add(new Forms.ToolStripSeparator());

        var modeMenu = new Forms.ToolStripMenuItem($"Режим: {_store.Settings.Mode}");
        foreach (ConnectionMode m in new[] { ConnectionMode.Dpi, ConnectionMode.Proxy, ConnectionMode.Smart })
        {
            bool locked = m != ConnectionMode.Dpi && !_subscription.State.HasProAccess;
            var item = new Forms.ToolStripMenuItem(locked ? $"{m} (Pro)" : m.ToString())
            {
                Checked = _store.Settings.Mode == m,
                Enabled = !locked
            };
            var captured = m;
            item.Click += (_, _) => Dispatcher.Invoke(() =>
            {
                _store.Settings.Mode = captured;
                _store.SaveSettings();
                UpdateModeButtons();
                UpdateHomeModeLayout();
                RebuildStrategiesList();
            });
            modeMenu.DropDownItems.Add(item);
        }
        menu.Items.Add(modeMenu);

        var topProfiles = GetAllAvailableStrategies()
            .Where(s => _store.Settings.DeepCheckResults.ContainsKey(s.Id))
            .OrderBy(s => _store.Settings.DeepCheckResults[s.Id].Errors)
            .ThenBy(s => _store.Settings.DeepCheckResults[s.Id].AverageLatencyMs == 0 ? int.MaxValue : _store.Settings.DeepCheckResults[s.Id].AverageLatencyMs)
            .Take(3)
            .ToList();
        if (topProfiles.Count > 0)
        {
            var topMenu = new Forms.ToolStripMenuItem("Топ профили");
            foreach (var strat in topProfiles)
            {
                var dr = _store.Settings.DeepCheckResults[strat.Id];
                var item = new Forms.ToolStripMenuItem($"{strat.Name} ({dr.Errors} ош.)")
                {
                    Checked = string.Equals(_store.Settings.SelectedStrategyId, strat.Id, StringComparison.OrdinalIgnoreCase)
                };
                var capturedStrat = strat;
                item.Click += (_, _) => Dispatcher.Invoke(async () =>
                {
                    _store.Settings.SelectedStrategyId = capturedStrat.Id;
                    _store.SaveSettings();
                    RebuildStrategiesList();
                    if (_isConnected)
                    {
                        await DisconnectAsync();
                        await ConnectAsync();
                    }
                });
                topMenu.DropDownItems.Add(item);
            }
            menu.Items.Add(topMenu);
        }

        _trayTgProxyItem = new Forms.ToolStripMenuItem(
            _tgWsProxy.IsRunning ? $"TG Proxy: Вкл (:{_tgWsProxy.Port})" : "TG Proxy: Выкл");
        _trayTgProxyItem.Click += (_, _) => Dispatcher.Invoke(() => _ = ToggleTgProxyFromTrayAsync());
        menu.Items.Add(_trayTgProxyItem);

        menu.Items.Add(new Forms.ToolStripSeparator());
        var toggleItem = new Forms.ToolStripMenuItem(_isConnected ? "Остановить обход" : "Подключить обход");
        toggleItem.Click += (_, _) => Dispatcher.Invoke(async () =>
        {
            if (_isConnected) await DisconnectAsync();
            else await ConnectAsync();
        });
        menu.Items.Add(toggleItem);

        menu.Items.Add("Остановить и выйти", null, (_, _) => Dispatcher.Invoke(() =>
        {
            _ = DisconnectAsync();
            _tgWsProxy.Stop();
            _isClosingConfirmed = true;
            Close();
        }));
    }

    private void UpdateTrayStatusIcon()
    {
        if (_trayIcon is null || _baseTrayIcon is null) return;
        try
        {
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.DrawIcon(_baseTrayIcon, new System.Drawing.Rectangle(0, 0, 32, 32));

                System.Drawing.Color dotColor = (_isConnected, _tgWsProxy.IsRunning) switch
                {
                    (true, true) => System.Drawing.Color.FromArgb(0x22, 0xC5, 0x5E),
                    (true, false) => System.Drawing.Color.FromArgb(0x22, 0xC5, 0x5E),
                    (false, true) => System.Drawing.Color.FromArgb(0x38, 0xBD, 0xF8),
                    _ => System.Drawing.Color.FromArgb(0x94, 0xA3, 0xB8)
                };

                using var borderBrush = new SolidBrush(System.Drawing.Color.FromArgb(0x10, 0x10, 0x14));
                using var fillBrush = new SolidBrush(dotColor);
                g.FillEllipse(borderBrush, 18, 18, 13, 13);
                g.FillEllipse(fillBrush, 20, 20, 9, 9);

                if (_isConnected && _tgWsProxy.IsRunning)
                {
                    using var tgBrush = new SolidBrush(System.Drawing.Color.FromArgb(0x38, 0xBD, 0xF8));
                    g.FillEllipse(borderBrush, 0, 18, 12, 12);
                    g.FillEllipse(tgBrush, 2, 20, 8, 8);
                }
            }

            IntPtr hIcon = bmp.GetHicon();
            var nextIcon = (Icon)System.Drawing.Icon.FromHandle(hIcon).Clone();
            DestroyIcon(hIcon);

            var old = _currentTrayIcon;
            _currentTrayIcon = nextIcon;
            _trayIcon.Icon = nextIcon;
            old?.Dispose();

            string stateText = (_isConnected, _tgWsProxy.IsRunning) switch
            {
                (true, true) => $"ouRoute — {_store.Settings.Mode} + TG Proxy",
                (true, false) => $"ouRoute — {_store.Settings.Mode} активен",
                (false, true) => $"ouRoute — TG Proxy (:{_tgWsProxy.Port})",
                _ => "ouRoute — отключён"
            };
            _trayIcon.Text = stateText.Length > 63 ? stateText[..63] : stateText;
        }
        catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private void LoadInitialUiState()
    {
        _freeStrategies = _syncService.LoadFreeStrategies();
        _subscription.RefreshClockAndExpiration();
        _proxies = _subscription.DecryptedProxies.ToList();

        RidValueText.Text = _subscription.CurrentRid;
        GameFilterSwitch.IsChecked = _store.Settings.GameFilterEnabled;
        ProxyAllSwitch.IsChecked = _store.Settings.ProxyAllBrowserTraffic;
        StartMinimizedSwitch.IsChecked = _store.Settings.StartMinimizedToTray;
        ShowMascotSwitch.IsChecked = _store.Settings.ShowMascot;
        DpiWatchdogSwitch.IsChecked = _store.Settings.DpiWatchdogEnabled;
        GlobalHotkeySwitch.IsChecked = _store.Settings.GlobalHotkeyEnabled;
        _suppressHotkeyCombo = true;
        HotkeyPresetCombo.ItemsSource = GlobalHotkeyService.Presets;
        HotkeyPresetCombo.SelectedItem = GlobalHotkeyService.Presets.Contains(_store.Settings.GlobalHotkeyGesture)
            ? _store.Settings.GlobalHotkeyGesture
            : GlobalHotkeyService.Presets[0];
        _suppressHotkeyCombo = false;
        ShowTrafficSwitch.IsChecked = _store.Settings.ShowTrafficAnalytics;
        PerformanceModeSwitch.IsChecked = _store.Settings.PerformanceModeEnabled;
        EnableLogSwitch.IsChecked = _store.Settings.EnableDiagnosticsLog;
        AutostartSwitch.IsChecked = TaskSchedulerService.IsAutostartEnabled();

        string ensuredSecret = TgWsProxyService.EnsureOrCreateSecret(_store.Settings.TgWsProxySecret);
        if (!string.Equals(ensuredSecret, _store.Settings.TgWsProxySecret, StringComparison.Ordinal))
        {
            _store.Settings.TgWsProxySecret = ensuredSecret;
            _store.SaveSettings();
        }
        if (_store.Settings.TgWsProxyPort is < 1 or > 65535)
        {
            _store.Settings.TgWsProxyPort = 1443;
            _store.SaveSettings();
        }
        TgProxyPortBox.Text = _store.Settings.TgWsProxyPort.ToString();
        TgProxyCompatSwitch.IsChecked = _store.Settings.TgWsProxyCompatMode;
        UpdateTgProxyUi();

        UpdateOptionalPanelsVisibility();
        UpdateModeButtons();
        UpdateIpSetButtons();
        UpdateThemeButtons();
        UpdatePaletteSwatches();
        UpdateSortStrategiesButton();
        UpdateSubscriptionUi();
        LoadCustomListTab(0);
        RebuildStrategiesList();
        RebuildHomeProxiesList();
        RebuildServicesView();
        UpdateHomeModeLayout();
        RefreshListsFooter();
        RefreshAnalyticsUi();
        SelectNavPage(NavPage.Home);
        UpdateBuyPricePreview();

        MascotOverlayControl.Configure(
            enabled: _store.Settings.ShowMascot,
            isPro: _subscription.State.HasProAccess,
            savedX: _store.Settings.MascotX,
            savedY: _store.Settings.MascotY,
            savePosition: (x, y) =>
            {
                _store.Settings.MascotX = x;
                _store.Settings.MascotY = y;
                _store.SaveSettings();
            },
            cmdReliable: MascotReliableConnectAsync,
            cmdAllInOne: MascotAllInOneAsync,
            cmdDeepCheck: MascotDeepCheckAsync,
            cmdRestartCore: MascotRestartCoreAsync,
            cmdCheckAccess: MascotCheckAccessAsync);
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _ = Task.Run(async () =>
        {
            await SyncAllFromGitHubAsync(silent: true);
            await CheckReleaseUpdatesAsync();
        });

        if (_store.Settings.TgWsProxyEnabled && !_tgWsProxy.IsRunning)
            await SetTgProxyRunningAsync(true);

        if (_startedFromAutostart && _store.Settings.WasBypassActiveBeforeShutdown)
        {
            _logger.Info("Автозапуск: восстановление последнего активного подключения...");
            await ConnectAsync();
        }
    }

    #region Connection Lifecycle

    private async void HeroConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusyConnecting) return;

        if (_isConnected)
            await DisconnectAsync();
        else
            await ConnectAsync();
    }

    private async Task ConnectAsync()
    {
        var mode = _store.Settings.Mode;
        if (mode is ConnectionMode.Proxy or ConnectionMode.Smart && !_subscription.State.HasProAccess)
        {
            OpenBuyPro_Click(this, new RoutedEventArgs());
            return;
        }

        var strategy = GetSelectedStrategy();
        if (mode is ConnectionMode.Dpi or ConnectionMode.Smart && strategy is null)
        {
            System.Windows.MessageBox.Show("Выберите стратегию обхода.", "ouRoute", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (strategy is not null && strategy.IsPro && !_subscription.State.HasProAccess)
        {
            OpenBuyPro_Click(this, new RoutedEventArgs());
            return;
        }

        if (_store.Settings.PerformanceModeEnabled)
        {
            _isClosingConfirmed = true;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            _recoveryDebounceCts?.Cancel();
            MascotOverlayControl.StopAllTimersAndAnimations();
            _tgWsProxy.Stop();
            _store.SaveSettings();
            _tickTimer.Stop();
            _watchdog.Stop();
            _hotkey.Dispose();
            _trayIcon?.Dispose();
            ((App)System.Windows.Application.Current).HandoverToPerfHost();
            return;
        }

        ProxyServerEntry? selectedProxy = null;
        if (mode is ConnectionMode.Proxy or ConnectionMode.Smart)
        {
            _failedProxyIds.Clear();
            UpdateHeroVisualState("Подключение...", "Подбор VLESS-сервера", active: false, busy: true);
            selectedProxy = await ResolveProxyForConnectAsync();
            if (selectedProxy is null)
            {
                UpdateHeroVisualState("Отключено", "Готов к запуску обхода", active: false, busy: false);
                System.Windows.MessageBox.Show("Список VLESS-серверов пуст. Нажмите «Обновить» на главной.", "ouRoute", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        _isBusyConnecting = true;
        UpdateHeroVisualState("Подключение...", "Запуск сервисов обхода", active: false, busy: true);

        try
        {
            _activeProxy = selectedProxy;
            if (mode is ConnectionMode.Proxy or ConnectionMode.Smart)
            {
                await _tunnelService.StartAsync(selectedProxy!);
                _pacServer.StartAndApplyPac(_tunnelService.ListenPort, selectedProxy!.Host);
            }

            if (mode is ConnectionMode.Dpi or ConnectionMode.Smart)
            {
                await _engine.StartAsync(strategy!, _store.Settings, selectedProxy?.Host);
            }

            _isConnected = true;
            _store.Settings.WasBypassActiveBeforeShutdown = true;
            _store.SaveSettings();

            _analytics.BeginSession();
            string subLabel = mode switch
            {
                ConnectionMode.Dpi => strategy!.Name,
                ConnectionMode.Proxy => $"{selectedProxy!.Name} ({selectedProxy.PrimaryProtocolLabel})",
                ConnectionMode.Smart => $"{strategy!.Name} + {selectedProxy!.Name}",
                _ => "Активно"
            };
            UpdateHeroVisualState("Активно", subLabel, active: true, busy: false);
            UpdateTrayStatusIcon();
            if (_store.Settings.DpiWatchdogEnabled && !_store.Settings.PerformanceModeEnabled && _store.Settings.Mode is ConnectionMode.Dpi or ConnectionMode.Smart)
                _watchdog.Start();
            TriggerMascotRemotePress(activating: true);
            if (_subscription.State.HasProAccess)
                MascotOverlayControl.TriggerRoyalCelebrate();

            bool needsProxyProbe = mode is ConnectionMode.Proxy or ConnectionMode.Smart;
            bool needsDeferredStart = _subscription.State.Status == SubscriptionStatus.PendingActivation &&
                (needsProxyProbe || strategy?.IsPro == true);

            if (needsProxyProbe || needsDeferredStart)
            {
                _ = Task.Run(async () =>
                {
                    int? proxyPort = needsProxyProbe ? _tunnelService.ListenPort : null;
                    bool confirmed = await _deepCheckService.ConfirmLiveHttpTrafficAsync(proxyPort, CancellationToken.None);
                    if (needsProxyProbe)
                    {
                        if (confirmed)
                            _logger.Info("Проверка VLESS-туннеля: внешний трафик проходит успешно.");
                        else
                            _logger.Warn("Проверка VLESS-туннеля: нет ответа от тестового сайта через туннель.");
                    }
                    if (confirmed && needsDeferredStart && _subscription.TryStartDeferredCountdown())
                        Dispatcher.Invoke(UpdateSubscriptionUi);
                });
            }
        }
        catch (Exception ex)
        {
            _logger.Error($"Ошибка запуска: {ex.Message}");
            _engine.Stop();
            _pacServer.StopAndRestorePac();
            _tunnelService.Stop();
            _activeProxy = null;
            _isConnected = false;
            UpdateHeroVisualState("Ошибка", ex.Message, active: false, busy: false);
        }
        finally
        {
            _isBusyConnecting = false;
        }
    }

    private Task DisconnectAsync(bool unexpected = false)
    {
        _engine.Stop();
        _watchdog.Stop();
        _pacServer.StopAndRestorePac();
        _tunnelService.Stop();
        _activeProxy = null;
        _analytics.EndSession();

        _isConnected = false;
        UpdateTrayStatusIcon();
        if (!unexpected)
        {
            _store.Settings.WasBypassActiveBeforeShutdown = false;
            _store.SaveSettings();
        }

        UpdateHeroVisualState("Отключено", unexpected ? "Соединение прервано" : "Готов к запуску обхода", active: false, busy: false);
        if (!unexpected)
            TriggerMascotRemotePress(activating: false);
        SessionTimerText.Text = "00:00";
        RefreshAnalyticsUi();
        return Task.CompletedTask;
    }

    private void UpdateHeroVisualState(string title, string sub, bool active, bool busy)
    {
        ConnectionStatusText.Text = title;
        ConnectionSubText.Text = sub;

        if (HeroConnectButton.Template.FindName("Track", HeroConnectButton) is Border track &&
            HeroConnectButton.Template.FindName("Thumb", HeroConnectButton) is Border thumb &&
            HeroConnectButton.Template.FindName("TrackHint", HeroConnectButton) is TextBlock hint &&
            HeroConnectButton.Template.FindName("HeroThumbX", HeroConnectButton) is TranslateTransform trans &&
            HeroConnectButton.Template.FindName("HeroThumbScale", HeroConnectButton) is ScaleTransform thumbScale &&
            HeroConnectButton.Template.FindName("PowerGlyph", HeroConnectButton) is System.Windows.Shapes.Path glyph)
        {
            double travel = Math.Max(0, HeroConnectButton.ActualWidth - 58);
            if (travel < 40) travel = 266;

            var duration = SystemParameters.ClientAreaAnimation ? TimeSpan.FromMilliseconds(260) : TimeSpan.Zero;
            var anim = new DoubleAnimation(active ? travel : 0, duration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            trans.BeginAnimation(TranslateTransform.XProperty, anim);

            if (busy && SystemParameters.ClientAreaAnimation)
            {
                var pulse = new DoubleAnimation(0.92, 1.06, TimeSpan.FromMilliseconds(550))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                thumbScale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
                thumbScale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
            }
            else
            {
                thumbScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                thumbScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                thumbScale.ScaleX = 1.0;
                thumbScale.ScaleY = 1.0;
            }

            if (active)
            {
                track.Background = (Brush)FindResource("MdPrimaryContainerBrush");
                track.BorderBrush = (Brush)FindResource("MdPrimaryBrush");
                thumb.Background = (Brush)FindResource("MdPrimaryBrush");
                glyph.Stroke = (Brush)FindResource("MdOnPrimaryBrush");
                hint.Text = "Нажмите, чтобы отключить";
                hint.Margin = new Thickness(12, 0, 52, 0);
            }
            else if (busy)
            {
                track.Background = (Brush)FindResource("MdSurfaceHighBrush");
                hint.Text = "Подключение...";
            }
            else
            {
                track.Background = (Brush)FindResource("MdSurfaceHighBrush");
                track.BorderBrush = (Brush)FindResource("MdOutlineVariantBrush");
                thumb.Background = (Brush)FindResource("MdOnSurfaceBrush");
                glyph.Stroke = (Brush)FindResource("MdSurfaceSolidBrush");
                hint.Text = "Нажмите, чтобы подключить";
                hint.Margin = new Thickness(52, 0, 12, 0);
            }
        }
    }

    #endregion

    #region Strategies, Modes & Home Proxy Picker

    private IReadOnlyList<DpiStrategy> GetAllAvailableStrategies()
    {
        if (_subscription.State.HasProAccess && _subscription.DecryptedProStrategies.Count > 0)
        {
            if (_store.Settings.Mode == ConnectionMode.Smart)
                return _subscription.DecryptedProStrategies.Concat(_freeStrategies).ToList();
            return _freeStrategies.Concat(_subscription.DecryptedProStrategies).ToList();
        }
        return _freeStrategies;
    }

    private DpiStrategy? GetSelectedStrategy()
    {
        var all = GetAllAvailableStrategies();
        return all.FirstOrDefault(s => string.Equals(s.Id, _store.Settings.SelectedStrategyId, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault();
    }

    private void UpdateHomeModeLayout()
    {
        var mode = _store.Settings.Mode;
        bool showProxy = mode is ConnectionMode.Proxy or ConnectionMode.Smart;
        bool showStrategies = mode is ConnectionMode.Dpi or ConnectionMode.Smart;

        HomeProxyCard.Visibility = showProxy ? Visibility.Visible : Visibility.Collapsed;
        HomeStrategiesCard.Visibility = showStrategies ? Visibility.Visible : Visibility.Collapsed;
        StrategiesHeaderLabel.Text = mode == ConnectionMode.Smart ? "Профиль обхода (Smart)" : "Профиль обхода";
    }

    private void SortStrategiesButton_Click(object sender, RoutedEventArgs e)
    {
        _store.Settings.SortStrategiesByBest = !_store.Settings.SortStrategiesByBest;
        _store.SaveSettings();
        UpdateSortStrategiesButton();
        RebuildStrategiesList();
    }

    private void UpdateSortStrategiesButton()
    {
        bool sorted = _store.Settings.SortStrategiesByBest;
        SortStrategiesBtn.ToolTip = sorted ? "Сортировка: от лучших к худшим" : "Сортировка: по умолчанию";
        SortStrategiesIcon.Data = Geometry.Parse(sorted
            ? "M4,14 H10 M4,10 H13 M4,6 H16 M15,8 L15,15 M13,13 L15,15 L17,13"
            : "M4,6 H16 M6,10 H14 M8,14 H12");
        SortStrategiesBtn.Background = sorted
            ? (Brush)FindResource("MdPrimaryContainerBrush")
            : Brushes.Transparent;
        SortStrategiesBtn.Foreground = sorted
            ? (Brush)FindResource("MdOnPrimaryContainerBrush")
            : (Brush)FindResource("MdOnSurfaceVariantBrush");
    }

    private void RebuildStrategiesList()
    {
        string prevSelectedId = _store.Settings.SelectedStrategyId;
        _suppressSelectionEvents = true;
        StrategiesListBox.Items.Clear();

        var orderedFree = StrategySorter.Sort(_freeStrategies, _store.Settings.DeepCheckResults, _store.Settings.SortStrategiesByBest);
        var orderedPro = _subscription.State.HasProAccess
            ? StrategySorter.Sort(_subscription.DecryptedProStrategies.ToList(), _store.Settings.DeepCheckResults, _store.Settings.SortStrategiesByBest)
            : [];

        if (_store.Settings.SortStrategiesByBest)
        {
            var combined = orderedFree.Concat(orderedPro).ToList();
            foreach (var strat in StrategySorter.Sort(combined, _store.Settings.DeepCheckResults, true))
                StrategiesListBox.Items.Add(CreateStrategyItem(strat));
        }
        else if (_store.Settings.Mode == ConnectionMode.Smart && _subscription.State.HasProAccess)
        {
            foreach (var p in orderedPro)
                StrategiesListBox.Items.Add(CreateStrategyItem(p));
            foreach (var s in orderedFree)
                StrategiesListBox.Items.Add(CreateStrategyItem(s));
        }
        else
        {
            foreach (var s in orderedFree)
                StrategiesListBox.Items.Add(CreateStrategyItem(s));
            foreach (var p in orderedPro)
                StrategiesListBox.Items.Add(CreateStrategyItem(p));
        }

        if (!_subscription.State.HasProAccess)
        {
            var lockedItem = new ListBoxItem { Tag = "LOCKED_PRO", Cursor = System.Windows.Input.Cursors.Hand };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = "Эксклюзивные Pro-стратегии",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("MdOnSurfaceVariantBrush")
            });
            stack.Children.Add(new TextBlock
            {
                Text = "Нажмите, чтобы открыть доступ к Pro",
                FontSize = 11,
                Foreground = (Brush)FindResource("MdMutedBrush")
            });
            grid.Children.Add(stack);

            var badge = new Border
            {
                Background = (Brush)FindResource("MdPrimaryContainerBrush"),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 2, 7, 2),
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.Child = new TextBlock
            {
                Text = "PRO",
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource("MdOnPrimaryContainerBrush")
            };
            Grid.SetColumn(badge, 1);
            grid.Children.Add(badge);

            lockedItem.Content = grid;
            StrategiesListBox.Items.Add(lockedItem);
        }

        foreach (ListBoxItem item in StrategiesListBox.Items)
        {
            if (item.Tag is DpiStrategy strat && string.Equals(strat.Id, prevSelectedId, StringComparison.OrdinalIgnoreCase))
            {
                StrategiesListBox.SelectedItem = item;
                break;
            }
        }
        if (StrategiesListBox.SelectedItem is null && StrategiesListBox.Items.Count > 0)
            StrategiesListBox.SelectedIndex = 0;

        _suppressSelectionEvents = false;
    }

    private ListBoxItem CreateStrategyItem(DpiStrategy strat)
    {
        var item = new ListBoxItem { Tag = strat, Cursor = System.Windows.Input.Cursors.Hand };
        bool isExpanded = _expandedStrategyIds.Contains(strat.Id);

        var outer = new StackPanel();

        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _store.Settings.DeepCheckResults.TryGetValue(strat.Id, out var checkRes);
        var (dotFill, dotStroke, checkSummary) = GetDeepCheckVisual(checkRes);

        var dot = new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = dotFill,
            Stroke = dotStroke,
            StrokeThickness = 1,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(dot, 0);
        topRow.Children.Add(dot);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = strat.Name,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = (Brush)FindResource("MdOnSurfaceBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (checkRes is not null)
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = checkRes.Errors == 0 ? "0 ошибок (всё работает)" : $"{checkRes.Errors} ош. из {checkRes.TotalChecks}",
                FontSize = 11,
                Foreground = (Brush)FindResource("MdOnSurfaceVariantBrush")
            });
        }
        Grid.SetColumn(titleStack, 1);
        topRow.Children.Add(titleStack);

        if (strat.IsPro)
        {
            var proBadge = new Border
            {
                Background = (Brush)FindResource("MdPrimaryContainerBrush"),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(6, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            proBadge.Child = new TextBlock
            {
                Text = "PRO",
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource("MdOnPrimaryContainerBrush")
            };
            Grid.SetColumn(proBadge, 2);
            topRow.Children.Add(proBadge);
        }

        if (string.Equals(_checkingStrategyId, strat.Id, StringComparison.OrdinalIgnoreCase))
        {
            var pulseDot = new Ellipse
            {
                Width = 9,
                Height = 9,
                Fill = new SolidColorBrush(Color.FromRgb(0x9E, 0x9E, 0xB0)),
                Margin = new Thickness(6, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var blink = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(420))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            pulseDot.BeginAnimation(OpacityProperty, blink);
            Grid.SetColumn(pulseDot, 3);
            topRow.Children.Add(pulseDot);
        }

        // Expand/collapse chevron button (no white tooltip!)
        var chevronBtn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("MdIconButton"),
            Width = 26,
            Height = 26,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var chevronPath = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M5,8 L10,13 L15,8"),
            Stroke = (Brush)FindResource("MdOnSurfaceVariantBrush"),
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 20,
            Height = 20,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(isExpanded ? 180 : 0)
        };
        chevronBtn.Content = chevronPath;
        Grid.SetColumn(chevronBtn, 4);
        topRow.Children.Add(chevronBtn);

        outer.Children.Add(topRow);

        var detailsPanel = new Border
        {
            Margin = new Thickness(20, 8, 4, 2),
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(8),
            Background = (Brush)FindResource("MdSurfaceLowBrush"),
            BorderBrush = (Brush)FindResource("MdOutlineVariantBrush"),
            BorderThickness = new Thickness(1),
            Visibility = isExpanded ? Visibility.Visible : Visibility.Collapsed
        };
        var detailsStack = new StackPanel();
        detailsStack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(strat.Description) ? "Профиль обхода DPI" : strat.Description,
            FontSize = 11.5,
            Foreground = (Brush)FindResource("MdOnSurfaceVariantBrush"),
            TextWrapping = TextWrapping.Wrap
        });
        detailsStack.Children.Add(new TextBlock
        {
            Text = $"Статус проверки: {checkSummary}",
            FontSize = 11,
            Foreground = (Brush)FindResource("MdMutedBrush"),
            Margin = new Thickness(0, 4, 0, 0)
        });
        detailsPanel.Child = detailsStack;
        outer.Children.Add(detailsPanel);

        chevronBtn.Click += (_, args) =>
        {
            args.Handled = true;
            bool nowExpanded;
            if (_expandedStrategyIds.Contains(strat.Id))
            {
                _expandedStrategyIds.Remove(strat.Id);
                nowExpanded = false;
            }
            else
            {
                _expandedStrategyIds.Add(strat.Id);
                nowExpanded = true;
            }

            detailsPanel.Visibility = nowExpanded ? Visibility.Visible : Visibility.Collapsed;
            if (chevronPath.RenderTransform is RotateTransform rt && SystemParameters.ClientAreaAnimation)
            {
                rt.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(nowExpanded ? 180 : 0, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            }
            else if (chevronPath.RenderTransform is RotateTransform rt2)
            {
                rt2.Angle = nowExpanded ? 180 : 0;
            }
        };

        item.Content = outer;
        return item;
    }

    private (Brush Fill, Brush Stroke, string Summary) GetDeepCheckVisual(DeepCheckResult? res)
    {
        if (res is null)
            return ((Brush)FindResource("MdMutedBrush"), Brushes.Transparent, "ещё не запускалась");

        string msSuffix = res.AverageLatencyMs > 0 ? $" · {res.AverageLatencyMs} мс" : string.Empty;
        return res.Severity switch
        {
            DeepCheckSeverity.Green => (new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)), Brushes.Transparent, $"0 ошибок из {res.TotalChecks}{msSuffix}"),
            DeepCheckSeverity.Yellow => (new SolidColorBrush(Color.FromRgb(0xEA, 0xB3, 0x08)), Brushes.Transparent, $"{res.Errors} ош. из {res.TotalChecks}{msSuffix}"),
            DeepCheckSeverity.Orange => (new SolidColorBrush(Color.FromRgb(0xF9, 0x73, 0x16)), Brushes.Transparent, $"{res.Errors} ош. из {res.TotalChecks}{msSuffix}"),
            DeepCheckSeverity.Red => (new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)), Brushes.Transparent, $"{res.Errors} ош. из {res.TotalChecks}{msSuffix}"),
            DeepCheckSeverity.Black => (new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x11)), (Brush)FindResource("MdBlackDotStrokeBrush"), $"{res.Errors} ош. из {res.TotalChecks}{msSuffix}"),
            _ => ((Brush)FindResource("MdMutedBrush"), Brushes.Transparent, "не проверено")
        };
    }

    private async void StrategiesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        if (StrategiesListBox.SelectedItem is not ListBoxItem item) return;

        if (item.Tag is string tag && tag == "LOCKED_PRO")
        {
            RebuildStrategiesList();
            OpenBuyPro_Click(this, new RoutedEventArgs());
            return;
        }

        if (item.Tag is DpiStrategy strat)
        {
            _store.Settings.SelectedStrategyId = strat.Id;
            _store.SaveSettings();
            if (_isConnected && _store.Settings.Mode is ConnectionMode.Dpi or ConnectionMode.Smart)
            {
                await DisconnectAsync();
                await ConnectAsync();
            }
        }
    }

    private async void ModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string raw) return;
        var next = Enum.Parse<ConnectionMode>(raw);

        if (next is ConnectionMode.Proxy or ConnectionMode.Smart && !_subscription.State.HasProAccess)
        {
            OpenBuyPro_Click(this, new RoutedEventArgs());
            return;
        }

        _store.Settings.Mode = next;
        _store.SaveSettings();
        UpdateModeButtons();
        UpdateHomeModeLayout();
        RebuildStrategiesList();
        RebuildHomeProxiesList();
        ApplyWindowAdaptiveLayout();

        if (_isConnected)
        {
            await DisconnectAsync();
            await ConnectAsync();
        }
    }

    private void UpdateModeButtons()
    {
        bool hasPro = _subscription.State.HasProAccess;
        ModeProxyLock.Visibility = hasPro ? Visibility.Collapsed : Visibility.Visible;
        ModeSmartLock.Visibility = hasPro ? Visibility.Collapsed : Visibility.Visible;

        StyleSegmentedButton(ModeDpiBtn, _store.Settings.Mode == ConnectionMode.Dpi);
        StyleSegmentedButton(ModeProxyBtn, _store.Settings.Mode == ConnectionMode.Proxy);
        StyleSegmentedButton(ModeSmartBtn, _store.Settings.Mode == ConnectionMode.Smart);
    }

    private ProxyServerEntry? GetOrFallbackProxyServer()
    {
        if (_proxies.Count == 0) return null;

        if (string.IsNullOrWhiteSpace(_store.Settings.SelectedServerId) ||
            string.Equals(_store.Settings.SelectedServerId, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return _activeProxy ?? _proxies[0];
        }

        var selected = _proxies.FirstOrDefault(p => string.Equals(p.Id, _store.Settings.SelectedServerId, StringComparison.OrdinalIgnoreCase));
        if (selected is not null) return selected;

        var fallback = _proxies[0];
        _logger.Warn($"Прежний сервер удалён; выполнено автопереключение на {fallback.Name}.");

        _store.Settings.SelectedServerId = fallback.Id;
        _store.SaveSettings();
        return fallback;
    }

    private async Task<ProxyServerEntry?> ResolveProxyForConnectAsync()
    {
        if (_proxies.Count == 0) return null;

        if (string.IsNullOrWhiteSpace(_store.Settings.SelectedServerId) ||
            string.Equals(_store.Settings.SelectedServerId, "auto", StringComparison.OrdinalIgnoreCase))
        {
            var (best, latency) = await VlessTunnelService.SelectBestServerAsync(_proxies, _failedProxyIds);
            if (best is not null && latency.HasValue)
            {
                _proxyLatencies[best.Id] = latency.Value;
                _logger.Info($"Автовыбор VLESS: {best.Name} ({latency.Value} мс).");
                RebuildHomeProxiesList();
            }
            return best;
        }

        return GetOrFallbackProxyServer();
    }

    private async Task HandleTunnelFailoverAsync()
    {
        if (!_isConnected || _isBusyConnecting || _store.Settings.Mode == ConnectionMode.Dpi)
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
        {
            await DisconnectAsync(unexpected: true);
            return;
        }

        try
        {
            _activeProxy = next;
            if (latency.HasValue) _proxyLatencies[next.Id] = latency.Value;
            await _tunnelService.StartAsync(next);
            _pacServer.StartAndApplyPac(_tunnelService.ListenPort, next.Host);

            var strategy = GetSelectedStrategy();
            string subLabel = _store.Settings.Mode == ConnectionMode.Smart && strategy is not null
                ? $"{strategy.Name} + {next.Name}"
                : $"{next.Name} ({next.PrimaryProtocolLabel})";
            UpdateHeroVisualState("Активно", subLabel, active: true, busy: false);
            UpdateTrayStatusIcon();
            if (_store.Settings.DpiWatchdogEnabled && !_store.Settings.PerformanceModeEnabled && _store.Settings.Mode is ConnectionMode.Dpi or ConnectionMode.Smart)
                _watchdog.Start();
            TriggerMascotRemotePress(activating: true);
            if (_subscription.State.HasProAccess)
                MascotOverlayControl.TriggerRoyalCelebrate();
            _logger.Info($"Failover: автопереключение VLESS на {next.Name}{(latency.HasValue ? $" ({latency} мс)" : "")}.");
        }
        catch (Exception ex)
        {
            _logger.Error($"Failover VLESS не удался: {ex.Message}");
            await DisconnectAsync(unexpected: true);
        }
    }

    private void RebuildHomeProxiesList()
    {
        bool hasPro = _subscription.State.HasProAccess;
        RefreshPingBtn.IsEnabled = hasPro;
        if (!hasPro) return;

        bool isAutoSelected = string.IsNullOrWhiteSpace(_store.Settings.SelectedServerId) ||
            string.Equals(_store.Settings.SelectedServerId, "auto", StringComparison.OrdinalIgnoreCase);

        if (!isAutoSelected && !_proxies.Any(p => string.Equals(p.Id, _store.Settings.SelectedServerId, StringComparison.OrdinalIgnoreCase)) && _proxies.Count > 0)
        {
            _logger.Warn("Прежний сервер удалён; выполнено переключение на Авто (лучший пинг).");
            _store.Settings.SelectedServerId = "auto";
            _store.SaveSettings();
            isAutoSelected = true;
        }

        _suppressSelectionEvents = true;
        HomeProxiesListBox.Items.Clear();

        // Always prepend "⚡ Авто (лучший пинг)"
        var autoItem = new ListBoxItem { Tag = "auto", Cursor = System.Windows.Input.Cursors.Hand };
        var autoGrid = new Grid();
        autoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        autoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var autoLeft = new StackPanel();
        autoLeft.Children.Add(new TextBlock
        {
            Text = "⚡ Авто (лучший пинг)",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("MdOnSurfaceBrush")
        });
        autoLeft.Children.Add(new TextBlock
        {
            Text = "Выбор самого быстрого сервера и failover при сбое",
            FontSize = 11,
            Foreground = (Brush)FindResource("MdOnSurfaceVariantBrush"),
            Margin = new Thickness(0, 1, 0, 0)
        });
        autoGrid.Children.Add(autoLeft);
        var autoBadge = new Border
        {
            Background = (Brush)FindResource("MdPrimaryContainerBrush"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center
        };
        autoBadge.Child = new TextBlock
        {
            Text = "AUTO",
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)FindResource("MdOnPrimaryContainerBrush")
        };
        Grid.SetColumn(autoBadge, 1);
        autoGrid.Children.Add(autoBadge);
        autoItem.Content = autoGrid;
        HomeProxiesListBox.Items.Add(autoItem);
        if (isAutoSelected)
            HomeProxiesListBox.SelectedItem = autoItem;

        foreach (var srv in _proxies)
        {
            var item = new ListBoxItem { Tag = srv, Cursor = System.Windows.Input.Cursors.Hand };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // Never expose host/IP/port in UI! Only country name + protocol label
            var left = new StackPanel();
            left.Children.Add(new TextBlock
            {
                Text = srv.Name,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("MdOnSurfaceBrush")
            });
            left.Children.Add(new TextBlock
            {
                Text = $"Протокол: {srv.PrimaryProtocolLabel}",
                FontSize = 11,
                Foreground = (Brush)FindResource("MdOnSurfaceVariantBrush"),
                Margin = new Thickness(0, 1, 0, 0)
            });
            grid.Children.Add(left);

            _proxyLatencies.TryGetValue(srv.Id, out int? ms);
            var pingText = new TextBlock
            {
                Text = ms.HasValue ? $"{ms.Value} мс" : "—",
                FontSize = 12,
                FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"),
                Foreground = ms.HasValue ? (Brush)FindResource("MdSuccessBrush") : (Brush)FindResource("MdMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(pingText, 1);
            grid.Children.Add(pingText);

            item.Content = grid;
            HomeProxiesListBox.Items.Add(item);

            if (!isAutoSelected && string.Equals(_store.Settings.SelectedServerId, srv.Id, StringComparison.OrdinalIgnoreCase))
                HomeProxiesListBox.SelectedItem = item;
        }

        _suppressSelectionEvents = false;
    }

    private async void HomeProxiesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        if (HomeProxiesListBox.SelectedItem is not ListBoxItem item) return;

        if (item.Tag is string sTag && sTag == "auto")
        {
            _store.Settings.SelectedServerId = "auto";
        }
        else if (item.Tag is ProxyServerEntry srv)
        {
            _store.Settings.SelectedServerId = srv.Id;
        }
        else
        {
            return;
        }

        _store.SaveSettings();

        if (_isConnected && _store.Settings.Mode is ConnectionMode.Proxy or ConnectionMode.Smart)
        {
            await DisconnectAsync();
            await ConnectAsync();
        }
    }

    private async void RefreshPingButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshPingBtn.IsEnabled = false;
        RefreshPingBtn.Content = "...";
        try
        {
            var tasks = _proxies.Select(async s =>
            {
                int? ms = await VlessTunnelService.MeasureLatencyMsAsync(s);
                _proxyLatencies[s.Id] = ms;
            });
            await Task.WhenAll(tasks);
            RebuildHomeProxiesList();
        }
        finally
        {
            RefreshPingBtn.IsEnabled = _subscription.State.HasProAccess;
            RefreshPingBtn.Content = "Пинг";
        }
    }

    #endregion

    #region Services Tab (Bypassed Services + User Links)

    private sealed record ServiceGroupDef(string Id, string Title, string ModeBadge, string IconPathData, Func<string, bool> Matcher, bool IsFilled = true);

    private static readonly ServiceGroupDef[] KnownServiceGroups =
    [
        new("youtube", "YouTube", "DPI", "M23.498 6.186a3.016 3.016 0 0 0-2.122-2.136C19.505 3.545 12 3.545 12 3.545s-7.505 0-9.377.505A3.017 3.017 0 0 0 .502 6.186C0 8.07 0 12 0 12s0 3.93.502 5.814a3.016 3.016 0 0 0 2.122 2.136c1.871.505 9.376.505 9.376.505s7.505 0 9.377-.505a3.015 3.015 0 0 0 2.122-2.136C24 15.93 24 12 24 12s0-3.93-.502-5.814zM9.545 15.568V8.432L15.818 12l-6.273 3.568z",
            d => d.Contains("youtube") || d.Contains("youtu.be") || d.Contains("ytimg") || d.Contains("googlevideo") || d.Contains("ggpht") || d.Contains("google.ru") || d.Contains("gstatic")),
        new("discord", "Discord", "DPI", "M20.317 4.3698a19.7913 19.7913 0 00-4.8851-1.5152.0741.0741 0 00-.0785.0371c-.211.3753-.4447.8648-.6083 1.2495-1.8447-.2762-3.68-.2762-5.4868 0-.1636-.3933-.4058-.8742-.6177-1.2495a.077.077 0 00-.0785-.037 19.7363 19.7363 0 00-4.8852 1.515.0699.0699 0 00-.0321.0277C.5334 9.0458-.319 13.5799.0992 18.0578a.0824.0824 0 00.0312.0561c2.0528 1.5076 4.0413 2.4228 5.9929 3.0294a.0777.0777 0 00.0842-.0276c.4616-.6304.8731-1.2952 1.226-1.9942a.076.076 0 00-.0416-.1057c-.6528-.2476-1.2743-.5495-1.8722-.8923a.077.077 0 01-.0076-.1277c.1258-.0943.2517-.1923.3718-.2914a.0743.0743 0 01.0776-.0105c3.9278 1.7933 8.18 1.7933 12.0614 0a.0739.0739 0 01.0785.0095c.1202.099.246.1981.3728.2924a.077.077 0 01-.0066.1276 12.2986 12.2986 0 01-1.873.8914.0766.0766 0 00-.0407.1067c.3604.698.7719 1.3628 1.225 1.9932a.076.076 0 00.0842.0286c1.961-.6067 3.9495-1.5219 6.0023-3.0294a.077.077 0 00.0313-.0552c.5004-5.177-.8382-9.6739-3.5485-13.6604a.061.061 0 00-.0312-.0286zM8.02 15.3312c-1.1825 0-2.1569-1.0857-2.1569-2.419 0-1.3332.9555-2.4189 2.157-2.4189 1.2108 0 2.1757 1.0952 2.1568 2.419 0 1.3332-.9555 2.4189-2.1569 2.4189zm7.9748 0c-1.1825 0-2.1569-1.0857-2.1569-2.419 0-1.3332.9554-2.4189 2.1569-2.4189 1.2108 0 2.1757 1.0952 2.1568 2.419 0 1.3332-.946 2.4189-2.1568 2.4189Z",
            d => d.Contains("discord") || d == "dis.gd" || d.Contains("betterttv") || d.Contains("frankerfacez") || d.Contains("ffzap") || d.Contains("7tv")),
        new("x", "X (Twitter)", "DPI", "M14.234 10.162 22.977 0h-2.072l-7.591 8.824L7.251 0H.258l9.168 13.343L.258 24H2.33l8.016-9.318L16.749 24h6.993zm-2.837 3.299-.929-1.329L3.076 1.56h3.182l5.965 8.532.929 1.329 7.754 11.09h-3.182z",
            d => d == "x.com" || d.EndsWith(".x.com") || d.Contains("twitter") || d.Contains("twimg") || d == "t.co" || d.Contains("tweetdeck") || d.Contains("pscp.tv")),
        new("soundcloud", "SoundCloud", "DPI", "M23.999 14.165c-.052 1.796-1.612 3.169-3.4 3.169h-8.18a.68.68 0 0 1-.675-.683V7.862a.747.747 0 0 1 .452-.724s.75-.513 2.333-.513a5.364 5.364 0 0 1 2.763.755 5.433 5.433 0 0 1 2.57 3.54c.282-.08.574-.121.868-.12.884 0 1.73.358 2.347.992s.948 1.49.922 2.373ZM10.721 8.421c.247 2.98.427 5.697 0 8.672a.264.264 0 0 1-.53 0c-.395-2.946-.22-5.718 0-8.672a.264.264 0 0 1 .53 0ZM9.072 9.448c.285 2.659.37 4.986-.006 7.655a.277.277 0 0 1-.55 0c-.331-2.63-.256-5.02 0-7.655a.277.277 0 0 1 .556 0Zm-1.663-.257c.27 2.726.39 5.171 0 7.904a.266.266 0 0 1-.532 0c-.38-2.69-.257-5.21 0-7.904a.266.266 0 0 1 .532 0Zm-1.647.77a26.108 26.108 0 0 1-.008 7.147.272.272 0 0 1-.542 0 27.955 27.955 0 0 1 0-7.147.275.275 0 0 1 .55 0Zm-1.67 1.769c.421 1.865.228 3.5-.029 5.388a.257.257 0 0 1-.514 0c-.21-1.858-.398-3.549 0-5.389a.272.272 0 0 1 .543 0Zm-1.655-.273c.388 1.897.26 3.508-.01 5.412-.026.28-.514.283-.54 0-.244-1.878-.347-3.54-.01-5.412a.283.283 0 0 1 .56 0Zm-1.668.911c.4 1.268.257 2.292-.026 3.572a.257.257 0 0 1-.514 0c-.241-1.262-.354-2.312-.023-3.572a.283.283 0 0 1 .563 0Z",
            d => d.Contains("soundcloud") || d.Contains("sndcdn")),
        new("cloudflare", "Cloudflare / ECH", "DPI", "M16.5088 16.8447c.1475-.5068.0908-.9707-.1553-1.3154-.2246-.3164-.6045-.499-1.0615-.5205l-8.6592-.1123a.1559.1559 0 0 1-.1333-.0713c-.0283-.042-.0351-.0986-.021-.1553.0278-.084.1123-.1484.2036-.1562l8.7359-.1123c1.0351-.0489 2.1601-.8868 2.5537-1.9136l.499-1.3013c.0215-.0561.0293-.1128.0147-.168-.5625-2.5463-2.835-4.4453-5.5499-4.4453-2.5039 0-4.6284 1.6177-5.3876 3.8614-.4927-.3658-1.1187-.5625-1.794-.499-1.2026.119-2.1665 1.083-2.2861 2.2856-.0283.31-.0069.6128.0635.894C1.5683 13.171 0 14.7754 0 16.752c0 .1748.0142.3515.0352.5273.0141.083.0844.1475.1689.1475h15.9814c.0909 0 .1758-.0645.2032-.1553l.12-.4268zm2.7568-5.5634c-.0771 0-.1611 0-.2383.0112-.0566 0-.1054.0415-.127.0976l-.3378 1.1744c-.1475.5068-.0918.9707.1543 1.3164.2256.3164.6055.498 1.0625.5195l1.8437.1133c.0557 0 .1055.0263.1329.0703.0283.043.0351.1074.0214.1562-.0283.084-.1132.1485-.204.1553l-1.921.1123c-1.041.0488-2.1582.8867-2.5527 1.914l-.1406.3585c-.0283.0713.0215.1416.0986.1416h6.5977c.0771 0 .1474-.0489.169-.126.1122-.4082.1757-.837.1757-1.2803 0-2.6025-2.125-4.727-4.7344-4.727",
            d => d.Contains("cloudflare") || d.Contains("encryptedsni")),
        new("openai", "OpenAI / ChatGPT", "Proxy", "M9.205 8.658v-2.26c0-.19.072-.333.238-.428l4.543-2.616c.619-.357 1.356-.523 2.117-.523 2.854 0 4.662 2.212 4.662 4.566 0 .167 0 .357-.024.547l-4.71-2.759a.797.797 0 00-.856 0l-5.97 3.473zm10.609 8.8V12.06c0-.333-.143-.57-.429-.737l-5.97-3.473 1.95-1.118a.433.433 0 01.476 0l4.543 2.617c1.309.76 2.189 2.378 2.189 3.948 0 1.808-1.07 3.473-2.76 4.163zM7.802 12.703l-1.95-1.142c-.167-.095-.239-.238-.239-.428V5.899c0-2.545 1.95-4.472 4.591-4.472 1 0 1.927.333 2.712.928L8.23 5.067c-.285.166-.428.404-.428.737v6.898zM12 15.128l-2.795-1.57v-3.33L12 8.658l2.795 1.57v3.33L12 15.128zm1.796 7.23c-1 0-1.927-.332-2.712-.927l4.686-2.712c.285-.166.428-.404.428-.737v-6.898l1.974 1.142c.167.095.238.238.238.428v5.233c0 2.545-1.974 4.472-4.614 4.472zm-5.637-5.303l-4.544-2.617c-1.308-.761-2.188-2.378-2.188-3.948A4.482 4.482 0 014.21 6.327v5.423c0 .333.143.571.428.738l5.947 3.449-1.95 1.118a.432.432 0 01-.476 0zm-.262 3.9c-2.688 0-4.662-2.021-4.662-4.519 0-.19.024-.38.047-.57l4.686 2.71c.286.167.571.167.856 0l5.97-3.448v2.26c0 .19-.07.333-.237.428l-4.543 2.616c-.619.357-1.356.523-2.117.523zm5.899 2.83a5.947 5.947 0 005.827-4.756C22.287 18.339 24 15.84 24 13.296c0-1.665-.713-3.282-1.998-4.448.119-.5.19-.999.19-1.498 0-3.401-2.759-5.947-5.946-5.947-.642 0-1.26.095-1.88.31A5.962 5.962 0 0010.205 0a5.947 5.947 0 00-5.827 4.757C1.713 5.447 0 7.945 0 10.49c0 1.666.713 3.283 1.998 4.448-.119.5-.19 1-.19 1.499 0 3.401 2.759 5.946 5.946 5.946.642 0 1.26-.095 1.88-.309a5.96 5.96 0 004.162 1.713z",
            d => d.Contains("openai") || d.Contains("chatgpt") || d.Contains("oaistatic") || d.Contains("oaiusercontent")),
        new("claude", "Claude / Anthropic", "Proxy", "m4.7144 15.9555 4.7174-2.6471.079-.2307-.079-.1275h-.2307l-.7893-.0486-2.6956-.0729-2.3375-.0971-2.2646-.1214-.5707-.1215-.5343-.7042.0546-.3522.4797-.3218.686.0608 1.5179.1032 2.2767.1578 1.6514.0972 2.4468.255h.3886l.0546-.1579-.1336-.0971-.1032-.0972L6.973 9.8356l-2.55-1.6879-1.3356-.9714-.7225-.4918-.3643-.4614-.1578-1.0078.6557-.7225.8803.0607.2246.0607.8925.686 1.9064 1.4754 2.4893 1.8336.3643.3035.1457-.1032.0182-.0728-.164-.2733-1.3539-2.4467-1.445-2.4893-.6435-1.032-.17-.6194c-.0607-.255-.1032-.4674-.1032-.7285L6.287.1335 6.6997 0l.9957.1336.419.3642.6192 1.4147 1.0018 2.2282 1.5543 3.0296.4553.8985.2429.8318.091.255h.1579v-.1457l.1275-1.706.2368-2.0947.2307-2.6957.0789-.7589.3764-.9107.7468-.4918.5828.2793.4797.686-.0668.4433-.2853 1.8517-.5586 2.9021-.3643 1.9429h.2125l.2429-.2429.9835-1.3053 1.6514-2.0643.7286-.8196.85-.9046.5464-.4311h1.0321l.759 1.1293-.34 1.1657-1.0625 1.3478-.8804 1.1414-1.2628 1.7-.7893 1.36.0729.1093.1882-.0183 2.8535-.607 1.5421-.2794 1.8396-.3157.8318.3886.091.3946-.3278.8075-1.967.4857-2.3072.4614-3.4364.8136-.0425.0304.0486.0607 1.5482.1457.6618.0364h1.621l3.0175.2247.7892.522.4736.6376-.079.4857-1.2142.6193-1.6393-.3886-3.825-.9107-1.3113-.3279h-.1822v.1093l1.0929 1.0686 2.0035 1.8092 2.5075 2.3314.1275.5768-.3218.4554-.34-.0486-2.2039-1.6575-.85-.7468-1.9246-1.621h-.1275v.17l.4432.6496 2.3436 3.5214.1214 1.0807-.17.3521-.6071.2125-.6679-.1214-1.3721-1.9246L14.38 17.959l-1.1414-1.9428-.1397.079-.674 7.2552-.3156.3703-.7286.2793-.6071-.4614-.3218-.7468.3218-1.4753.3886-1.9246.3157-1.53.2853-1.9004.17-.6314-.0121-.0425-.1397.0182-1.4328 1.9672-2.1796 2.9446-1.7243 1.8456-.4128.164-.7164-.3704.0667-.6618.4008-.5889 2.386-3.0357 1.4389-1.882.929-1.0868-.0062-.1579h-.0546l-6.3385 4.1164-1.1293.1457-.4857-.4554.0608-.7467.2307-.2429 1.9064-1.3114Z",
            d => d.Contains("claude") || d.Contains("anthropic")),
        new("spotify", "Spotify", "Proxy", "M12 0C5.4 0 0 5.4 0 12s5.4 12 12 12 12-5.4 12-12S18.66 0 12 0zm5.521 17.34c-.24.359-.66.48-1.021.24-2.82-1.74-6.36-2.101-10.561-1.141-.418.122-.779-.179-.899-.539-.12-.421.18-.78.54-.9 4.56-1.021 8.52-.6 11.64 1.32.42.18.479.659.301 1.02zm1.44-3.3c-.301.42-.841.6-1.262.3-3.239-1.98-8.159-2.58-11.939-1.38-.479.12-1.02-.12-1.14-.6-.12-.48.12-1.021.6-1.141C9.6 9.9 15 10.561 18.72 12.84c.361.181.54.78.241 1.2zm.12-3.36C15.24 8.4 8.82 8.16 5.16 9.301c-.6.179-1.2-.181-1.38-.721-.18-.601.18-1.2.72-1.381 4.26-1.26 11.28-1.02 15.721 1.621.539.3.719 1.02.419 1.56-.299.421-1.02.599-1.559.3z",
            d => d.Contains("spotify") || d.Contains("scdn.co")),
        new("instagram", "Instagram / Meta", "Proxy", "M7.0301.084c-1.2768.0602-2.1487.264-2.911.5634-.7888.3075-1.4575.72-2.1228 1.3877-.6652.6677-1.075 1.3368-1.3802 2.127-.2954.7638-.4956 1.6365-.552 2.914-.0564 1.2775-.0689 1.6882-.0626 4.947.0062 3.2586.0206 3.6671.0825 4.9473.061 1.2765.264 2.1482.5635 2.9107.308.7889.72 1.4573 1.388 2.1228.6679.6655 1.3365 1.0743 2.1285 1.38.7632.295 1.6361.4961 2.9134.552 1.2773.056 1.6884.069 4.9462.0627 3.2578-.0062 3.668-.0207 4.9478-.0814 1.28-.0607 2.147-.2652 2.9098-.5633.7889-.3086 1.4578-.72 2.1228-1.3881.665-.6682 1.0745-1.3378 1.3795-2.1284.2957-.7632.4966-1.636.552-2.9124.056-1.2809.0692-1.6898.063-4.948-.0063-3.2583-.021-3.6668-.0817-4.9465-.0607-1.2797-.264-2.1487-.5633-2.9117-.3084-.7889-.72-1.4568-1.3876-2.1228C21.2982 1.33 20.628.9208 19.8378.6165 19.074.321 18.2017.1197 16.9244.0645 15.6471.0093 15.236-.005 11.977.0014 8.718.0076 8.31.0215 7.0301.0839m.1402 21.6932c-1.17-.0509-1.8053-.2453-2.2287-.408-.5606-.216-.96-.4771-1.3819-.895-.422-.4178-.6811-.8186-.9-1.378-.1644-.4234-.3624-1.058-.4171-2.228-.0595-1.2645-.072-1.6442-.079-4.848-.007-3.2037.0053-3.583.0607-4.848.05-1.169.2456-1.805.408-2.2282.216-.5613.4762-.96.895-1.3816.4188-.4217.8184-.6814 1.3783-.9003.423-.1651 1.0575-.3614 2.227-.4171 1.2655-.06 1.6447-.072 4.848-.079 3.2033-.007 3.5835.005 4.8495.0608 1.169.0508 1.8053.2445 2.228.408.5608.216.96.4754 1.3816.895.4217.4194.6816.8176.9005 1.3787.1653.4217.3617 1.056.4169 2.2263.0602 1.2655.0739 1.645.0796 4.848.0058 3.203-.0055 3.5834-.061 4.848-.051 1.17-.245 1.8055-.408 2.2294-.216.5604-.4763.96-.8954 1.3814-.419.4215-.8181.6811-1.3783.9-.4224.1649-1.0577.3617-2.2262.4174-1.2656.0595-1.6448.072-4.8493.079-3.2045.007-3.5825-.006-4.848-.0608M16.953 5.5864A1.44 1.44 0 1 0 18.39 4.144a1.44 1.44 0 0 0-1.437 1.4424M5.8385 12.012c.0067 3.4032 2.7706 6.1557 6.173 6.1493 3.4026-.0065 6.157-2.7701 6.1506-6.1733-.0065-3.4032-2.771-6.1565-6.174-6.1498-3.403.0067-6.156 2.771-6.1496 6.1738M8 12.0077a4 4 0 1 1 4.008 3.9921A3.9996 3.9996 0 0 1 8 12.0077",
            d => d.Contains("instagram") || d.Contains("threads") || d.Contains("fbcdn") || d.Contains("facebook") || d == "fb.com" || d.Contains("fbsbx") || d == "ig.me" || d.Contains("messenger") || d.Contains("meta.com") || d.Contains("meta.ai")),
        new("ai_media", "Notion, AI и Медиа", "Proxy", "M4.459 4.208c.746.606 1.026.56 2.428.466l13.215-.793c.28 0 .047-.28-.046-.326L17.86 1.968c-.42-.326-.981-.7-2.055-.607L3.01 2.295c-.466.046-.56.28-.374.466zm.793 3.08v13.904c0 .747.373 1.027 1.214.98l14.523-.84c.841-.046.935-.56.935-1.167V6.354c0-.606-.233-.933-.748-.887l-15.177.887c-.56.047-.747.327-.747.933zm14.337.745c.093.42 0 .84-.42.888l-.7.14v10.264c-.608.327-1.168.514-1.635.514-.748 0-.935-.234-1.495-.933l-4.577-7.186v6.952L12.21 19s0 .84-1.168.84l-3.222.186c-.093-.186 0-.653.327-.746l.84-.233V9.854L7.822 9.76c-.094-.42.14-1.026.793-1.073l3.456-.233 4.764 7.279v-6.44l-1.215-.139c-.093-.514.28-.887.747-.933zM1.936 1.035l13.31-.98c1.634-.14 2.055-.047 3.082.7l4.249 2.986c.7.513.934.653.934 1.213v16.378c0 1.026-.373 1.634-1.68 1.726l-15.458.934c-.98.047-1.448-.093-1.962-.747l-3.129-4.06c-.56-.747-.793-1.306-.793-1.96V2.667c0-.839.374-1.54 1.447-1.632z",
            d => d.Contains("notion") || d.Contains("canva") || d.Contains("figma") || d.Contains("gemini") || d.Contains("aistudio") || d.Contains("labs.google") || d.Contains("notebooklm") || d.Contains("midjourney") || d.Contains("perplexity") || d.Contains("cursor") || d.Contains("windsurf") || d.Contains("netflix") || d.Contains("reddit"))
    ];

    private void RebuildServicesView()
    {
        ServicesCardsPanel.Children.Clear();

        var dpiBase = ReadCleanDomainList(SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedListGeneralPath, "list-general.txt"))
            .Concat(ReadCleanDomainList(SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedListGooglePath, "list-google.txt")))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var proxyBase = ReadCleanDomainList(SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedProxyDomainsPath, "proxy-domains.txt"));
        var userDpi = File.Exists(AppPaths.CustomDpiDomainsPath) ? ReadCleanDomainList(File.ReadAllText(AppPaths.CustomDpiDomainsPath, Encoding.UTF8)) : [];
        var userProxy = File.Exists(AppPaths.CustomProxyDomainsPath) ? ReadCleanDomainList(File.ReadAllText(AppPaths.CustomProxyDomainsPath, Encoding.UTF8)) : [];

        // User-added custom lists first so user sees their additions immediately
        ServicesCardsPanel.Children.Add(BuildServiceAccordionCard(
            id: "user-dpi",
            title: "Пользовательские ссылки (DPI / list-general)",
            badge: "DPI · Свои",
            iconData: "M10,3 V17 M3,10 H17",
            domains: userDpi,
            removablePath: AppPaths.CustomDpiDomainsPath,
            isFilled: false));

        ServicesCardsPanel.Children.Add(BuildServiceAccordionCard(
            id: "user-proxy",
            title: "Пользовательские ссылки (Proxy)",
            badge: "Proxy · Свои",
            iconData: "M10,2 A8,8 0 1,0 10,18 A8,8 0 1,0 10,2 M6,10 H14 M10,6 V14",
            domains: userProxy,
            removablePath: AppPaths.CustomProxyDomainsPath,
            isFilled: false));

        var allBase = dpiBase.Concat(proxyBase).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in KnownServiceGroups)
        {
            var groupDomains = allBase.Where(d => group.Matcher(d.ToLowerInvariant())).ToList();
            if (groupDomains.Count == 0) continue;
            foreach (var d in groupDomains) matched.Add(d);

            ServicesCardsPanel.Children.Add(BuildServiceAccordionCard(
                id: group.Id,
                title: group.Title,
                badge: group.ModeBadge,
                iconData: group.IconPathData,
                domains: groupDomains,
                removablePath: null,
                isFilled: group.IsFilled));
        }

        var otherDomains = allBase.Where(d => !matched.Contains(d)).ToList();
        if (otherDomains.Count > 0)
        {
            ServicesCardsPanel.Children.Add(BuildServiceAccordionCard(
                id: "other-services",
                title: "Прочие сервисы",
                badge: "DPI / Proxy",
                iconData: "M4,6 H16 M4,10 H16 M4,14 H16",
                domains: otherDomains,
                removablePath: null,
                isFilled: false));
        }
    }

    private Border BuildServiceAccordionCard(
        string id,
        string title,
        string badge,
        string iconData,
        List<string> domains,
        string? removablePath,
        bool isFilled = true)
    {
        bool isExpanded = _expandedServiceIds.Contains(id);
        var card = new Border
        {
            Style = (Style)FindResource("MdCard"),
            Padding = new Thickness(14, 11, 14, 11),
            Margin = new Thickness(0, 0, 0, 8)
        };

        var root = new StackPanel();

        var header = new Grid { Cursor = System.Windows.Input.Cursors.Hand, Background = Brushes.Transparent };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBox = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(9),
            Background = (Brush)FindResource("MdPrimaryContainerBrush"),
            Margin = new Thickness(0, 0, 10, 0)
        };
        var iconBrush = (Brush)FindResource("MdOnPrimaryContainerBrush");
        var iconPath = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(iconData),
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform
        };
        if (isFilled)
        {
            iconPath.Fill = iconBrush;
        }
        else
        {
            iconPath.Stroke = iconBrush;
            iconPath.StrokeThickness = 1.6;
            iconPath.StrokeStartLineCap = PenLineCap.Round;
            iconPath.StrokeEndLineCap = PenLineCap.Round;
            iconPath.StrokeLineJoin = PenLineJoin.Round;
        }
        iconBox.Child = iconPath;
        Grid.SetColumn(iconBox, 0);
        header.Children.Add(iconBox);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold });
        titleStack.Children.Add(new TextBlock
        {
            Text = domains.Count == 0 ? "Нет добавленных ссылок" : $"{domains.Count} ссылок",
            FontSize = 11,
            Foreground = (Brush)FindResource("MdMutedBrush")
        });
        Grid.SetColumn(titleStack, 1);
        header.Children.Add(titleStack);

        var modePill = new Border
        {
            Background = (Brush)FindResource("MdSurfaceHighBrush"),
            BorderBrush = (Brush)FindResource("MdOutlineVariantBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(6, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        modePill.Child = new TextBlock { Text = badge, FontSize = 10.5, Foreground = (Brush)FindResource("MdOnSurfaceVariantBrush") };
        Grid.SetColumn(modePill, 2);
        header.Children.Add(modePill);

        var chevron = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M5,8 L10,13 L15,8"),
            Stroke = (Brush)FindResource("MdOnSurfaceVariantBrush"),
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = 20,
            Height = 20,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(isExpanded ? 180 : 0)
        };
        Grid.SetColumn(chevron, 3);
        header.Children.Add(chevron);

        root.Children.Add(header);

        var linksWrap = new Border
        {
            Margin = new Thickness(0, 10, 0, 0),
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(10),
            Background = (Brush)FindResource("MdSurfaceLowBrush"),
            BorderBrush = (Brush)FindResource("MdOutlineVariantBrush"),
            BorderThickness = new Thickness(1),
            Visibility = isExpanded ? Visibility.Visible : Visibility.Collapsed
        };

        var linksStack = new StackPanel();
        if (domains.Count == 0)
        {
            linksStack.Children.Add(new TextBlock
            {
                Text = "Добавьте свой домен через форму выше.",
                FontSize = 11.5,
                Foreground = (Brush)FindResource("MdMutedBrush")
            });
        }
        else
        {
            foreach (string dom in domains)
            {
                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                row.Children.Add(new TextBlock
                {
                    Text = dom,
                    FontSize = 11.5,
                    FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"),
                    Foreground = (Brush)FindResource("MdOnSurfaceVariantBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                });

                if (removablePath is not null)
                {
                    var delBtn = new System.Windows.Controls.Button
                    {
                        Style = (Style)FindResource("MdIconButton"),
                        Width = 22,
                        Height = 22,
                        Content = new System.Windows.Shapes.Path
                        {
                            Data = Geometry.Parse("M5,5 L13,13 M13,5 L5,13"),
                            Stroke = (Brush)FindResource("MdMutedBrush"),
                            StrokeThickness = 1.4,
                            Width = 14,
                            Height = 14
                        }
                    };
                    string capturedDom = dom;
                    delBtn.Click += (_, _) =>
                    {
                        RemoveDomainFromCustomFile(removablePath, capturedDom);
                        RebuildServicesView();
                        LoadCustomListTab(_selectedCustomListTab);
                    };
                    Grid.SetColumn(delBtn, 1);
                    row.Children.Add(delBtn);
                }

                linksStack.Children.Add(row);
            }
        }

        linksWrap.Child = linksStack;
        root.Children.Add(linksWrap);

        header.MouseLeftButtonUp += (_, _) =>
        {
            bool nowExpanded;
            if (_expandedServiceIds.Contains(id))
            {
                _expandedServiceIds.Remove(id);
                nowExpanded = false;
            }
            else
            {
                _expandedServiceIds.Add(id);
                nowExpanded = true;
            }
            linksWrap.Visibility = nowExpanded ? Visibility.Visible : Visibility.Collapsed;
            if (chevron.RenderTransform is RotateTransform rt && SystemParameters.ClientAreaAnimation)
            {
                rt.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(nowExpanded ? 180 : 0, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            }
            else if (chevron.RenderTransform is RotateTransform rt2)
            {
                rt2.Angle = nowExpanded ? 180 : 0;
            }
        };

        card.Child = root;
        return card;
    }

    private void AddServiceDomainButton_Click(object sender, RoutedEventArgs e)
    {
        string raw = AddServiceDomainBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        string cleaned = ExtractCleanHost(raw);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            System.Windows.MessageBox.Show("Введите корректный домен или URL (например: example.com).", "ouRoute", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool toProxy = AddToProxyRadio.IsChecked == true;
        string targetPath = toProxy ? AppPaths.CustomProxyDomainsPath : AppPaths.CustomDpiDomainsPath;
        var existing = File.Exists(targetPath)
            ? ReadCleanDomainList(File.ReadAllText(targetPath, Encoding.UTF8))
            : [];

        if (!existing.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
        {
            File.AppendAllText(targetPath, Environment.NewLine + cleaned, new UTF8Encoding(false));
            _expandedServiceIds.Add(toProxy ? "user-proxy" : "user-dpi");
        }

        AddServiceDomainBox.Text = string.Empty;
        RebuildServicesView();
        LoadCustomListTab(_selectedCustomListTab);

        if (_isConnected && toProxy && _store.Settings.Mode is ConnectionMode.Proxy or ConnectionMode.Smart)
        {
            var srv = GetOrFallbackProxyServer();
            _pacServer.UpdatePacScript(_tunnelService.ListenPort, srv?.Host);
        }
    }

    private static string ExtractCleanHost(string input)
    {
        string s = input.Trim();
        if (!s.Contains("://", StringComparison.Ordinal))
            s = "https://" + s;

        if (Uri.TryCreate(s, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            return uri.Host.Trim().TrimStart('.').ToLowerInvariant();

        return input.Trim().TrimStart('.').ToLowerInvariant();
    }

    private static void RemoveDomainFromCustomFile(string path, string domain)
    {
        if (!File.Exists(path)) return;
        var lines = File.ReadAllLines(path, Encoding.UTF8)
            .Where(l => !string.Equals(l.Trim(), domain, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        File.WriteAllLines(path, lines, new UTF8Encoding(false));
    }

    private static List<string> ReadCleanDomainList(string raw)
    {
        var list = new List<string>();
        foreach (string lineRaw in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = lineRaw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
            if (string.Equals(line, "domain.example.abc", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(line);
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    #endregion

    #region Deep Check & Auto-Select

    private async void AutoSelectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_deepCheckCts is not null)
        {
            _deepCheckCts.Cancel();
            return;
        }

        if (_isConnected) await DisconnectAsync();

        _deepCheckCts = new CancellationTokenSource();
        AutoSelectBtn.Content = "Стоп";
        UpdateHeroVisualState("Автоподбор...", "Поиск рабочего профиля", active: false, busy: true);

        try
        {
            var progress = new Progress<DeepCheckProgress>(p =>
            {
                _checkingStrategyId = p.CurrentProfileId;
                RebuildStrategiesList();
                UpdateHeroVisualState("Автоподбор...", $"{p.CompletedProfiles + 1}/{p.TotalProfiles}: {p.CurrentProfileName}", false, true);
            });

            var best = await _deepCheckService.RunQuickAutoSelectAsync(GetAllAvailableStrategies(), progress, _deepCheckCts.Token);
            _checkingStrategyId = null;
            if (best is not null)
            {
                _store.Settings.SelectedStrategyId = best.Id;
                _store.SaveSettings();
                RebuildStrategiesList();
                await ConnectAsync();
            }
            else
            {
                RebuildStrategiesList();
                UpdateHeroVisualState("Отключено", "Рабочий профиль не найден", false, false);
            }
        }
        catch (OperationCanceledException)
        {
            _checkingStrategyId = null;
            RebuildStrategiesList();
            UpdateHeroVisualState("Отключено", "Автоподбор отменён", false, false);
        }
        finally
        {
            _checkingStrategyId = null;
            _deepCheckCts?.Dispose();
            _deepCheckCts = null;
            AutoSelectBtn.Content = "Автоподбор";
        }
    }

    private async void RunDeepCheckButton_Click(object sender, RoutedEventArgs e)
    {
        if (_deepCheckCts is not null)
        {
            _deepCheckCts.Cancel();
            return;
        }

        if (_isConnected) await DisconnectAsync();

        _deepCheckCts = new CancellationTokenSource();
        DeepCheckActionBtn.Content = "Отмена";
        DeepCheckProgressBar.Visibility = Visibility.Visible;
        DeepCheckProgressBar.Value = 0;

        try
        {
            var strats = GetAllAvailableStrategies();
            var progress = new Progress<DeepCheckProgress>(p =>
            {
                double pct = p.TotalProfiles > 0 ? (double)p.CompletedProfiles / p.TotalProfiles * 100.0 : 0;
                DeepCheckProgressBar.Value = pct;
                DeepCheckStatusText.Text = $"{p.CompletedProfiles}/{p.TotalProfiles}: {p.CurrentProfileName}";
                _checkingStrategyId = p.LatestResult is null ? p.CurrentProfileId : null;
                RebuildStrategiesList();
            });

            await _deepCheckService.RunDeepCheckAsync(strats, progress, _deepCheckCts.Token);
            _checkingStrategyId = null;
            DeepCheckStatusText.Text = $"Проверка завершена ({strats.Count} профилей)";
            RebuildStrategiesList();
            NotifyIfTspuChanged(strats);
        }
        catch (OperationCanceledException)
        {
            _checkingStrategyId = null;
            RebuildStrategiesList();
            DeepCheckStatusText.Text = "Проверка отменена";
        }
        finally
        {
            _checkingStrategyId = null;
            _deepCheckCts?.Dispose();
            _deepCheckCts = null;
            DeepCheckActionBtn.Content = "Запустить";
            DeepCheckProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    #endregion

    #region Sync & App Auto-Update

    private async void SyncListsButton_Click(object sender, RoutedEventArgs e)
    {
        SyncListsBtn.IsEnabled = false;
        SyncListsBtn.Content = "...";
        await SyncAllFromGitHubAsync(silent: false);
        SyncListsBtn.IsEnabled = true;
        SyncListsBtn.Content = "Обновить";
    }

    private async Task SyncAllFromGitHubAsync(bool silent)
    {
        int prevFree = _freeStrategies.Count;
        int prevPro = _subscription.DecryptedProStrategies.Count;
        int prevServers = _proxies.Count;

        var (_, netUtc) = await _syncService.SyncAllAsync();
        Dispatcher.Invoke(() =>
        {
            _freeStrategies = _syncService.LoadFreeStrategies();
            _subscription.RefreshClockAndExpiration(netUtc);
            _proxies = _subscription.DecryptedProxies.ToList();

            GetOrFallbackProxyServer();
            RebuildStrategiesList();
            RebuildHomeProxiesList();
            RebuildServicesView();
            UpdateSubscriptionUi();
            UpdateModeButtons();
            UpdateHomeModeLayout();
            RefreshListsFooter();

            if (silent && prevFree > 0)
            {
                int newFree = _freeStrategies.Count - prevFree;
                int newPro = _subscription.DecryptedProStrategies.Count - prevPro;
                int newSrv = _proxies.Count - prevServers;
                if (newFree > 0 || newPro > 0 || newSrv > 0)
                {
                    var parts = new List<string>();
                    if (newFree > 0) parts.Add($"профилей: +{newFree}");
                    if (newPro > 0) parts.Add($"Pro-профилей: +{newPro}");
                    if (newSrv > 0) parts.Add($"VLESS-серверов: +{newSrv}");
                    MascotOverlayControl.NotifyMessage(
                        $"Приехало обновление с GitHub ({string.Join(", ", parts)})! Загляни в список профилей.",
                        [MascotKnowledgeBase.GetById("strategies")!, MascotKnowledgeBase.GetById("deep_check")!]);
                }
            }
        });
        if (!silent)
            _logger.Info("Списки и конфигурации обновлены вручную.");
    }

    private void RefreshListsFooter()
    {
        var (dCount, iCount) = CoreEngineService.CountSyncedEntries();
        if (_store.Settings.CachedDomainCount > 0) dCount = _store.Settings.CachedDomainCount;
        if (_store.Settings.CachedIpCount > 0) iCount = _store.Settings.CachedIpCount;

        ListsSyncDateText.Text = _store.Settings.LastListsSyncUtc.HasValue
            ? $"Списки: {_store.Settings.LastListsSyncUtc.Value.LocalDateTime:dd.MM.yyyy HH:mm}"
            : "Списки: встроенные (офлайн)";
        ListsCountsText.Text = $"{dCount} доменов · {iCount} IP/подсетей";
    }

    private async Task CheckReleaseUpdatesAsync()
    {
        string currentVer = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.1";
        var update = await _syncService.CheckForUpdateAsync(currentVer);
        if (update is null) return;

        Dispatcher.Invoke(() =>
        {
            _pendingUpdate = update;
            UpdateBannerButton.Visibility = Visibility.Visible;
            if (UpdateBannerButton.Template.FindName("UpdateBannerText", UpdateBannerButton) is TextBlock tb)
                tb.Text = $"Нажмите для обновления ({update.TagVersion})";
            _logger.Info($"Доступна новая версия ouRoute {update.TagVersion}.");
        });
    }

    private async void UpdateBannerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null) return;
        UpdateBannerButton.IsEnabled = false;
        if (UpdateBannerButton.Template.FindName("UpdateBannerText", UpdateBannerButton) is TextBlock tb)
            tb.Text = "Обновление...";

        UpdateModalTitle.Text = $"Обновление до {_pendingUpdate.TagVersion}";
        UpdateModalSub.Text = "Загрузка установочного пакета с GitHub...";
        UpdateModalHint.Text = "Пожалуйста, не закрывайте программу.";
        UpdateModalPercentText.Text = "0%";
        if (!string.IsNullOrWhiteSpace(_pendingUpdate.ReleaseNotes))
        {
            UpdateModalNotesText.Text = _pendingUpdate.ReleaseNotes.Trim();
            UpdateModalNotesCard.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateModalNotesCard.Visibility = Visibility.Collapsed;
        }
        UpdateModalProgressBar.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, null);
        UpdateModalProgressBar.IsIndeterminate = false;
        UpdateModalProgressBar.Value = 0;
        ShowOverlayAnimated(UpdateProgressOverlay);

        try
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var progress = new Progress<double>(p =>
            {
                double pct = Math.Clamp(p * 100.0, 0.0, 100.0);
                UpdateModalPercentText.Text = $"{(int)Math.Round(pct)}%";
                if (UpdateBannerButton.Template.FindName("UpdateBannerText", UpdateBannerButton) is TextBlock t)
                    t.Text = $"Скачивание {(int)Math.Round(pct)}%...";

                var anim = new DoubleAnimation(pct, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
                UpdateModalProgressBar.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, anim);
            });

            string setupPath = await _syncService.DownloadInstallerToTempAsync(_pendingUpdate.DownloadUrl, progress);

            UpdateModalSub.Text = "Проверка целостности файла (SHA-256)...";
            UpdateModalProgressBar.IsIndeterminate = true;
            bool hashOk = await _syncService.VerifySha256IfAvailableAsync(setupPath, _pendingUpdate.Sha256Url);
            if (!hashOk)
                throw new InvalidOperationException("Контрольная сумма SHA-256 не совпала (загрузка повреждена). Попробуйте ещё раз.");

            UpdateModalPercentText.Text = "100%";
            UpdateModalProgressBar.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, null);
            UpdateModalProgressBar.Value = 100;
            UpdateModalProgressBar.IsIndeterminate = true;
            UpdateModalSub.Text = "Программа обновляется и сейчас автоматически перезапустится...";
            UpdateModalHint.Text = "Остановка служб и запуск установщика. Окно закроется само.";
            await Task.Yield();
            await Task.Delay(220);

            await Task.Run(() =>
            {
                _engine.Stop();
                _tunnelService.Stop();
                _tgWsProxy.Stop();
                _pacServer.StopAndRestorePac();
            });
            _isConnected = false;

            string installDir = System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
            GitHubSyncService.LaunchSilentUpdate(setupPath, installDir);
            _isClosingConfirmed = true;
            Close();
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateProgressOverlay.Visibility = Visibility.Collapsed;
            _logger.Error($"Ошибка обновления: {ex.Message}");
            UpdateBannerButton.IsEnabled = true;
            if (UpdateBannerButton.Template.FindName("UpdateBannerText", UpdateBannerButton) is TextBlock t)
                t.Text = $"Нажмите для обновления ({_pendingUpdate.TagVersion})";
            System.Windows.MessageBox.Show($"Не удалось загрузить обновление: {ex.Message}", "Обновление ouRoute", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    #endregion

    #region Subscription, Buy Pro, Key Activation, Thank-You Envelope

    private void UpdateSubscriptionUi()
    {
        var sub = _subscription.State;
        MascotOverlayControl?.SetProStatus(sub.HasProAccess);
        if (sub.ClockTamperDetected)
        {
            SubTitleText.Text = "Проблема с системным временем";
            SubCountdownBadge.Visibility = Visibility.Collapsed;
            SubDetailText.Text = "Обнаружен перевод часов назад. Синхронизируйте время Windows и нажмите «Обновить» на главной.";
            SubBuyBtn.Visibility = Visibility.Visible;
            SubActivateBtn.Visibility = Visibility.Visible;
            return;
        }

        switch (sub.Status)
        {
            case SubscriptionStatus.PendingActivation:
                SubTitleText.Text = $"Pro активирован ({sub.DurationDays} дн.)";
                SubCountdownBadge.Visibility = Visibility.Collapsed;
                SubDetailText.Text = "Отсчёт начнётся после первого подключения";
                SubBuyBtn.Visibility = Visibility.Collapsed;
                SubActivateBtn.Visibility = Visibility.Visible;
                break;

            case SubscriptionStatus.Active:
                var nowUtc = DateTimeOffset.UtcNow;
                var rem = sub.GetRemainingTime(nowUtc);
                SubTitleText.Text = "Pro активен";
                SubCountdownText.Text = $"Осталось: {sub.FormatRemainingCountdown(nowUtc)}";
                SubCountdownBadge.Visibility = Visibility.Visible;
                SubDetailText.Text = $"Действует до {sub.ExpiresAtUtc?.LocalDateTime:dd.MM.yyyy HH:mm}";
                SubBuyBtn.Visibility = Visibility.Collapsed;
                SubActivateBtn.Visibility = Visibility.Visible;

                if (rem > TimeSpan.Zero && rem <= TimeSpan.FromHours(48))
                {
                    SubExpiryWarningText.Text = $"Подписка закончится менее чем через {Math.Max(1, (int)Math.Ceiling(rem.TotalHours))} ч.";
                    SubExpiryWarningText.Visibility = Visibility.Visible;
                    string todayKey = nowUtc.ToString("yyyy-MM-dd");
                    if (!string.Equals(_store.Settings.LastProExpiryNoticeDay, todayKey, StringComparison.Ordinal))
                    {
                        _store.Settings.LastProExpiryNoticeDay = todayKey;
                        _store.SaveSettings();
                        MascotOverlayControl?.NotifyMessage(
                            $"Напоминаю: подписка ouRoute Pro закончится через {sub.FormatRemainingCountdown(nowUtc)}. Продлить можно в «Настройках»!",
                            [MascotKnowledgeBase.GetById("pro")!, MascotKnowledgeBase.GetById("modes")!]);
                    }
                }
                else
                {
                    SubExpiryWarningText.Visibility = Visibility.Collapsed;
                }
                break;

            default:
                SubExpiryWarningText.Visibility = Visibility.Collapsed;
                SubTitleText.Text = sub.Status == SubscriptionStatus.Expired ? "Подписка ouRoute Pro истекла" : "Подписка ouRoute Pro";
                SubCountdownBadge.Visibility = Visibility.Collapsed;
                SubDetailText.Text = "Точечные прокси, режим Smart и эксклюзивные Pro-стратегии";
                SubBuyBtn.Visibility = Visibility.Visible;
                SubActivateBtn.Visibility = Visibility.Visible;
                break;
        }
    }

    private void OpenBuyPro_Click(object sender, RoutedEventArgs e)
    {
        UpdateBuyPricePreview();
        var (_, yrSave) = PricingCalculator.CalculatePrice(PricingCalculator.YearDays);
        BuyYearSavingsText.Text = $"-{yrSave}%";
        ShowOverlayAnimated(BuyProOverlay);
    }

    private void OpenActivateKey_Click(object sender, RoutedEventArgs e)
    {
        ActivateKeyErrorText.Visibility = Visibility.Collapsed;
        ActivateKeyTextBox.Text = string.Empty;
        ShowOverlayAnimated(ActivateKeyOverlay);
    }

    private static void ShowOverlayAnimated(UIElement overlay)
    {
        overlay.Opacity = 0;
        overlay.Visibility = Visibility.Visible;
        var dur = SystemParameters.ClientAreaAnimation ? TimeSpan.FromMilliseconds(180) : TimeSpan.Zero;
        overlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void CloseModals_Click(object sender, RoutedEventArgs e)
    {
        BuyProOverlay.Visibility = Visibility.Collapsed;
        ActivateKeyOverlay.Visibility = Visibility.Collapsed;
        UninstallConfirmOverlay.Visibility = Visibility.Collapsed;
    }

    private void BuyPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && int.TryParse(b.Tag?.ToString(), out int days))
        {
            _buySelectedDays = days;
            BuyDaysSlider.Value = days;
            UpdateBuyPricePreview();
        }
    }

    private void BuyDaysSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _buySelectedDays = (int)Math.Round(e.NewValue);
        UpdateBuyPricePreview();
    }

    private void BuyYearCard_Click(object sender, MouseButtonEventArgs e)
    {
        _buySelectedDays = PricingCalculator.YearDays;
        UpdateBuyPricePreview();
    }

    private void UpdateBuyPricePreview()
    {
        if (BuySelectedDaysText is null) return;
        var (price, savings) = PricingCalculator.CalculatePrice(_buySelectedDays);
        BuySelectedDaysText.Text = $"Срок: {_buySelectedDays} дн.";
        BuyPriceText.Text = $"{price} ₽";
        BuySavingsBadge.Visibility = savings > 0 ? Visibility.Visible : Visibility.Collapsed;
        BuySavingsText.Text = $"-{savings}%";
    }

    private void ConfirmBuyPro_Click(object sender, RoutedEventArgs e)
    {
        var (price, _) = PricingCalculator.CalculatePrice(_buySelectedDays);
        string text = $"Привет! Хочу оформить ouRoute Pro.\nRID: {_subscription.CurrentRid}\nСрок: {_buySelectedDays} дн.\nСумма: {price} ₽";
        OpenTelegramWithMessage(text);
    }

    private void RecoverSubscriptionButton_Click(object sender, RoutedEventArgs e)
    {
        string text = $"Привет! Нужно восстановить подписку ouRoute Pro (сменился ПК / переустановил Windows).\nНовый RID: {_subscription.CurrentRid}\nСтарый RID или чек: [прикрепи чек или старый RID]";
        OpenTelegramWithMessage(text);
    }

    private static void OpenTelegramWithMessage(string text)
    {
        string url = $"https://t.me/oulan1?text={Uri.EscapeDataString(text)}";
        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }

    private void CopyRidButton_Click(object sender, RoutedEventArgs e)
    {
        System.Windows.Clipboard.SetText(_subscription.CurrentRid);
        CopyRidBtn.Content = "Скопировано";
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };
        t.Tick += (_, _) => { CopyRidBtn.Content = "Копировать"; t.Stop(); };
        t.Start();
    }

    private void PasteKeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Clipboard.ContainsText())
            ActivateKeyTextBox.Text = System.Windows.Clipboard.GetText().Trim();
    }

    private async void SubmitActivateKey_Click(object sender, RoutedEventArgs e)
    {
        SubmitActivateKeyBtn.IsEnabled = false;
        SubmitActivateKeyBtn.Content = "Проверка...";
        try
        {
            var outcome = await _subscription.ActivateKeyAsync(ActivateKeyTextBox.Text);
            if (!outcome.Success)
            {
                ActivateKeyErrorText.Text = outcome.ErrorMessage;
                ActivateKeyErrorText.Visibility = Visibility.Visible;
                return;
            }

            ActivateKeyOverlay.Visibility = Visibility.Collapsed;
            _proxies = _subscription.DecryptedProxies.ToList();
            RebuildStrategiesList();
            RebuildHomeProxiesList();
            UpdateSubscriptionUi();
            UpdateModeButtons();
            UpdateHomeModeLayout();

            ShowThankYouEnvelope(outcome.ThankYouCustomMessage);
        }
        finally
        {
            SubmitActivateKeyBtn.IsEnabled = true;
            SubmitActivateKeyBtn.Content = "Активировать";
        }
    }

    public void ShowThankYouEnvelope(string? customMessage, bool instantForPreview = false)
    {
        EnvelopeBodyText.Text = string.IsNullOrWhiteSpace(customMessage)
            ? LicenseCodec.DefaultThankYouBody
            : customMessage;

        EnvelopeFlapScaleY.ScaleY = 1;
        EnvelopeSealBadge.Opacity = 1;
        OpenEnvelopeBtn.IsEnabled = true;

        ClosedEnvelopeStage.Visibility = Visibility.Visible;
        ClosedEnvelopeStage.Opacity = instantForPreview ? 1 : 0;
        ClosedEnvelopeY.Y = instantForPreview ? 0 : 32;
        ClosedEnvelopeScale.ScaleX = instantForPreview ? 1 : 0.92;
        ClosedEnvelopeScale.ScaleY = instantForPreview ? 1 : 0.92;

        OpenedLetterStage.Visibility = Visibility.Collapsed;
        OpenedLetterStage.Opacity = 0;
        LetterSlideY.Y = 28;

        ThankYouEnvelopeOverlay.Opacity = instantForPreview ? 1 : 0;
        ThankYouEnvelopeOverlay.Visibility = Visibility.Visible;

        if (instantForPreview || !SystemParameters.ClientAreaAnimation)
        {
            ClosedEnvelopeStage.Opacity = 1;
            ClosedEnvelopeY.Y = 0;
            ClosedEnvelopeScale.ScaleX = 1;
            ClosedEnvelopeScale.ScaleY = 1;
            ThankYouEnvelopeOverlay.Opacity = 1;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ThankYouEnvelopeOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        ClosedEnvelopeStage.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        ClosedEnvelopeY.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(32, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease });
        ClosedEnvelopeScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, 1, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease });
        ClosedEnvelopeScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, 1, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease });
    }

    public async void OpenEnvelopeButton_Click(object sender, RoutedEventArgs e)
    {
        OpenEnvelopeBtn.IsEnabled = false;

        if (SystemParameters.ClientAreaAnimation)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            EnvelopeSealBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(140)));
            EnvelopeFlapScaleY.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, -0.55, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
            await Task.Delay(220);

            ClosedEnvelopeStage.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180)));
            ClosedEnvelopeY.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 18, TimeSpan.FromMilliseconds(180)));
            await Task.Delay(180);
        }

        ClosedEnvelopeStage.Visibility = Visibility.Collapsed;
        ShowOpenedLetterStage(instant: !SystemParameters.ClientAreaAnimation);
    }

    public void ShowOpenedLetterStage(bool instant = false)
    {
        ClosedEnvelopeStage.Visibility = Visibility.Collapsed;
        OpenedLetterStage.Visibility = Visibility.Visible;

        if (instant)
        {
            OpenedLetterStage.Opacity = 1;
            LetterSlideY.Y = 0;
            return;
        }

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        OpenedLetterStage.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = easeOut });
        LetterSlideY.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(28, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = easeOut });
    }

    private void CloseEnvelopeOverlay_Click(object sender, RoutedEventArgs e)
    {
        ThankYouEnvelopeOverlay.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region Settings, Custom Lists, Animated Analytics Charts & Diagnostics

    private async void SettingSwitch_Changed(object sender, RoutedEventArgs e)
    {
        _store.Settings.GameFilterEnabled = GameFilterSwitch.IsChecked == true;
        _store.Settings.ProxyAllBrowserTraffic = ProxyAllSwitch.IsChecked == true;
        _store.Settings.StartMinimizedToTray = StartMinimizedSwitch.IsChecked == true;
        _store.Settings.ShowMascot = ShowMascotSwitch.IsChecked == true;
        _store.Settings.DpiWatchdogEnabled = DpiWatchdogSwitch.IsChecked == true;
        _store.Settings.ShowTrafficAnalytics = ShowTrafficSwitch.IsChecked == true;
        _store.Settings.EnableDiagnosticsLog = EnableLogSwitch.IsChecked == true;
        _store.SaveSettings();

        if (_isConnected && _store.Settings.DpiWatchdogEnabled && !_store.Settings.PerformanceModeEnabled && _store.Settings.Mode is ConnectionMode.Dpi or ConnectionMode.Smart)
            _watchdog.Start();
        else
            _watchdog.Stop();

        MascotOverlayControl.SetEnabled(_store.Settings.ShowMascot);

        _logger.IsEnabled = _store.Settings.EnableDiagnosticsLog;
        if (!_store.Settings.EnableDiagnosticsLog)
            _logger.Clear();

        UpdateOptionalPanelsVisibility();

        if (_isConnected && sender == ProxyAllSwitch && _store.Settings.Mode is ConnectionMode.Proxy or ConnectionMode.Smart)
        {
            var srv = GetOrFallbackProxyServer();
            _pacServer.UpdatePacScript(_tunnelService.ListenPort, srv?.Host);
        }
        else if (_isConnected && sender == GameFilterSwitch && _store.Settings.Mode is ConnectionMode.Dpi or ConnectionMode.Smart)
        {
            await DisconnectAsync();
            await ConnectAsync();
        }
    }

    private void UpdateOptionalPanelsVisibility()
    {
        bool showAnalytics = _store.Settings.ShowTrafficAnalytics && !_store.Settings.PerformanceModeEnabled;
        AnalyticsCard.Visibility = showAnalytics ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsCard.Visibility = _store.Settings.EnableDiagnosticsLog ? Visibility.Visible : Visibility.Collapsed;
        AnalyticsExpandedCharts.Visibility = showAnalytics && WindowState == WindowState.Maximized
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void PerformanceModeSwitch_Click(object sender, RoutedEventArgs e)
    {
        bool perf = PerformanceModeSwitch.IsChecked == true;
        _store.Settings.PerformanceModeEnabled = perf;
        _store.SaveSettings();

        if (perf)
            _tickTimer.Stop();
        else if (!_tickTimer.IsEnabled)
            _tickTimer.Start();

        if (TaskSchedulerService.IsAutostartEnabled())
            TaskSchedulerService.SetAutostart(true, perf);

        UpdateOptionalPanelsVisibility();
    }

    private void AutostartSwitch_Click(object sender, RoutedEventArgs e)
    {
        bool target = AutostartSwitch.IsChecked == true;
        if (!TaskSchedulerService.SetAutostart(target, _store.Settings.PerformanceModeEnabled))
        {
            AutostartSwitch.IsChecked = TaskSchedulerService.IsAutostartEnabled();
            _logger.Warn("Не удалось изменить задачу автозапуска в Планировщике задач.");
        }
        else if (target)
        {
            _logger.Info("Автозапуск ouRoute включён (конфликтующий автозапуск Zapret отключён).");
        }
    }

    private async void IpSetModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button b || b.Tag is not string raw) return;
        _store.Settings.IpSetMode = Enum.Parse<IpSetMode>(raw);
        _store.SaveSettings();
        UpdateIpSetButtons();

        if (_isConnected && _store.Settings.Mode is ConnectionMode.Dpi or ConnectionMode.Smart)
        {
            await DisconnectAsync();
            await ConnectAsync();
        }
    }

    private void UpdateIpSetButtons()
    {
        StyleSegmentedButton(IpSetLoadedBtn, _store.Settings.IpSetMode == IpSetMode.Loaded);
        StyleSegmentedButton(IpSetAnyBtn, _store.Settings.IpSetMode == IpSetMode.Any);
        StyleSegmentedButton(IpSetNoneBtn, _store.Settings.IpSetMode == IpSetMode.None);
    }

    private void ThemeModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button b || b.Tag is not string raw) return;
        _store.Settings.Theme = Enum.Parse<ThemePreference>(raw);
        _store.SaveSettings();
        RefreshThemeVisuals();
    }

    private void PaletteSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button b || b.Tag is not string raw) return;
        _store.Settings.Palette = Enum.Parse<ThemePalette>(raw);
        _store.SaveSettings();
        RefreshThemeVisuals();
    }

    private void RefreshThemeVisuals()
    {
        ThemeService.ApplyTheme(_store.Settings.Theme, this, _store.Settings.Palette);
        UpdateThemeButtons();
        UpdatePaletteSwatches();
        UpdateSortStrategiesButton();
        RebuildStrategiesList();
        RebuildHomeProxiesList();
        RebuildServicesView();
        UpdateModeButtons();
        UpdateIpSetButtons();
        RefreshAnalyticsUi();
    }

    private void UpdatePaletteSwatches()
    {
        (System.Windows.Controls.Button Btn, ThemePalette Pal)[] swatches =
        [
            (PaletteSystemBtn, ThemePalette.System),
            (PaletteLavenderBtn, ThemePalette.Lavender),
            (PaletteSageBtn, ThemePalette.Sage),
            (PaletteOceanBtn, ThemePalette.Ocean),
            (PaletteTerracottaBtn, ThemePalette.Terracotta),
            (PaletteMonochromeBtn, ThemePalette.Monochrome)
        ];

        foreach (var (btn, pal) in swatches)
        {
            var (c1, c2) = ThemeService.GetPalettePreviewColors(pal);
            bool active = _store.Settings.Palette == pal;

            var ring = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(17),
                Padding = new Thickness(2.5),
                BorderThickness = new Thickness(active ? 2 : 1),
                BorderBrush = active
                    ? (Brush)FindResource("MdPrimaryBrush")
                    : (Brush)FindResource("MdOutlineVariantBrush"),
                Background = Brushes.Transparent
            };

            var splitGrid = new Grid { Width = 27, Height = 27, Clip = new EllipseGeometry(new Point(13.5, 13.5), 13.5, 13.5) };
            splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var left = new Border { Background = new SolidColorBrush(c1) };
            var right = new Border { Background = new SolidColorBrush(c2) };
            Grid.SetColumn(right, 1);
            splitGrid.Children.Add(left);
            splitGrid.Children.Add(right);
            ring.Child = splitGrid;
            btn.Content = ring;
        }
    }

    private void UpdateThemeButtons()
    {
        StyleSegmentedButton(ThemeSystemBtn, _store.Settings.Theme == ThemePreference.System);
        StyleSegmentedButton(ThemeDarkBtn, _store.Settings.Theme == ThemePreference.Dark);
        StyleSegmentedButton(ThemeLightBtn, _store.Settings.Theme == ThemePreference.Light);
    }

    private void CustomListTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && int.TryParse(b.Tag?.ToString(), out int idx))
            LoadCustomListTab(idx);
    }

    private void LoadCustomListTab(int tabIndex)
    {
        _selectedCustomListTab = tabIndex;
        StyleSegmentedButton(ListTabDpiBtn, tabIndex == 0);
        StyleSegmentedButton(ListTabProxyBtn, tabIndex == 1);
        StyleSegmentedButton(ListTabIpBtn, tabIndex == 2);

        string path = GetCustomListPath(tabIndex);
        CustomListEditorBox.Text = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : string.Empty;
    }

    private void SaveCustomListsButton_Click(object sender, RoutedEventArgs e)
    {
        string path = GetCustomListPath(_selectedCustomListTab);
        File.WriteAllText(path, CustomListEditorBox.Text, new UTF8Encoding(false));
        RebuildServicesView();

        if (_isConnected && _selectedCustomListTab == 1 && _store.Settings.Mode is ConnectionMode.Proxy or ConnectionMode.Smart)
        {
            var srv = GetOrFallbackProxyServer();
            _pacServer.UpdatePacScript(_tunnelService.ListenPort, srv?.Host);
        }

        SaveListsBtn.Content = "Сохранено";
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        t.Tick += (_, _) => { SaveListsBtn.Content = "Сохранить"; t.Stop(); };
        t.Start();
    }

    private static string GetCustomListPath(int idx) => idx switch
    {
        1 => AppPaths.CustomProxyDomainsPath,
        2 => AppPaths.CustomIpSetPath,
        _ => AppPaths.CustomDpiDomainsPath
    };

    private void OnAnalyticsTick()
    {
        _analytics.Tick(_store.Settings.Mode, _isConnected, _store.Settings.ShowTrafficAnalytics);
        if (_isConnected)
            SessionTimerText.Text = AnalyticsService.FormatDuration(_analytics.CurrentSessionDuration);

        if (_activePage == NavPage.Settings)
        {
            if (_store.Settings.ShowTrafficAnalytics)
                RefreshAnalyticsUi();

            if (_subscription.State.Status == SubscriptionStatus.Active)
            {
                var nowUtc = DateTimeOffset.UtcNow;
                if (_subscription.State.ExpiresAtUtc.HasValue && nowUtc >= _subscription.State.ExpiresAtUtc.Value)
                {
                    _subscription.RefreshClockAndExpiration();
                    UpdateSubscriptionUi();
                    UpdateModeButtons();
                    RebuildStrategiesList();
                }
                else
                {
                    SubCountdownText.Text = $"Осталось: {_subscription.State.FormatRemainingCountdown(nowUtc)}";
                }
            }
        }
    }

    private void RefreshAnalyticsUi()
    {
        if (!_store.Settings.ShowTrafficAnalytics)
            return;

        StatSessionTimeText.Text = AnalyticsService.FormatDuration(_analytics.CurrentSessionDuration);
        StatTotalTimeText.Text = AnalyticsService.FormatDuration(TimeSpan.FromSeconds(_store.Analytics.TotalConnectedSeconds));

        long rx = _store.Analytics.TotalBytesReceived;
        long tx = _store.Analytics.TotalBytesSent;
        StatRxText.Text = AnalyticsService.FormatBytes(rx);
        StatTxText.Text = AnalyticsService.FormatBytes(tx);
        StatConnsText.Text = _store.Analytics.TotalBypassedConnections.ToString();

        double total = Math.Max(1.0, rx + tx);
        double rxShare = rx + tx == 0 ? 0.5 : Math.Clamp(rx / total, 0.05, 0.95);
        RatioRxCol.Width = new GridLength(rxShare, GridUnitType.Star);
        RatioTxCol.Width = new GridLength(1.0 - rxShare, GridUnitType.Star);

        if (WindowState == WindowState.Maximized)
        {
            AnalyticsExpandedCharts.Visibility = Visibility.Visible;
            RenderTrafficBars();
            RenderDonutChart(rxShare);
        }
        else
        {
            AnalyticsExpandedCharts.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderTrafficBars()
    {
        TrafficBarsGrid.Children.Clear();
        TrafficBarsGrid.ColumnDefinitions.Clear();

        var samples = _analytics.RecentSamples;
        int count = 12;
        long maxDelta = samples.Count > 0
            ? Math.Max(1024, samples.Max(s => Math.Max(s.RxDelta, s.TxDelta)))
            : 1024;

        for (int i = 0; i < count; i++)
        {
            TrafficBarsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            int sampleIdx = i - (count - samples.Count);
            var sample = sampleIdx >= 0 ? samples[sampleIdx] : new TrafficSample(0, 0);

            double rxH = Math.Max(4, 114.0 * sample.RxDelta / maxDelta);
            double txH = Math.Max(4, 114.0 * sample.TxDelta / maxDelta);

            var pair = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom
            };

            var rxBar = new Border
            {
                Width = 8,
                Height = rxH,
                CornerRadius = new CornerRadius(4, 4, 2, 2),
                Background = (Brush)FindResource("MdPrimaryBrush"),
                Margin = new Thickness(0, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Bottom
            };
            var txBar = new Border
            {
                Width = 8,
                Height = txH,
                CornerRadius = new CornerRadius(4, 4, 2, 2),
                Background = (Brush)FindResource("MdSuccessBrush"),
                VerticalAlignment = VerticalAlignment.Bottom
            };

            if (SystemParameters.ClientAreaAnimation)
            {
                rxBar.BeginAnimation(HeightProperty, new DoubleAnimation(4, rxH, TimeSpan.FromMilliseconds(260))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
                txBar.BeginAnimation(HeightProperty, new DoubleAnimation(4, txH, TimeSpan.FromMilliseconds(260))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            }

            pair.Children.Add(rxBar);
            pair.Children.Add(txBar);
            Grid.SetColumn(pair, i);
            TrafficBarsGrid.Children.Add(pair);
        }
    }

    private void RenderDonutChart(double rxShare)
    {
        double pct = Math.Clamp(rxShare, 0.01, 0.99);
        DonutPercentText.Text = $"{(int)Math.Round(pct * 100)}%";

        const double cx = 60, cy = 60, r = 53;
        double startAngle = -Math.PI / 2;
        double sweep = pct * 2 * Math.PI;
        double endAngle = startAngle + sweep;

        var startPt = new Point(cx + r * Math.Cos(startAngle), cy + r * Math.Sin(startAngle));
        var endPt = new Point(cx + r * Math.Cos(endAngle), cy + r * Math.Sin(endAngle));

        var seg = new ArcSegment(endPt, new Size(r, r), 0, sweep > Math.PI, SweepDirection.Clockwise, true);
        var fig = new PathFigure(startPt, [seg], false);
        DonutRxArcPath.Data = new PathGeometry([fig]);
    }

    private void RefreshDiagnosticsText()
    {
        DiagnosticsLogBox.Text = _logger.GetSnapshotText();
        DiagnosticsLogBox.ScrollToEnd();
    }

    private void CopyLogButton_Click(object sender, RoutedEventArgs e)
    {
        System.Windows.Clipboard.SetText(_logger.GetSnapshotText());
    }

    private async void ResetNetworkButton_Click(object sender, RoutedEventArgs e)
    {
        ResetNetworkBtn.IsEnabled = false;
        ResetNetworkStatusText.Visibility = Visibility.Visible;
        ResetNetworkStatusText.Text = "Сброс обхода и очистка DNS-кэша...";
        try
        {
            if (_isConnected)
                await DisconnectAsync();

            _engine.Stop();
            _tunnelService.Stop();
            _tgWsProxy.Stop();
            _store.Settings.TgWsProxyEnabled = false;
            _store.SaveSettings();
            UpdateTgProxyUi();
            CoreEngineService.KillOrphanCoreProcesses();
            CoreEngineService.UnloadWinDivertDriver();
            _pacServer.StopAndRestorePac();

            await Task.Run(() =>
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = "ipconfig.exe",
                    Arguments = "/flushdns",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                p?.WaitForExit(4000);
            });

            _logger.Info("Выполнен сброс сети: процессы остановлены, WinDivert выгружен, PAC восстановлен, DNS-кэш очищен.");
            ResetNetworkStatusText.Text = "Готово: WinDivert выгружен, системный прокси сброшен, DNS-кэш очищен.";
        }
        catch (Exception ex)
        {
            ResetNetworkStatusText.Text = $"Ошибка сброса: {ex.Message}";
        }
        finally
        {
            ResetNetworkBtn.IsEnabled = true;
        }
    }

    private void UninstallAppButton_Click(object sender, RoutedEventArgs e)
    {
        UninstallWipeAllCheckBox.IsChecked = false;
        ShowOverlayAnimated(UninstallConfirmOverlay);
    }

    private async void ConfirmUninstallButton_Click(object sender, RoutedEventArgs e)
    {
        ConfirmUninstallBtn.IsEnabled = false;
        bool wipeAll = UninstallWipeAllCheckBox.IsChecked == true;
        UninstallConfirmOverlay.Visibility = Visibility.Collapsed;

        try
        {
            if (_isConnected)
                await DisconnectAsync();

            _engine.Stop();
            _tunnelService.Stop();
            _tgWsProxy.Stop();
            CoreEngineService.KillOrphanCoreProcesses();
            CoreEngineService.UnloadWinDivertDriver();
            _pacServer.StopAndRestorePac();
            TaskSchedulerService.RemoveAutostartTask();

            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\ouRoute", throwOnMissingSubKey: false); } catch { }

            string desktopShortcut = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "ouRoute.lnk");
            string startMenuDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "ouForge");
            try { if (File.Exists(desktopShortcut)) File.Delete(desktopShortcut); } catch { }
            try { if (Directory.Exists(startMenuDir)) Directory.Delete(startMenuDir, recursive: true); } catch { }

            string installDir = System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
            string dataDir = System.IO.Path.GetFullPath(AppPaths.DataDir);
            string fullInstallDir = System.IO.Path.GetFullPath(installDir);

            // Schedule delayed cleanup script outside the install folder to delete locked executables cleanly
            var sb = new StringBuilder();
            sb.Append("@echo off\r\n");
            sb.Append("ping 127.0.0.1 -n 3 >nul\r\n");

            if (wipeAll)
            {
                sb.Append($"if exist \"{fullInstallDir}\" rmdir /s /q \"{fullInstallDir}\"\r\n");
                sb.Append($"if exist \"{dataDir}\" rmdir /s /q \"{dataDir}\"\r\n");
                string forgeRoot = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ouForge");
                sb.Append($"if exist \"{forgeRoot}\" rmdir /s /q \"{forgeRoot}\"\r\n");
            }
            else
            {
                // Preserve AppData\ouForge\ouRoute\data even when installed in AppData\ouForge\ouRoute!
                string coreSub = System.IO.Path.Combine(fullInstallDir, "core");
                sb.Append($"if exist \"{coreSub}\" rmdir /s /q \"{coreSub}\"\r\n");
                foreach (string name in new[] { "ouRoute.exe", "Uninstall.exe", "ouRoute.dll", "ouRoute.deps.json", "ouRoute.runtimeconfig.json" })
                {
                    string fp = System.IO.Path.Combine(fullInstallDir, name);
                    sb.Append($"if exist \"{fp}\" del /f /q \"{fp}\"\r\n");
                }
            }
            sb.Append("del /f /q \"%~f0\"\r\n");

            string cmdPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ouRoute_uninstall_{Guid.NewGuid():N}.cmd");
            File.WriteAllText(cmdPath, sb.ToString(), new UTF8Encoding(false));

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"{cmdPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        finally
        {
            _isClosingConfirmed = true;
            Close();
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            ScheduleNetworkRecovery("выход из сна");
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => ScheduleNetworkRecovery("смена сети");

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
            ScheduleNetworkRecovery("сеть доступна");
    }

    private void ScheduleNetworkRecovery(string reason)
    {
        if (!_isConnected || _isBusyConnecting)
            return;

        _recoveryDebounceCts?.Cancel();
        _recoveryDebounceCts?.Dispose();
        _recoveryDebounceCts = new CancellationTokenSource();
        var token = _recoveryDebounceCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500, token);
                if (token.IsCancellationRequested) return;

                await Dispatcher.InvokeAsync(async () =>
                {
                    if (!_isConnected || _isBusyConnecting) return;
                    _logger.Info($"Автовосстановление обхода ({reason})...");
                    await DisconnectAsync(unexpected: true);
                    await ConnectAsync();
                });
            }
            catch { }
        }, token);
    }

    #endregion

    #region TG WS Proxy

    private async Task ToggleTgProxyFromTrayAsync()
    {
        bool desired = !_tgWsProxy.IsRunning;
        await SetTgProxyRunningAsync(desired);
    }

    private async void TgProxySwitch_Click(object sender, RoutedEventArgs e)
    {
        bool desired = TgProxySwitch.IsChecked == true;
        await SetTgProxyRunningAsync(desired);
    }

    private async void TgProxyCompatSwitch_Click(object sender, RoutedEventArgs e)
    {
        _store.Settings.TgWsProxyCompatMode = TgProxyCompatSwitch.IsChecked == true;
        _store.SaveSettings();

        if (_tgWsProxy.IsRunning)
            await SetTgProxyRunningAsync(true);
        else
            UpdateTgProxyUi();
    }

    private async Task SetTgProxyRunningAsync(bool enable)
    {
        TgProxySwitch.IsEnabled = false;
        try
        {
            if (enable)
            {
                int port = int.TryParse(TgProxyPortBox.Text?.Trim(), out int parsed) && parsed is >= 1 and <= 65535
                    ? parsed
                    : (_store.Settings.TgWsProxyPort is >= 1 and <= 65535 ? _store.Settings.TgWsProxyPort : 1443);

                string secret = TgWsProxyService.EnsureOrCreateSecret(_store.Settings.TgWsProxySecret);
                _store.Settings.TgWsProxyPort = port;
                _store.Settings.TgWsProxySecret = secret;
                TgProxyPortBox.Text = port.ToString();

                await _tgWsProxy.StartAsync(port, secret, _store.Settings.TgWsProxyCompatMode);
                _store.Settings.TgWsProxyEnabled = _tgWsProxy.IsRunning;
                _store.SaveSettings();
            }
            else
            {
                _tgWsProxy.Stop();
                _store.Settings.TgWsProxyEnabled = false;
                _store.SaveSettings();
            }
        }
        catch (Exception ex)
        {
            _logger.Error($"Ошибка переключения TG WS Proxy: {ex.Message}");
            _store.Settings.TgWsProxyEnabled = false;
            _store.SaveSettings();
        }
        finally
        {
            TgProxySwitch.IsEnabled = true;
            UpdateTgProxyUi();
        }
    }

    private async void ApplyTgPortButton_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TgProxyPortBox.Text?.Trim(), out int port) || port is < 1024 or > 65535)
        {
            TgProxyPortBox.Text = (_store.Settings.TgWsProxyPort is >= 1024 and <= 65535 ? _store.Settings.TgWsProxyPort : 1443).ToString();
            _logger.Warn("TG Proxy: укажите порт от 1024 до 65535.");
            return;
        }

        _store.Settings.TgWsProxyPort = port;
        _store.SaveSettings();

        if (_tgWsProxy.IsRunning)
            await SetTgProxyRunningAsync(true);
        else
            UpdateTgProxyUi();
    }

    private async void ConnectTelegramButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_tgWsProxy.IsRunning)
            await SetTgProxyRunningAsync(true);

        if (!_tgWsProxy.IsRunning)
            return;

        string url = _tgWsProxy.GetTgProxyUrl(_store.Settings.TgWsProxyPort, _store.Settings.TgWsProxySecret);
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.Warn($"Не удалось открыть ссылку Telegram: {ex.Message}");
        }
    }

    private async void CopyTgLinkButton_Click(object sender, RoutedEventArgs e)
    {
        int port = _tgWsProxy.IsRunning
            ? _tgWsProxy.Port
            : (_store.Settings.TgWsProxyPort is >= 1 and <= 65535 ? _store.Settings.TgWsProxyPort : 1443);
        string secret = TgWsProxyService.EnsureOrCreateSecret(_store.Settings.TgWsProxySecret);
        string url = _tgWsProxy.GetTgProxyUrl(port, secret);
        try
        {
            System.Windows.Clipboard.SetText(url);
            CopyTgLinkBtn.Content = "Скопировано";
            await Task.Delay(1400);
            CopyTgLinkBtn.Content = "Копировать данные";
        }
        catch { }
    }

    private void UpdateTgProxyUi()
    {
        if (TgProxyStatusDot is null) return;

        int port = _tgWsProxy.IsRunning
            ? _tgWsProxy.Port
            : (_store.Settings.TgWsProxyPort is >= 1 and <= 65535 ? _store.Settings.TgWsProxyPort : 1443);

        string secret = TgWsProxyService.EnsureOrCreateSecret(_store.Settings.TgWsProxySecret);
        if (!string.Equals(secret, _store.Settings.TgWsProxySecret, StringComparison.Ordinal))
        {
            _store.Settings.TgWsProxySecret = secret;
            _store.SaveSettings();
        }

        TgProxySwitch.IsChecked = _tgWsProxy.IsRunning;

        if (_tgWsProxy.IsRunning)
        {
            TgProxyStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
            TgProxyStatusTitle.Text = $"Активен · 127.0.0.1:{port}";
            TgProxyStatusSub.Text = _tgWsProxy.ActiveConnections > 0
                ? $"WS-мост работает · активных соединений: {_tgWsProxy.ActiveConnections}"
                : "Нативный WebSocket-мост работает · можно подключать Telegram";
        }
        else if (!string.IsNullOrEmpty(_tgWsProxy.LastError))
        {
            TgProxyStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
            TgProxyStatusTitle.Text = "Ошибка запуска";
            TgProxyStatusSub.Text = _tgWsProxy.LastError;
            if (_tgWsProxy.LastError.Contains("уже занят", StringComparison.OrdinalIgnoreCase))
            {
                _suggestedFreeTgPort = TgWsProxyService.FindFreeLoopbackPort(port);
                TgProxyAutoPortBtn.Content = $"Запустить на {_suggestedFreeTgPort}";
                TgProxyAutoPortBtn.Visibility = Visibility.Visible;
            }
            else
            {
                TgProxyAutoPortBtn.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            TgProxyStatusDot.Fill = (Brush)FindResource("MdMutedBrush");
            TgProxyStatusTitle.Text = "Отключён";
            TgProxyStatusSub.Text = "Бесплатный нативный MTProto WebSocket-прокси без сторонних процессов";
            TgProxyAutoPortBtn.Visibility = Visibility.Collapsed;
        }

        if (_tgWsProxy.IsRunning)
            TgProxyAutoPortBtn.Visibility = Visibility.Collapsed;

        TgProxyEndpointText.Text = $"127.0.0.1:{port}";
        TgProxySecretText.Text = $"dd{secret}";

        if (_trayTgProxyItem is not null)
            _trayTgProxyItem.Text = _tgWsProxy.IsRunning ? $"TG Proxy: Вкл (:{port})" : "TG Proxy: Выкл";
        UpdateTrayStatusIcon();
    }

    #endregion

    #region Navigation, Adaptive Layout & Safe Exit

    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && int.TryParse(b.Tag?.ToString(), out int idx))
            SelectNavPage((NavPage)idx);
    }

    private void SelectNavPage(NavPage page)
    {
        int prevIdx = (int)_activePage;
        int nextIdx = (int)page;
        _activePage = page;

        HomeView.Visibility = page == NavPage.Home ? Visibility.Visible : Visibility.Collapsed;
        TgProxyView.Visibility = page == NavPage.TgProxy ? Visibility.Visible : Visibility.Collapsed;
        ServicesView.Visibility = page == NavPage.Services ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = page == NavPage.Settings ? Visibility.Visible : Visibility.Collapsed;

        StyleNavButton(NavHomeBtn, page == NavPage.Home);
        StyleNavButton(NavTgProxyBtn, page == NavPage.TgProxy);
        StyleNavButton(NavServicesBtn, page == NavPage.Services);
        StyleNavButton(NavSettingsBtn, page == NavPage.Settings);

        if (page == NavPage.TgProxy)
            UpdateTgProxyUi();
        else if (page == NavPage.Services)
            RebuildServicesView();
        else if (page == NavPage.Settings)
            RefreshAnalyticsUi();

        if (SystemParameters.ClientAreaAnimation)
        {
            UIElement activeEl = page switch
            {
                NavPage.TgProxy => TgProxyView,
                NavPage.Services => ServicesView,
                NavPage.Settings => SettingsView,
                _ => HomeView
            };
            TranslateTransform activeTrans = page switch
            {
                NavPage.TgProxy => TgProxyViewTrans,
                NavPage.Services => ServicesViewTrans,
                NavPage.Settings => SettingsViewTrans,
                _ => HomeViewTrans
            };

            double fromY = nextIdx >= prevIdx ? 12 : -12;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            activeEl.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            activeTrans.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        }
    }

    private void ToggleRailButton_Click(object sender, RoutedEventArgs e)
    {
        _isRailExpanded = !_isRailExpanded;
        double targetWidth = _isRailExpanded ? 152 : 56;
        var vis = _isRailExpanded ? Visibility.Visible : Visibility.Collapsed;

        RailHeaderLabel.Visibility = vis;
        NavHomeLabel.Visibility = vis;
        NavTgProxyLabel.Visibility = vis;
        NavServicesLabel.Visibility = vis;
        NavSettingsLabel.Visibility = vis;

        var anim = new DoubleAnimation(targetWidth, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        NavRail.BeginAnimation(WidthProperty, anim);
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        ApplyWindowAdaptiveLayout();
        UpdateOptionalPanelsVisibility();
        RefreshAnalyticsUi();
    }

    private void ApplyWindowAdaptiveLayout()
    {
        bool maximized = WindowState == WindowState.Maximized;
        if (maximized)
        {
            HomeRightCol.Width = new GridLength(1.15, GridUnitType.Star);
            Grid.SetColumn(HomeCenterPanel, 1);
            Grid.SetRow(HomeCenterPanel, 0);
            Grid.SetRowSpan(HomeCenterPanel, 2);
            HomeCenterPanel.Margin = new Thickness(14, 0, 0, 0);

            Grid.SetColumn(HomeFooterBar, 1);
            Grid.SetRow(HomeFooterBar, 2);
            HomeFooterBar.Margin = new Thickness(14, 10, 0, 0);
            MaximizeButton.ToolTip = "Восстановить";
        }
        else
        {
            HomeRightCol.Width = new GridLength(0);
            Grid.SetColumn(HomeCenterPanel, 0);
            Grid.SetRow(HomeCenterPanel, 1);
            Grid.SetRowSpan(HomeCenterPanel, 1);
            HomeCenterPanel.Margin = new Thickness(0, 12, 0, 0);

            Grid.SetColumn(HomeFooterBar, 0);
            Grid.SetRow(HomeFooterBar, 2);
            HomeFooterBar.Margin = new Thickness(0, 10, 0, 0);
            MaximizeButton.ToolTip = "Развернуть на весь экран";
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isClosingConfirmed)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            _recoveryDebounceCts?.Cancel();
            MascotOverlayControl.StopAllTimersAndAnimations();
            _watchdog.Dispose();
            _hotkey.Dispose();
            _tickTimer.Stop();
            _trayIcon?.Dispose();
            _currentTrayIcon?.Dispose();
            _baseTrayIcon?.Dispose();
            ((App)System.Windows.Application.Current).EmergencyCleanup();
            return;
        }

        e.Cancel = true;
        ExitConfirmMessage.Text = (_isConnected || _tgWsProxy.IsRunning)
            ? "Вы уверены, что хотите закрыть ouRoute? Активное соединение и обход будут автоматически остановлены"
            : "Закрыть ouRoute?";
        ShowOverlayAnimated(ExitConfirmOverlay);
    }

    private void CancelExitButton_Click(object sender, RoutedEventArgs e)
    {
        ExitConfirmOverlay.Visibility = Visibility.Collapsed;
    }

    private async void ConfirmExitButton_Click(object sender, RoutedEventArgs e)
    {
        ExitConfirmOverlay.Visibility = Visibility.Collapsed;
        _tgWsProxy.Stop();
        await DisconnectAsync();
        _isClosingConfirmed = true;
        Close();
    }

    #region Mascot Assistant Hooks & Real Quick Commands

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && MascotOverlayControl.HandleEscapeKey())
            e.Handled = true;
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        MascotOverlayControl?.NotifyActivity();
    }

    private void TriggerMascotRemotePress(bool activating)
    {
        try
        {
            if (MascotOverlayControl is null || !MascotOverlayControl.IsLoaded || !_store.Settings.ShowMascot)
                return;

            if (_activePage == NavPage.Home && HeroConnectButton.IsLoaded)
            {
                var pt = HeroConnectButton.TranslatePoint(
                    new Point(HeroConnectButton.ActualWidth / 2.0, HeroConnectButton.ActualHeight / 2.0),
                    MascotOverlayControl);
                MascotOverlayControl.TriggerRemotePress(pt, activating);
            }
            else
            {
                MascotOverlayControl.TriggerRemotePress(new Point(MascotOverlayControl.ActualWidth * 0.5, 160), activating);
            }
        }
        catch { }
    }

    private async Task<string> MascotReliableConnectAsync()
    {
        if (_deepCheckCts is not null)
            return "Сейчас уже идёт проверка профилей — дождись её окончания или останови её.";

        if (_isConnected)
            await DisconnectAsync();

        var strats = GetAllAvailableStrategies();
        if (strats.Count == 0)
            return "Список профилей пуст — попробуй нажать «Обновить» на главной.";

        using var cts = new CancellationTokenSource();
        var progress = new Progress<DeepCheckProgress>(p =>
        {
            _checkingStrategyId = p.CurrentProfileId;
            UpdateHeroVisualState("Автоподбор...", $"{p.CompletedProfiles + 1}/{p.TotalProfiles}: {p.CurrentProfileName}", false, true);
        });

        var best = await _deepCheckService.RunQuickAutoSelectAsync(strats, progress, cts.Token);
        _checkingStrategyId = null;
        if (best is null)
        {
            RebuildStrategiesList();
            UpdateHeroVisualState("Отключено", "Рабочий профиль не найден", false, false);
            return "Не удалось найти профиль с 0 ошибок на быстрых целях. Запусти «Глубокий анализ» или включи TG Proxy в усиленном режиме.";
        }

        _store.Settings.SelectedStrategyId = best.Id;
        _store.SaveSettings();
        RebuildStrategiesList();
        await ConnectAsync();
        return _isConnected
            ? $"Готово! Подобрала и подключила «{best.Name}». Соединение активно!"
            : $"Выбрала «{best.Name}», но запуск вернул ошибку. Проверь диагностику или запусти «Перезапуск ядра».";
    }

    private async Task<string> MascotAllInOneAsync()
    {
        var parts = new List<string>();

        if (!_tgWsProxy.IsRunning)
            await SetTgProxyRunningAsync(true);
        parts.Add(_tgWsProxy.IsRunning
            ? $"TG Proxy активен (127.0.0.1:{_tgWsProxy.Port})"
            : $"TG Proxy не запустился ({_tgWsProxy.LastError ?? "проверь порт"})");

        if (!_isConnected)
            await ConnectAsync();
        parts.Add(_isConnected
            ? $"Обход {_store.Settings.Mode} активен"
            : "Обход не запустился — проверь выбранный профиль");

        return "Всё в одном:\n• " + string.Join("\n• ", parts);
    }

    private async Task<string> MascotDeepCheckAsync()
    {
        if (_deepCheckCts is not null)
            return "Глубокая проверка уже выполняется — можешь следить за прогрессом в «Настройках».";

        if (_isConnected)
            await DisconnectAsync();

        var strats = GetAllAvailableStrategies();
        _deepCheckCts = new CancellationTokenSource();
        DeepCheckActionBtn.Content = "Отмена";
        DeepCheckProgressBar.Visibility = Visibility.Visible;
        DeepCheckProgressBar.Value = 0;

        try
        {
            var progress = new Progress<DeepCheckProgress>(p =>
            {
                double pct = p.TotalProfiles > 0 ? (double)p.CompletedProfiles / p.TotalProfiles * 100.0 : 0;
                DeepCheckProgressBar.Value = pct;
                DeepCheckStatusText.Text = $"{p.CompletedProfiles}/{p.TotalProfiles}: {p.CurrentProfileName}";
                _checkingStrategyId = p.LatestResult is null ? p.CurrentProfileId : null;
            });

            var results = await _deepCheckService.RunDeepCheckAsync(strats, progress, _deepCheckCts.Token);
            int perfect = results.Values.Count(r => r.Errors == 0);
            var top = results.Values.OrderBy(r => r.Errors).ThenBy(r => r.AverageLatencyMs == 0 ? int.MaxValue : r.AverageLatencyMs).FirstOrDefault();
            string topName = top is not null
                ? strats.FirstOrDefault(s => s.Id == top.StrategyId)?.Name ?? top.StrategyId
                : "—";

            RebuildStrategiesList();
            DeepCheckStatusText.Text = $"Проверка завершена ({strats.Count} профилей)";
            return top is not null
                ? $"Глубокий анализ готов ({strats.Count} профилей)!\nБез ошибок: {perfect}\nЛучший: «{topName}» ({top.Errors} ош. · ~{top.AverageLatencyMs} мс)."
                : "Глубокий анализ завершён.";
        }
        finally
        {
            _checkingStrategyId = null;
            _deepCheckCts?.Dispose();
            _deepCheckCts = null;
            DeepCheckActionBtn.Content = "Запустить";
            DeepCheckProgressBar.Visibility = Visibility.Collapsed;
            RebuildStrategiesList();
        }
    }

    private async Task<string> MascotRestartCoreAsync()
    {
        bool wasConnected = _isConnected;
        await Task.Run(() =>
        {
            _engine.Stop();
            CoreEngineService.StopCompetingZapret(_logger);
            CoreEngineService.UnloadWinDivertDriver();
            _pacServer.StopAndRestorePac();
        });
        _isConnected = false;

        if (wasConnected)
        {
            await ConnectAsync();
            return _isConnected
                ? "Ядро ouCore и драйвер WinDivert чисто перезапущены, соединение восстановлено!"
                : "Ядро сброшено, но повторное подключение завершилось ошибкой. Попробуй «Надёжное подключение».";
        }

        UpdateHeroVisualState("Отключено", "Ядро и WinDivert сброшены", false, false);
        return "Ядро ouCore остановлено, WinDivert выгружен и зависшие фильтры сброшены. Можешь подключаться заново!";
    }

    private async Task<string> MascotCheckAccessAsync()
    {
        var targets = new (string Name, string Url)[]
        {
            ("Discord", "https://discord.com"),
            ("YouTube", "https://www.youtube.com"),
            ("Telegram Web", "https://web.telegram.org")
        };

        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(4) };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

        var checks = targets.Select(async t =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, t.Url);
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                sw.Stop();
                return $"• {t.Name}: доступен ({(int)resp.StatusCode}, {sw.ElapsedMilliseconds} мс)";
            }
            catch
            {
                sw.Stop();
                return $"• {t.Name}: нет ответа / сброс";
            }
        });

        var lines = await Task.WhenAll(checks);
        string tgLine = _tgWsProxy.IsRunning
            ? $"• TG WS Proxy: работает (127.0.0.1:{_tgWsProxy.Port})"
            : "• TG WS Proxy: выключен";
        return "Проверка доступа:\n" + string.Join("\n", lines) + "\n" + tgLine;
    }

    #endregion

    #region v1.1.7 Helpers: Watchdog, Hotkey, Export/Import, Support Report, TSPU Detector, Auto-Port

    private void OpenGitHubReleases_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://github.com/oulan1/ouRoute/releases/latest") { UseShellExecute = true }); } catch { }
    }

    private void OpenSupportTelegram_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://t.me/oulan1") { UseShellExecute = true }); } catch { }
    }

    private async void TgProxyAutoPortButton_Click(object sender, RoutedEventArgs e)
    {
        TgProxyPortBox.Text = _suggestedFreeTgPort.ToString();
        _store.Settings.TgWsProxyPort = _suggestedFreeTgPort;
        _store.SaveSettings();
        await SetTgProxyRunningAsync(true);
    }

    private void GlobalHotkeySwitch_Click(object sender, RoutedEventArgs e)
    {
        _store.Settings.GlobalHotkeyEnabled = GlobalHotkeySwitch.IsChecked == true;
        _store.SaveSettings();
        if (!_hotkey.Apply(_store.Settings.GlobalHotkeyEnabled, _store.Settings.GlobalHotkeyGesture))
            _logger.Warn($"Не удалось зарегистрировать хоткей {_store.Settings.GlobalHotkeyGesture} (возможно, занят другой программой).");
    }

    private void HotkeyPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressHotkeyCombo || HotkeyPresetCombo.SelectedItem is not string gesture) return;
        _store.Settings.GlobalHotkeyGesture = gesture;
        _store.SaveSettings();
        _hotkey.Apply(_store.Settings.GlobalHotkeyEnabled, gesture);
    }

    private void ExportConfigButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var dlg = new Forms.SaveFileDialog
            {
                Filter = "ouRoute config (*.json)|*.json",
                FileName = "ouRoute-settings.json",
                Title = "Экспорт настроек и списков ouRoute"
            };
            if (dlg.ShowDialog() != Forms.DialogResult.OK) return;
            ConfigTransferService.ExportToFile(dlg.FileName, _store.Settings);
            _logger.Info("Настройки и пользовательские списки экспортированы.");
            MascotOverlayControl.NotifyMessage("Готово! Настройки и твои списки сохранены в файл (без ключей и секретов).");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Ошибка экспорта: {ex.Message}", "ouRoute", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ImportConfigButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var dlg = new Forms.OpenFileDialog
            {
                Filter = "ouRoute config (*.json)|*.json",
                Title = "Импорт настроек и списков ouRoute"
            };
            if (dlg.ShowDialog() != Forms.DialogResult.OK) return;
            ConfigTransferService.ImportFromFile(dlg.FileName, _store);
            ThemeService.ApplyTheme(_store.Settings.Theme, this, _store.Settings.Palette);
            _hotkey.Apply(_store.Settings.GlobalHotkeyEnabled, _store.Settings.GlobalHotkeyGesture);
            LoadInitialUiState();
            _logger.Info("Настройки и пользовательские списки импортированы.");
            MascotOverlayControl.NotifyMessage("Настройки и списки успешно импортированы!");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Ошибка импорта: {ex.Message}", "ouRoute", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void SupportReportButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.1.7";
            var strats = GetAllAvailableStrategies();
            var sb = new StringBuilder();
            sb.AppendLine($"ouRoute v{ver} | Windows {Environment.OSVersion.Version}");
            sb.AppendLine($"Mode: {_store.Settings.Mode} | Active: {_isConnected} | Profile: {_store.Settings.SelectedStrategyId}");
            sb.AppendLine($"Flags: GameFilter={_store.Settings.GameFilterEnabled}, IpSet={_store.Settings.IpSetMode}, Perf={_store.Settings.PerformanceModeEnabled}, Watchdog={_store.Settings.DpiWatchdogEnabled}");
            sb.AppendLine($"Core: {_engine.IsRunning} | Tunnel: {_tunnelService.IsRunning} | TG Proxy: {_tgWsProxy.IsRunning} (port={_store.Settings.TgWsProxyPort}, compat={_store.Settings.TgWsProxyCompatMode})");
            sb.AppendLine("Top DeepCheck:");
            foreach (var res in _store.Settings.DeepCheckResults.Values.OrderBy(r => r.Errors).ThenBy(r => r.AverageLatencyMs == 0 ? int.MaxValue : r.AverageLatencyMs).Take(5))
            {
                string name = strats.FirstOrDefault(s => s.Id == res.StrategyId)?.Name ?? res.StrategyId;
                sb.AppendLine($"  - {name}: {res.Errors}/{res.TotalChecks} errors (~{res.AverageLatencyMs} ms)");
            }
            sb.AppendLine("Recent Log (sanitized):");
            var logLines = _logger.GetSnapshotText().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).TakeLast(30);
            foreach (string line in logLines)
                sb.AppendLine("  " + SupportReportSanitizer.SanitizeLogText(line));

            System.Windows.Clipboard.SetText(SupportReportSanitizer.SanitizeLogText(sb.ToString()));
            SupportReportBtn.Content = "Отчёт скопирован";
            await Task.Delay(1600);
            SupportReportBtn.Content = "Отчёт для поддержки (без секретов)";
        }
        catch { }
    }

    private void NotifyIfTspuChanged(IReadOnlyList<DpiStrategy> strats)
    {
        var regressed = new List<string>();
        foreach (var s in strats)
        {
            if (_store.Settings.PreviousDeepCheckErrors.TryGetValue(s.Id, out int prev) &&
                _store.Settings.DeepCheckResults.TryGetValue(s.Id, out var cur))
            {
                if (prev == 0 && cur.Errors >= 3)
                    regressed.Add(s.Name);
            }
        }

        if (regressed.Count > 0)
        {
            bool selectedAffected = regressed.Any(n => string.Equals(n, GetSelectedStrategy()?.Name, StringComparison.OrdinalIgnoreCase));
            string msg = selectedAffected
                ? $"Похоже, провайдер обновил ТСПУ — твой активный профиль ухудшился! Проверенных ухудшений: {regressed.Count}. Выбери зелёный профиль в списке."
                : $"Заметила смену ТСПУ: ухудшились профили ({regressed.Count}). Лучшие теперь сверху при сортировке!";
            MascotOverlayControl.NotifyMessage(msg, [MascotKnowledgeBase.GetById("tspu_dnr")!, MascotKnowledgeBase.GetById("strategies")!]);
        }
    }

    private async Task HandleWatchdogFallbackAsync()
    {
        if (!_isConnected || _store.Settings.Mode == ConnectionMode.Proxy) return;

        string currentId = _store.Settings.SelectedStrategyId;
        _watchdogTriedIds.Add(currentId);

        var next = GetAllAvailableStrategies()
            .Where(s => !_watchdogTriedIds.Contains(s.Id))
            .OrderBy(s => _store.Settings.DeepCheckResults.TryGetValue(s.Id, out var r) ? r.Errors : 99)
            .ThenBy(s => _store.Settings.DeepCheckResults.TryGetValue(s.Id, out var r) && r.AverageLatencyMs > 0 ? r.AverageLatencyMs : 9999)
            .FirstOrDefault();

        if (next is null)
        {
            _watchdogTriedIds.Clear();
            return;
        }

        _logger.Info($"DPI Watchdog: переключение на «{next.Name}» после серии сбоев.");
        _store.Settings.SelectedStrategyId = next.Id;
        _store.SaveSettings();
        RebuildStrategiesList();
        await DisconnectAsync();
        await ConnectAsync();
        MascotOverlayControl.NotifyMessage(
            $"Watchdog заметил сбой и переключил обход на «{next.Name}»!",
            [MascotKnowledgeBase.GetById("tspu_dnr")!, MascotKnowledgeBase.GetById("deep_check")!]);
    }

    #endregion

    private void StyleSegmentedButton(System.Windows.Controls.Button btn, bool selected)
    {
        btn.Background = selected ? (Brush)FindResource("MdPrimaryContainerBrush") : Brushes.Transparent;
        btn.Foreground = selected ? (Brush)FindResource("MdOnPrimaryContainerBrush") : (Brush)FindResource("MdOnSurfaceVariantBrush");
        btn.Template = CreateRoundedBtnTemplate();
    }

    private void StyleNavButton(System.Windows.Controls.Button btn, bool selected)
    {
        btn.Background = selected ? (Brush)FindResource("MdPrimaryContainerBrush") : Brushes.Transparent;
        btn.Foreground = selected ? (Brush)FindResource("MdOnPrimaryContainerBrush") : (Brush)FindResource("MdOnSurfaceVariantBrush");
    }

    private static ControlTemplate CreateRoundedBtnTemplate()
    {
        var template = new ControlTemplate(typeof(System.Windows.Controls.Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(cp);
        template.VisualTree = border;
        return template;
    }

    #endregion
}
