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
using Point = System.Windows.Point;
using Size = System.Windows.Size;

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
    private ReleaseUpdateInfo? _pendingUpdate;
    private string? _checkingStrategyId;

    private enum NavPage { Home = 0, Services = 1, Settings = 2 }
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

        _logger.IsEnabled = _store.Settings.EnableDiagnosticsLog;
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
        catch { }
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
        ShowTrafficSwitch.IsChecked = _store.Settings.ShowTrafficAnalytics;
        EnableLogSwitch.IsChecked = _store.Settings.EnableDiagnosticsLog;
        AutostartSwitch.IsChecked = TaskSchedulerService.IsAutostartEnabled();

        UpdateOptionalPanelsVisibility();
        UpdateModeButtons();
        UpdateIpSetButtons();
        UpdateThemeButtons();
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
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _ = Task.Run(async () =>
        {
            await SyncAllFromGitHubAsync(silent: true);
            await CheckReleaseUpdatesAsync();
        });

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

    private void RebuildStrategiesList()
    {
        _suppressSelectionEvents = true;
        StrategiesListBox.Items.Clear();

        if (_store.Settings.Mode == ConnectionMode.Smart && _subscription.State.HasProAccess)
        {
            foreach (var p in _subscription.DecryptedProStrategies)
                StrategiesListBox.Items.Add(CreateStrategyItem(p));
            foreach (var s in _freeStrategies)
                StrategiesListBox.Items.Add(CreateStrategyItem(s));
        }
        else
        {
            foreach (var s in _freeStrategies)
                StrategiesListBox.Items.Add(CreateStrategyItem(s));

            if (_subscription.State.HasProAccess)
            {
                foreach (var p in _subscription.DecryptedProStrategies)
                    StrategiesListBox.Items.Add(CreateStrategyItem(p));
            }
            else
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
        }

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

        return res.Severity switch
        {
            DeepCheckSeverity.Green => (new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)), Brushes.Transparent, $"0 ошибок из {res.TotalChecks}"),
            DeepCheckSeverity.Yellow => (new SolidColorBrush(Color.FromRgb(0xEA, 0xB3, 0x08)), Brushes.Transparent, $"{res.Errors} ош. из {res.TotalChecks}"),
            DeepCheckSeverity.Orange => (new SolidColorBrush(Color.FromRgb(0xF9, 0x73, 0x16)), Brushes.Transparent, $"{res.Errors} ош. из {res.TotalChecks}"),
            DeepCheckSeverity.Red => (new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)), Brushes.Transparent, $"{res.Errors} ош. из {res.TotalChecks}"),
            DeepCheckSeverity.Black => (new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x11)), (Brush)FindResource("MdBlackDotStrokeBrush"), $"{res.Errors} ош. из {res.TotalChecks}"),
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

        var selected = _proxies.FirstOrDefault(p => string.Equals(p.Id, _store.Settings.SelectedServerId, StringComparison.OrdinalIgnoreCase));
        if (selected is not null) return selected;

        var fallback = _proxies[0];
        if (!string.IsNullOrWhiteSpace(_store.Settings.SelectedServerId))
            _logger.Warn($"Прежний сервер удалён; выполнено автопереключение на {fallback.Name}.");

        _store.Settings.SelectedServerId = fallback.Id;
        _store.SaveSettings();
        return fallback;
    }

    private void RebuildHomeProxiesList()
    {
        bool hasPro = _subscription.State.HasProAccess;
        RefreshPingBtn.IsEnabled = hasPro;
        if (!hasPro) return;

        var activeProxy = GetOrFallbackProxyServer();
        _suppressSelectionEvents = true;
        HomeProxiesListBox.Items.Clear();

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

            if (activeProxy is not null && string.Equals(activeProxy.Id, srv.Id, StringComparison.OrdinalIgnoreCase))
                HomeProxiesListBox.SelectedItem = item;
        }

        _suppressSelectionEvents = false;
    }

    private async void HomeProxiesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        if (HomeProxiesListBox.SelectedItem is not ListBoxItem item || item.Tag is not ProxyServerEntry srv) return;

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
        RefreshPingBtn.Content = "...";
        try
        {
            var tasks = _proxies.Select(async s =>
            {
                int? ms = await LocalProxyServer.MeasureLatencyMsAsync(s);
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

    private sealed record ServiceGroupDef(string Id, string Title, string ModeBadge, string IconPathData, Func<string, bool> Matcher);

    private static readonly ServiceGroupDef[] KnownServiceGroups =
    [
        new("youtube", "YouTube", "DPI", "M3,6 C3,4.5 4.5,3 6,3 H14 C15.5,3 17,4.5 17,6 V14 C17,15.5 15.5,17 14,17 H6 C4.5,17 3,15.5 3,14 Z M8,7 L14,10 L8,13 Z",
            d => d.Contains("youtube") || d.Contains("youtu.be") || d.Contains("ytimg") || d.Contains("googlevideo") || d.Contains("ggpht") || d.Contains("google.ru") || d.Contains("gstatic")),
        new("discord", "Discord", "DPI", "M4,6 C7,4.5 13,4.5 16,6 L17,14 C14,16 12,15 10,15 C8,15 6,16 3,14 Z M7.5,10 A1,1 0 1,0 7.51,10 M12.5,10 A1,1 0 1,0 12.51,10",
            d => d.Contains("discord") || d == "dis.gd" || d.Contains("betterttv") || d.Contains("frankerfacez") || d.Contains("ffzap") || d.Contains("7tv")),
        new("x", "X (Twitter)", "DPI", "M4,4 L16,16 M16,4 L4,16",
            d => d == "x.com" || d.EndsWith(".x.com") || d.Contains("twitter") || d.Contains("twimg") || d == "t.co" || d.Contains("tweetdeck")),
        new("soundcloud", "SoundCloud", "DPI", "M3,13 A3,3 0 0,1 6,10 A4,4 0 0,1 14,9 A3,3 0 0,1 17,12 V14 H4 Z",
            d => d.Contains("soundcloud") || d.Contains("sndcdn")),
        new("cloudflare", "Cloudflare / ECH", "DPI", "M4,14 H15 A3,3 0 0,0 15,8 A4,4 0 0,0 7,7 A3,3 0 0,0 4,14 Z",
            d => d.Contains("cloudflare") || d.Contains("encryptedsni")),
        new("openai", "OpenAI / ChatGPT", "Proxy", "M10,3 L15,6 V14 L10,17 L5,14 V6 Z M10,7 A3,3 0 1,0 10,13 A3,3 0 1,0 10,7",
            d => d.Contains("openai") || d.Contains("chatgpt") || d.Contains("oaistatic") || d.Contains("oaiusercontent")),
        new("claude", "Claude / Anthropic", "Proxy", "M10,3 L17,16 H13 L10,10 L7,16 H3 Z",
            d => d.Contains("claude") || d.Contains("anthropic")),
        new("spotify", "Spotify", "Proxy", "M10,2 A8,8 0 1,0 10,18 A8,8 0 1,0 10,2 M6,8 C9,7 12,7.5 14.5,9 M6.5,11 C9,10.2 11.5,10.6 13.5,11.8",
            d => d.Contains("spotify") || d.Contains("scdn.co")),
        new("instagram", "Instagram / Threads", "Proxy", "M4,4 H16 V16 H4 Z M10,7 A3,3 0 1,0 10,13 A3,3 0 1,0 10,7 M14,6 V6.1",
            d => d.Contains("instagram") || d.Contains("threads.net")),
        new("ai_media", "Notion, AI и Медиа", "Proxy", "M4,4 H16 V16 H4 Z M7,8 H13 M7,12 H11",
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
            removablePath: AppPaths.CustomDpiDomainsPath));

        ServicesCardsPanel.Children.Add(BuildServiceAccordionCard(
            id: "user-proxy",
            title: "Пользовательские ссылки (Proxy)",
            badge: "Proxy · Свои",
            iconData: "M10,2 A8,8 0 1,0 10,18 A8,8 0 1,0 10,2 M6,10 H14 M10,6 V14",
            domains: userProxy,
            removablePath: AppPaths.CustomProxyDomainsPath));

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
                removablePath: null));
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
                removablePath: null));
        }
    }

    private Border BuildServiceAccordionCard(
        string id,
        string title,
        string badge,
        string iconData,
        List<string> domains,
        string? removablePath)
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
        iconBox.Child = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(iconData),
            Stroke = (Brush)FindResource("MdOnPrimaryContainerBrush"),
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform
        };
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
            _pacServer.UpdatePacScript(_proxyServer.ListenPort, srv?.Host);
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
            string installDir = System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
            GitHubSyncService.LaunchSilentUpdate(setupPath, installDir);
            _isClosingConfirmed = true;
            Close();
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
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
        RebuildHomeProxiesList();
        UpdateSubscriptionUi();
        UpdateModeButtons();
        UpdateHomeModeLayout();

        ShowThankYouEnvelope(outcome.ThankYouCustomMessage);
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
        _store.Settings.ShowTrafficAnalytics = ShowTrafficSwitch.IsChecked == true;
        _store.Settings.EnableDiagnosticsLog = EnableLogSwitch.IsChecked == true;
        _store.SaveSettings();

        _logger.IsEnabled = _store.Settings.EnableDiagnosticsLog;
        if (!_store.Settings.EnableDiagnosticsLog)
            _logger.Clear();

        UpdateOptionalPanelsVisibility();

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

    private void UpdateOptionalPanelsVisibility()
    {
        AnalyticsCard.Visibility = _store.Settings.ShowTrafficAnalytics ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsCard.Visibility = _store.Settings.EnableDiagnosticsLog ? Visibility.Visible : Visibility.Collapsed;
        AnalyticsExpandedCharts.Visibility = _store.Settings.ShowTrafficAnalytics && WindowState == WindowState.Maximized
            ? Visibility.Visible
            : Visibility.Collapsed;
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
        RebuildHomeProxiesList();
        RebuildServicesView();
        UpdateModeButtons();
        UpdateIpSetButtons();
        RefreshAnalyticsUi();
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
        _analytics.Tick(_store.Settings.Mode, _isConnected, _store.Settings.ShowTrafficAnalytics);
        if (_isConnected)
            SessionTimerText.Text = AnalyticsService.FormatDuration(_analytics.CurrentSessionDuration);

        if (_activePage == NavPage.Settings && _store.Settings.ShowTrafficAnalytics)
            RefreshAnalyticsUi();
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
        ServicesView.Visibility = page == NavPage.Services ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = page == NavPage.Settings ? Visibility.Visible : Visibility.Collapsed;

        StyleNavButton(NavHomeBtn, page == NavPage.Home);
        StyleNavButton(NavServicesBtn, page == NavPage.Services);
        StyleNavButton(NavSettingsBtn, page == NavPage.Settings);

        if (page == NavPage.Services)
            RebuildServicesView();
        else if (page == NavPage.Settings)
            RefreshAnalyticsUi();

        if (SystemParameters.ClientAreaAnimation)
        {
            UIElement activeEl = page switch
            {
                NavPage.Services => ServicesView,
                NavPage.Settings => SettingsView,
                _ => HomeView
            };
            TranslateTransform activeTrans = page switch
            {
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
