using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using ouRoute.App.Services;
using ouRoute.Shared.Crypto;
using ouRoute.Shared.Models;
using ouRoute.Shared.Services;
using Forms = System.Windows.Forms;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;

namespace ouRoute.App;

public partial class MainWindow : Window
{
    private readonly AppLogger _logger;
    private readonly SettingsStore _store;
    private readonly CoreEngineService _engine;
    private readonly LocalProxyServer _proxyServer;
    private readonly PacServerService _pacServer;
    private readonly SubscriptionService _subscription;
    private readonly GitHubSyncService _syncService;
    private readonly DeepCheckService _deepCheckService;
    private readonly AnalyticsService _analytics;
    private readonly DispatcherTimer _tickTimer;
    private readonly bool _startedFromAutostart;

    private Forms.NotifyIcon? _trayIcon;
    private List<DpiStrategy> _freeStrategies = [];
    private List<ProxyServerEntry> _proxies = [];
    private readonly Dictionary<string, int?> _proxyLatencies = new(StringComparer.OrdinalIgnoreCase);

    private bool _isConnected;
    private bool _isBusyConnecting;
    private bool _isRailExpanded;
    private bool _isClosingConfirmed;
    private int _selectedCustomListTab;
    private int _buySelectedDays = 30;
    private bool _suppressSelectionEvents;
    private CancellationTokenSource? _deepCheckCts;
    private ReleaseUpdateInfo? _pendingUpdate;

    private enum NavPage { Home = 0, Proxies = 1, Settings = 2 }
    private NavPage _activePage = NavPage.Home;

    public MainWindow(
        AppLogger logger,
        SettingsStore store,
        CoreEngineService engine,
        LocalProxyServer proxyServer,
        PacServerService pacServer,
        bool startedFromAutostart)
    {
        _logger = logger;
        _store = store;
        _engine = engine;
        _proxyServer = proxyServer;
        _pacServer = pacServer;
        _startedFromAutostart = startedFromAutostart;

        _subscription = new SubscriptionService(_logger, _store);
        _syncService = new GitHubSyncService(_logger, _store);
        _deepCheckService = new DeepCheckService(_logger, _engine, _store);
        _analytics = new AnalyticsService(_store, _proxyServer);

        InitializeComponent();

        _logger.Updated += () => Dispatcher.BeginInvoke(RefreshDiagnosticsText);
        _engine.ProcessExitedUnexpectedly += msg => Dispatcher.BeginInvoke(() =>
        {
            _logger.Error(msg);
            if (_isConnected)
                _ = DisconnectAsync(unexpected: true);
        });

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _tickTimer.Tick += (_, _) => OnAnalyticsTick();
        _tickTimer.Start();

        SourceInitialized += (_, _) => ThemeService.ApplyTheme(_store.Settings.Theme, this);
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
            Icon? icon = stream is not null ? new Icon(stream) : SystemIcons.Shield;

            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Открыть ouRoute", null, (_, _) => Dispatcher.Invoke(RestoreFromTrayOrActivate));
            menu.Items.Add("Остановить и выйти", null, (_, _) => Dispatcher.Invoke(() =>
            {
                _ = DisconnectAsync();
                _isClosingConfirmed = true;
                Close();
            }));

            _trayIcon = new Forms.NotifyIcon
            {
                Icon = icon,
                Text = "ouRoute — by ouForge",
                Visible = true,
                ContextMenuStrip = menu
            };
            _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTrayOrActivate);
        }
        catch
        {
            // Non-fatal if tray initialization fails
        }
    }

    private void LoadInitialUiState()
    {
        _freeStrategies = _syncService.LoadFreeStrategies();
        _subscription.RefreshClockAndExpiration();
        _proxies = _subscription.DecryptedProxies.ToList();

        RidValueText.Text = _subscription.CurrentRid;
        GameFilterSwitch.IsChecked = _store.Settings.GameFilterEnabled;
        ProxyAllSwitch.IsChecked = _store.Settings.ProxyAllBrowserTraffic;
        StartMinimizedSwitch.IsChecked = _store.Settings.StartMinimizedToTray;
        AutostartSwitch.IsChecked = TaskSchedulerService.IsAutostartEnabled();

        UpdateModeButtons();
        UpdateIpSetButtons();
        UpdateThemeButtons();
        UpdateSubscriptionUi();
        LoadCustomListTab(0);
        RebuildStrategiesList();
        RebuildProxiesList();
        RefreshListsFooter();
        RefreshAnalyticsUi();
        SelectNavPage(NavPage.Home);
        UpdateBuyPricePreview();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // Background sync + release check
        _ = Task.Run(async () =>
        {
            await SyncAllFromGitHubAsync(silent: true);
            await CheckReleaseUpdatesAsync();
        });

        // Auto-reconnect on Windows autostart if bypass was active before shutdown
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

        ProxyServerEntry? selectedProxy = null;
        if (mode is ConnectionMode.Proxy or ConnectionMode.Smart)
        {
            selectedProxy = GetOrFallbackProxyServer();
            if (selectedProxy is null)
            {
                System.Windows.MessageBox.Show("Список прокси-серверов пуст. Нажмите «Обновить» на главной.", "ouRoute", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        _isBusyConnecting = true;
        UpdateHeroVisualState("Подключение...", "Запуск сервисов обхода", active: false, busy: true);

        try
        {
            if (mode is ConnectionMode.Proxy or ConnectionMode.Smart)
            {
                _proxyServer.Start(selectedProxy!);
                _pacServer.StartAndApplyPac(_proxyServer.ListenPort, selectedProxy!.Host);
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

            // Trigger deferred Pro start ONLY after confirmed HTTP success on Pro features
            if (_subscription.State.Status == SubscriptionStatus.PendingActivation &&
                (mode is ConnectionMode.Proxy or ConnectionMode.Smart || strategy?.IsPro == true))
            {
                _ = Task.Run(async () =>
                {
                    int? proxyPort = mode is ConnectionMode.Proxy or ConnectionMode.Smart ? _proxyServer.ListenPort : null;
                    bool confirmed = await _deepCheckService.ConfirmLiveHttpTrafficAsync(proxyPort, CancellationToken.None);
                    if (confirmed && _subscription.TryStartDeferredCountdown())
                        Dispatcher.Invoke(UpdateSubscriptionUi);
                });
            }
        }
        catch (Exception ex)
        {
            _logger.Error($"Ошибка запуска: {ex.Message}");
            _engine.Stop();
            _pacServer.StopAndRestorePac();
            _proxyServer.Stop();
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
        _pacServer.StopAndRestorePac();
        _proxyServer.Stop();
        _analytics.EndSession();

        _isConnected = false;
        if (!unexpected)
        {
            _store.Settings.WasBypassActiveBeforeShutdown = false;
            _store.SaveSettings();
        }

        UpdateHeroVisualState("Отключено", unexpected ? "Соединение прервано" : "Готов к запуску обхода", active: false, busy: false);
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

    #region Strategies & Modes

    private IReadOnlyList<DpiStrategy> GetAllAvailableStrategies()
    {
        if (_subscription.State.HasProAccess && _subscription.DecryptedProStrategies.Count > 0)
            return _freeStrategies.Concat(_subscription.DecryptedProStrategies).ToList();
        return _freeStrategies;
    }

    private DpiStrategy? GetSelectedStrategy()
    {
        var all = GetAllAvailableStrategies();
        return all.FirstOrDefault(s => string.Equals(s.Id, _store.Settings.SelectedStrategyId, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault();
    }

    private void RebuildStrategiesList()
    {
        _suppressSelectionEvents = true;
        StrategiesListBox.Items.Clear();

        foreach (var s in _freeStrategies)
            StrategiesListBox.Items.Add(CreateStrategyItem(s));

        if (_subscription.State.HasProAccess)
        {
            foreach (var p in _subscription.DecryptedProStrategies)
                StrategiesListBox.Items.Add(CreateStrategyItem(p));
        }
        else
        {
            // Locked Pro entry item
            var lockedItem = new ListBoxItem { Tag = "LOCKED_PRO", Cursor = System.Windows.Input.Cursors.Hand };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = "Эксклюзивные Pro-стратегии",
                FontSize = 12.5,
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

        // Restore selection
        foreach (ListBoxItem item in StrategiesListBox.Items)
        {
            if (item.Tag is DpiStrategy strat && string.Equals(strat.Id, _store.Settings.SelectedStrategyId, StringComparison.OrdinalIgnoreCase))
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

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Colored Deep Check Indicator Dot
        _store.Settings.DeepCheckResults.TryGetValue(strat.Id, out var checkRes);
        var (dotFill, dotStroke, dotTip) = GetDeepCheckVisual(checkRes);

        var dot = new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = dotFill,
            Stroke = dotStroke,
            StrokeThickness = 1,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = dotTip
        };
        Grid.SetColumn(dot, 0);
        grid.Children.Add(dot);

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
                Text = checkRes.Errors == 0 ? "0 ошибок" : $"{checkRes.Errors} ош. из {checkRes.TotalChecks}",
                FontSize = 11,
                Foreground = (Brush)FindResource("MdOnSurfaceVariantBrush")
            });
        }
        Grid.SetColumn(titleStack, 1);
        grid.Children.Add(titleStack);

        if (strat.IsPro)
        {
            var proBadge = new Border
            {
                Background = (Brush)FindResource("MdPrimaryContainerBrush"),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(8, 0, 0, 0),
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
            grid.Children.Add(proBadge);
        }

        item.ToolTip = string.IsNullOrWhiteSpace(strat.Description) ? dotTip : $"{strat.Description}\n{dotTip}";
        item.Content = grid;
        return item;
    }

    private (Brush Fill, Brush Stroke, string Tooltip) GetDeepCheckVisual(DeepCheckResult? res)
    {
        if (res is null)
            return ((Brush)FindResource("MdMutedBrush"), Brushes.Transparent, "Глубокая проверка ещё не запускалась");

        return res.Severity switch
        {
            DeepCheckSeverity.Green => (new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)), Brushes.Transparent, $"0 ошибок из {res.TotalChecks}"),
            DeepCheckSeverity.Yellow => (new SolidColorBrush(Color.FromRgb(0xEA, 0xB3, 0x08)), Brushes.Transparent, $"{res.Errors} ош. из {res.TotalChecks}"),
            DeepCheckSeverity.Orange => (new SolidColorBrush(Color.FromRgb(0xF9, 0x73, 0x16)), Brushes.Transparent, $"{res.Errors} ош. из {res.TotalChecks}"),
            DeepCheckSeverity.Red => (new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)), Brushes.Transparent, $"{res.Errors} ош. из {res.TotalChecks}"),
            DeepCheckSeverity.Black => (new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x11)), (Brush)FindResource("MdBlackDotStrokeBrush"), $"{res.Errors} ош. из {res.TotalChecks}"),
            _ => ((Brush)FindResource("MdMutedBrush"), Brushes.Transparent, "Не проверено")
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

    #endregion

    #region Proxies

    private ProxyServerEntry? GetOrFallbackProxyServer()
    {
        if (_proxies.Count == 0) return null;

        var selected = _proxies.FirstOrDefault(p => string.Equals(p.Id, _store.Settings.SelectedServerId, StringComparison.OrdinalIgnoreCase));
        if (selected is not null) return selected;

        // Auto-switch to first available if previous server was removed from proxies.enc
        var fallback = _proxies[0];
        if (!string.IsNullOrWhiteSpace(_store.Settings.SelectedServerId))
            _logger.Warn($"Прежний сервер ({_store.Settings.SelectedServerId}) удалён на сервере; выполнено автопереключение на {fallback.Name}.");

        _store.Settings.SelectedServerId = fallback.Id;
        _store.SaveSettings();
        return fallback;
    }

    private void RebuildProxiesList()
    {
        bool hasPro = _subscription.State.HasProAccess;
        ProxiesLockedCard.Visibility = hasPro ? Visibility.Collapsed : Visibility.Visible;
        ProxiesListBox.Visibility = hasPro ? Visibility.Visible : Visibility.Collapsed;
        RefreshPingBtn.IsEnabled = hasPro;

        if (!hasPro) return;

        var activeProxy = GetOrFallbackProxyServer();
        _suppressSelectionEvents = true;
        ProxiesListBox.Items.Clear();

        foreach (var srv in _proxies)
        {
            var item = new ListBoxItem { Tag = srv, Cursor = System.Windows.Input.Cursors.Hand };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel();
            left.Children.Add(new TextBlock
            {
                Text = srv.Name,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("MdOnSurfaceBrush")
            });
            left.Children.Add(new TextBlock
            {
                Text = $"{srv.PrimaryProtocolLabel} · {srv.EndpointSummary}",
                FontSize = 11.5,
                Foreground = (Brush)FindResource("MdOnSurfaceVariantBrush"),
                Margin = new Thickness(0, 2, 0, 0)
            });
            grid.Children.Add(left);

            _proxyLatencies.TryGetValue(srv.Id, out int? ms);
            var pingText = new TextBlock
            {
                Text = ms.HasValue ? $"{ms.Value} мс" : "—",
                FontSize = 12.5,
                FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"),
                Foreground = ms.HasValue ? (Brush)FindResource("MdSuccessBrush") : (Brush)FindResource("MdMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(pingText, 1);
            grid.Children.Add(pingText);

            item.Content = grid;
            ProxiesListBox.Items.Add(item);

            if (activeProxy is not null && string.Equals(activeProxy.Id, srv.Id, StringComparison.OrdinalIgnoreCase))
                ProxiesListBox.SelectedItem = item;
        }

        _suppressSelectionEvents = false;
    }

    private async void ProxiesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        if (ProxiesListBox.SelectedItem is not ListBoxItem item || item.Tag is not ProxyServerEntry srv) return;

        _store.Settings.SelectedServerId = srv.Id;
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
        RefreshPingBtn.Content = "Проверка...";
        try
        {
            var tasks = _proxies.Select(async s =>
            {
                int? ms = await LocalProxyServer.MeasureLatencyMsAsync(s);
                _proxyLatencies[s.Id] = ms;
            });
            await Task.WhenAll(tasks);
            RebuildProxiesList();
        }
        finally
        {
            RefreshPingBtn.IsEnabled = _subscription.State.HasProAccess;
            RefreshPingBtn.Content = "Обновить пинг";
        }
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

        bool wasConnected = _isConnected;
        if (wasConnected) await DisconnectAsync();

        _deepCheckCts = new CancellationTokenSource();
        AutoSelectBtn.Content = "Стоп";
        UpdateHeroVisualState("Автоподбор...", "Поиск рабочего профиля", active: false, busy: true);

        try
        {
            var progress = new Progress<DeepCheckProgress>(p =>
            {
                UpdateHeroVisualState("Автоподбор...", $"{p.CompletedProfiles + 1}/{p.TotalProfiles}: {p.CurrentProfileName}", false, true);
            });

            var best = await _deepCheckService.RunQuickAutoSelectAsync(GetAllAvailableStrategies(), progress, _deepCheckCts.Token);
            if (best is not null)
            {
                _store.Settings.SelectedStrategyId = best.Id;
                _store.SaveSettings();
                RebuildStrategiesList();
                await ConnectAsync();
            }
            else
            {
                UpdateHeroVisualState("Отключено", "Рабочий профиль не найден", false, false);
            }
        }
        catch (OperationCanceledException)
        {
            UpdateHeroVisualState("Отключено", "Автоподбор отменён", false, false);
        }
        finally
        {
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
                if (p.LatestResult is not null)
                    RebuildStrategiesList();
            });

            await _deepCheckService.RunDeepCheckAsync(strats, progress, _deepCheckCts.Token);
            DeepCheckStatusText.Text = $"Проверка завершена ({strats.Count} профилей)";
            RebuildStrategiesList();
        }
        catch (OperationCanceledException)
        {
            DeepCheckStatusText.Text = "Проверка отменена";
        }
        finally
        {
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
        var (_, netUtc) = await _syncService.SyncAllAsync();
        Dispatcher.Invoke(() =>
        {
            _freeStrategies = _syncService.LoadFreeStrategies();
            _subscription.RefreshClockAndExpiration(netUtc);
            _proxies = _subscription.DecryptedProxies.ToList();

            GetOrFallbackProxyServer();
            RebuildStrategiesList();
            RebuildProxiesList();
            UpdateSubscriptionUi();
            UpdateModeButtons();
            RefreshListsFooter();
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
        string currentVer = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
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
            tb.Text = "Скачивание 0%...";

        try
        {
            var progress = new Progress<double>(p =>
            {
                if (UpdateBannerButton.Template.FindName("UpdateBannerText", UpdateBannerButton) is TextBlock t)
                    t.Text = $"Скачивание {(int)(p * 100)}%...";
            });

            string setupPath = await _syncService.DownloadInstallerToTempAsync(_pendingUpdate.DownloadUrl, progress);
            await DisconnectAsync();
            GitHubSyncService.LaunchSilentUpdate(setupPath, AppContext.BaseDirectory);
            _isClosingConfirmed = true;
            Close();
        }
        catch (Exception ex)
        {
            _logger.Error($"Ошибка обновления: {ex.Message}");
            UpdateBannerButton.IsEnabled = true;
            if (UpdateBannerButton.Template.FindName("UpdateBannerText", UpdateBannerButton) is TextBlock t)
                t.Text = $"Нажмите для обновления ({_pendingUpdate.TagVersion})";
        }
    }

    #endregion

    #region Subscription, Buy Pro, Key Activation, Thank-You Envelope

    private void UpdateSubscriptionUi()
    {
        var sub = _subscription.State;
        if (sub.ClockTamperDetected)
        {
            SubTitleText.Text = "Проблема с системным временем";
            SubDetailText.Text = "Обнаружен перевод часов назад. Синхронизируйте время Windows и нажмите «Обновить» на главной.";
            SubBuyBtn.Visibility = Visibility.Visible;
            SubActivateBtn.Visibility = Visibility.Visible;
            return;
        }

        switch (sub.Status)
        {
            case SubscriptionStatus.PendingActivation:
                SubTitleText.Text = $"Pro активирован ({sub.DurationDays} дн.)";
                SubDetailText.Text = "Отсчёт начнётся после первого подключения";
                SubBuyBtn.Visibility = Visibility.Collapsed;
                SubActivateBtn.Visibility = Visibility.Visible;
                break;

            case SubscriptionStatus.Active:
                int left = sub.GetRemainingDays(DateTimeOffset.UtcNow);
                SubTitleText.Text = "Pro активен";
                SubDetailText.Text = $"Осталось {left} дн. (до {sub.ExpiresAtUtc?.LocalDateTime:dd.MM.yyyy})";
                SubBuyBtn.Visibility = Visibility.Collapsed;
                SubActivateBtn.Visibility = Visibility.Visible;
                break;

            default:
                SubTitleText.Text = "Подписка ouRoute Pro";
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

    private void SubmitActivateKey_Click(object sender, RoutedEventArgs e)
    {
        var outcome = _subscription.ActivateKey(ActivateKeyTextBox.Text);
        if (!outcome.Success)
        {
            ActivateKeyErrorText.Text = outcome.ErrorMessage;
            ActivateKeyErrorText.Visibility = Visibility.Visible;
            return;
        }

        ActivateKeyOverlay.Visibility = Visibility.Collapsed;
        _proxies = _subscription.DecryptedProxies.ToList();
        RebuildStrategiesList();
        RebuildProxiesList();
        UpdateSubscriptionUi();
        UpdateModeButtons();

        ShowThankYouEnvelope(outcome.ThankYouCustomMessage);
    }

    private void ShowThankYouEnvelope(string? customMessage)
    {
        EnvelopeBodyText.Text = string.IsNullOrWhiteSpace(customMessage)
            ? LicenseCodec.DefaultThankYouBody
            : customMessage;

        EnvelopeFlapScaleY.ScaleY = 1;
        LetterSlideY.Y = 56;
        EnvelopeLetterCard.Opacity = 0;
        ThankYouEnvelopeOverlay.Opacity = 0;
        ThankYouEnvelopeOverlay.Visibility = Visibility.Visible;

        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240));
        ThankYouEnvelopeOverlay.BeginAnimation(OpacityProperty, fadeIn);

        var flapAnim = new DoubleAnimation(1, -0.85, TimeSpan.FromMilliseconds(360))
        {
            BeginTime = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        EnvelopeFlapScaleY.BeginAnimation(ScaleTransform.ScaleYProperty, flapAnim);

        var slideAnim = new DoubleAnimation(56, 0, TimeSpan.FromMilliseconds(400))
        {
            BeginTime = TimeSpan.FromMilliseconds(420),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        LetterSlideY.BeginAnimation(TranslateTransform.YProperty, slideAnim);

        var cardFade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320))
        {
            BeginTime = TimeSpan.FromMilliseconds(420)
        };
        EnvelopeLetterCard.BeginAnimation(OpacityProperty, cardFade);
    }

    private void CloseEnvelopeOverlay_Click(object sender, RoutedEventArgs e)
    {
        ThankYouEnvelopeOverlay.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region Settings, Custom Lists, Analytics & Diagnostics

    private async void SettingSwitch_Changed(object sender, RoutedEventArgs e)
    {
        _store.Settings.GameFilterEnabled = GameFilterSwitch.IsChecked == true;
        _store.Settings.ProxyAllBrowserTraffic = ProxyAllSwitch.IsChecked == true;
        _store.Settings.StartMinimizedToTray = StartMinimizedSwitch.IsChecked == true;
        _store.SaveSettings();

        if (_isConnected && sender == ProxyAllSwitch && _store.Settings.Mode is ConnectionMode.Proxy or ConnectionMode.Smart)
        {
            var srv = GetOrFallbackProxyServer();
            _pacServer.UpdatePacScript(_proxyServer.ListenPort, srv?.Host);
        }
        else if (_isConnected && sender == GameFilterSwitch && _store.Settings.Mode is ConnectionMode.Dpi or ConnectionMode.Smart)
        {
            await DisconnectAsync();
            await ConnectAsync();
        }
    }

    private void AutostartSwitch_Click(object sender, RoutedEventArgs e)
    {
        bool target = AutostartSwitch.IsChecked == true;
        if (!TaskSchedulerService.SetAutostart(target))
        {
            AutostartSwitch.IsChecked = TaskSchedulerService.IsAutostartEnabled();
            _logger.Warn("Не удалось изменить задачу автозапуска в Планировщике задач.");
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
        ThemeService.ApplyTheme(_store.Settings.Theme, this);
        UpdateThemeButtons();
        RebuildStrategiesList();
        RebuildProxiesList();
        UpdateModeButtons();
        UpdateIpSetButtons();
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

        if (_isConnected && _selectedCustomListTab == 1 && _store.Settings.Mode is ConnectionMode.Proxy or ConnectionMode.Smart)
        {
            var srv = GetOrFallbackProxyServer();
            _pacServer.UpdatePacScript(_proxyServer.ListenPort, srv?.Host);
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
        _analytics.Tick(_store.Settings.Mode, _isConnected);
        if (_isConnected)
            SessionTimerText.Text = AnalyticsService.FormatDuration(_analytics.CurrentSessionDuration);

        if (_activePage == NavPage.Settings)
            RefreshAnalyticsUi();
    }

    private void RefreshAnalyticsUi()
    {
        StatSessionTimeText.Text = AnalyticsService.FormatDuration(_analytics.CurrentSessionDuration);
        StatTotalTimeText.Text = AnalyticsService.FormatDuration(TimeSpan.FromSeconds(_store.Analytics.TotalConnectedSeconds));
        StatRxText.Text = AnalyticsService.FormatBytes(_store.Analytics.TotalBytesReceived);
        StatTxText.Text = AnalyticsService.FormatBytes(_store.Analytics.TotalBytesSent);
        StatConnsText.Text = _store.Analytics.TotalBypassedConnections.ToString();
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
        ProxiesView.Visibility = page == NavPage.Proxies ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = page == NavPage.Settings ? Visibility.Visible : Visibility.Collapsed;

        StyleNavButton(NavHomeBtn, page == NavPage.Home);
        StyleNavButton(NavProxyBtn, page == NavPage.Proxies);
        StyleNavButton(NavSettingsBtn, page == NavPage.Settings);

        if (page == NavPage.Settings)
            RefreshAnalyticsUi();

        if (SystemParameters.ClientAreaAnimation)
        {
            UIElement activeEl = page switch
            {
                NavPage.Proxies => ProxiesView,
                NavPage.Settings => SettingsView,
                _ => HomeView
            };
            TranslateTransform activeTrans = page switch
            {
                NavPage.Proxies => ProxiesViewTrans,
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
        NavProxyLabel.Visibility = vis;
        NavSettingsLabel.Visibility = vis;

        var anim = new DoubleAnimation(targetWidth, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        NavRail.BeginAnimation(WidthProperty, anim);
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;
        if (maximized)
        {
            HomeRightCol.Width = new GridLength(1.15, GridUnitType.Star);
            Grid.SetColumn(HomeStrategiesCard, 1);
            Grid.SetRow(HomeStrategiesCard, 0);
            Grid.SetRowSpan(HomeStrategiesCard, 2);
            HomeStrategiesCard.Margin = new Thickness(14, 0, 0, 0);

            Grid.SetColumn(HomeFooterBar, 1);
            Grid.SetRow(HomeFooterBar, 2);
            HomeFooterBar.Margin = new Thickness(14, 10, 0, 0);
            MaximizeButton.ToolTip = "Восстановить";
        }
        else
        {
            HomeRightCol.Width = new GridLength(0);
            Grid.SetColumn(HomeStrategiesCard, 0);
            Grid.SetRow(HomeStrategiesCard, 1);
            Grid.SetRowSpan(HomeStrategiesCard, 1);
            HomeStrategiesCard.Margin = new Thickness(0, 12, 0, 0);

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
            _tickTimer.Stop();
            _trayIcon?.Dispose();
            ((App)System.Windows.Application.Current).EmergencyCleanup();
            return;
        }

        e.Cancel = true;
        ExitConfirmMessage.Text = _isConnected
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
        await DisconnectAsync();
        _isClosingConfirmed = true;
        Close();
    }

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
