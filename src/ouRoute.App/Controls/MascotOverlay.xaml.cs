using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using ouRoute.App.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace ouRoute.App.Controls;

public partial class MascotOverlay : System.Windows.Controls.UserControl
{
    public enum MascotMood { Idle, Bored, Sleeping, Talking, RemoteAction, RoyalCelebrate }

    private const double DragThresholdPx = 6.0;
    private const double MascotW = 96.0;
    private const double MascotH = 116.0;
    private const double BoredDelaySec = 35.0;
    private const double SleepDelaySec = 135.0;

    private readonly DispatcherTimer _stateTimer;
    private readonly DispatcherTimer _typeTimer;
    private readonly Random _rng = new();

    private bool _enabled = true;
    private bool _isPro;
    private bool _isChatOpen;
    private bool _hasGreeted;
    private bool _isRunningCommand;

    private bool _pointerDown;
    private bool _isDragging;
    private Point _dragStartInRoot;
    private double _dragStartLeft;
    private double _dragStartTop;
    private double _lastDragX;

    private MascotMood _mood = MascotMood.Idle;
    private DateTimeOffset _lastActivityUtc = DateTimeOffset.UtcNow;
    private int _talkAnimVariant;
    private int _idleQuirkTicks;
    private bool _boredAlt;
    private bool _sleepHeadLeft = true;
    private double _preSleepHostLeft = -1;
    private double _preSleepHostTop = -1;
    private int _hoverHeartCooldownTicks;

    private string _fullTypingText = string.Empty;
    private int _typingIndex;
    private TextBlock? _typingTextBlock;
    private IReadOnlyList<MascotTopic> _pendingRelatedTopics = [];
    private string? _queuedNotificationText;
    private IReadOnlyList<MascotTopic>? _queuedNotificationRelated;

    private Action<double, double>? _savePosition;
    private Func<Task<string>>? _cmdReliable;
    private Func<Task<string>>? _cmdAllInOne;
    private Func<Task<string>>? _cmdDeepCheck;
    private Func<Task<string>>? _cmdRestartCore;
    private Func<Task<string>>? _cmdCheckAccess;

    public bool IsChatOpen => _isChatOpen;

    public MascotOverlay()
    {
        InitializeComponent();

        _stateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _stateTimer.Tick += OnStateTick;

        _typeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _typeTimer.Tick += OnTypeTick;

        Loaded += (_, _) =>
        {
            StyleTabButtons(chatSelected: true);
            if (_enabled)
            {
                EnsureValidPosition();
                ApplyMoodVisual(MascotMood.Idle);
                if (!_stateTimer.IsEnabled)
                    _stateTimer.Start();
            }
        };
    }

    public void Configure(
        bool enabled,
        bool isPro,
        double savedX,
        double savedY,
        Action<double, double> savePosition,
        Func<Task<string>> cmdReliable,
        Func<Task<string>> cmdAllInOne,
        Func<Task<string>> cmdDeepCheck,
        Func<Task<string>> cmdRestartCore,
        Func<Task<string>> cmdCheckAccess)
    {
        _savePosition = savePosition;
        _cmdReliable = cmdReliable;
        _cmdAllInOne = cmdAllInOne;
        _cmdDeepCheck = cmdDeepCheck;
        _cmdRestartCore = cmdRestartCore;
        _cmdCheckAccess = cmdCheckAccess;

        SetProStatus(isPro);
        ApplyInitialPosition(savedX, savedY);
        SetEnabled(enabled);
    }

    public void SetProStatus(bool isPro)
    {
        _isPro = isPro;
        ProCrown.Visibility = isPro ? Visibility.Visible : Visibility.Collapsed;
        ChatProBadge.Visibility = isPro ? Visibility.Visible : Visibility.Collapsed;
        if (!isPro)
            ProSparklesCanvas.Children.Clear();
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (!enabled)
        {
            CloseChat();
            StopAllTimersAndAnimations();
            Visibility = Visibility.Collapsed;
            return;
        }

        Visibility = Visibility.Visible;
        EnsureValidPosition();
        _lastActivityUtc = DateTimeOffset.UtcNow;
        ApplyMoodVisual(MascotMood.Idle);
        if (!_stateTimer.IsEnabled)
            _stateTimer.Start();
    }

    public void StopAllTimersAndAnimations()
    {
        _stateTimer.Stop();
        _typeTimer.Stop();
        _typingTextBlock = null;
        RigScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        RigScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        RigRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        RigTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        RigTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        CrownScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        CrownScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ShadowScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ShadowScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        RemoteProp.BeginAnimation(OpacityProperty, null);
        RemoteTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        RemoteRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        RemoteScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        RemoteScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        BoredBubble.BeginAnimation(OpacityProperty, null);
        SleepPillow.BeginAnimation(OpacityProperty, null);
        SleepPillow.Visibility = Visibility.Collapsed;
        SleepBlanket.BeginAnimation(OpacityProperty, null);
        SleepBlanket.Visibility = Visibility.Collapsed;
        MascotHost.BeginAnimation(Canvas.LeftProperty, null);
        MascotHost.BeginAnimation(Canvas.TopProperty, null);
        SleepZzzCanvas.Children.Clear();
        TalkWavesCanvas.Children.Clear();
        ProSparklesCanvas.Children.Clear();
        SignalWaveCanvas.Children.Clear();
    }

    public void NotifyActivity()
    {
        if (!_enabled) return;
        _lastActivityUtc = DateTimeOffset.UtcNow;
        if (_mood is MascotMood.Bored or MascotMood.Sleeping)
            ApplyMoodVisual(MascotMood.Idle);
    }

    /// <summary>
    /// Animates mascot aiming a tiny pixel remote control toward the Connect button and firing waves.
    /// </summary>
    public void TriggerRemotePress(Point buttonCenterInRoot, bool isActivating)
    {
        if (!_enabled || !IsLoaded) return;
        NotifyActivity();

        double mLeft = Canvas.GetLeft(MascotHost);
        double mTop = Canvas.GetTop(MascotHost);
        if (double.IsNaN(mLeft) || double.IsNaN(mTop)) return;

        double mCx = mLeft + MascotW / 2.0;
        double mCy = mTop + MascotH / 2.0;
        bool targetIsLeft = buttonCenterInRoot.X < mCx;

        // Turn mascot toward the Connect button with crouch anticipation
        double faceSign = targetIsLeft ? -1.0 : 1.0;
        double aimAngle = Math.Clamp(Math.Atan2(buttonCenterInRoot.Y - mCy, Math.Abs(buttonCenterInRoot.X - mCx)) * 180.0 / Math.PI, -42, 32);

        _mood = MascotMood.RemoteAction;
        HideSleepPropsSmoothly();
        BoredBubble.Visibility = Visibility.Collapsed;
        SleepZzzCanvas.Visibility = Visibility.Collapsed;

        // Crouch anticipation -> turn -> aim
        var crouchY = new DoubleAnimationUsingKeyFrames();
        crouchY.KeyFrames.Add(new EasingDoubleKeyFrame(3.5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
        crouchY.KeyFrames.Add(new EasingDoubleKeyFrame(-3.5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        crouchY.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(480)), new CubicEase { EasingMode = EasingMode.EaseInOut }));
        RigTranslate.BeginAnimation(TranslateTransform.YProperty, crouchY);
        RigTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(160)));

        RigScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(faceSign, TimeSpan.FromMilliseconds(150)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        RigScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(150)));
        RigRotate.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(targetIsLeft ? -9 : 9, TimeSpan.FromMilliseconds(180)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 } });

        RemoteLed.Fill = new SolidColorBrush(isActivating
            ? Color.FromRgb(0x4A, 0xDE, 0x80)
            : Color.FromRgb(0xEF, 0x44, 0x44));
        RemoteProp.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
        RemoteScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.55, 1.05, TimeSpan.FromMilliseconds(180)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 } });
        RemoteScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.55, 1.05, TimeSpan.FromMilliseconds(180)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 } });
        RemoteRotate.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(aimAngle * 0.45, TimeSpan.FromMilliseconds(160)));

        // Double-click press recoil animation
        var kick = new DoubleAnimationUsingKeyFrames();
        kick.KeyFrames.Add(new LinearDoubleKeyFrame(8, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150))));
        kick.KeyFrames.Add(new LinearDoubleKeyFrame(2, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260))));
        kick.KeyFrames.Add(new LinearDoubleKeyFrame(7, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(380))));
        kick.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(600))));
        RemoteTranslate.BeginAnimation(TranslateTransform.XProperty, kick);

        // Fire 3 crisp pixel signal waves traveling toward the Connect button
        double startX = mCx + (faceSign * 30);
        double startY = mCy + 6;
        SpawnSignalWave(startX, startY, buttonCenterInRoot.X, buttonCenterInRoot.Y, isActivating, delayMs: 110);
        SpawnSignalWave(startX, startY, buttonCenterInRoot.X, buttonCenterInRoot.Y, isActivating, delayMs: 240);
        SpawnSignalWave(startX, startY, buttonCenterInRoot.X, buttonCenterInRoot.Y, isActivating, delayMs: 370);

        var restore = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(880) };
        restore.Tick += (_, _) =>
        {
            restore.Stop();
            RemoteProp.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(190)));
            RemoteScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.6, TimeSpan.FromMilliseconds(180)));
            RemoteScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.6, TimeSpan.FromMilliseconds(180)));
            RigScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));
            if (_enabled && !_typeTimer.IsEnabled && _mood == MascotMood.RemoteAction)
                ApplyMoodVisual(MascotMood.Idle);
        };
        restore.Start();
    }

    public void TriggerRoyalCelebrate()
    {
        if (!_enabled || !_isPro || !IsLoaded) return;
        NotifyActivity();
        HideSleepPropsSmoothly();
        _mood = MascotMood.RoyalCelebrate;

        var hop = new DoubleAnimationUsingKeyFrames();
        hop.KeyFrames.Add(new EasingDoubleKeyFrame(4, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(80)), new QuadraticEase()));
        hop.KeyFrames.Add(new EasingDoubleKeyFrame(-18, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        hop.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(370)), new QuadraticEase { EasingMode = EasingMode.EaseIn }));
        hop.KeyFrames.Add(new EasingDoubleKeyFrame(-13, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(510)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        hop.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(660)), new QuadraticEase { EasingMode = EasingMode.EaseIn }));
        hop.KeyFrames.Add(new EasingDoubleKeyFrame(-6, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(770)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        hop.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(900)), new BounceEase { Bounces = 1, Bounciness = 2 }));
        RigTranslate.BeginAnimation(TranslateTransform.YProperty, hop);

        var spin = new DoubleAnimationUsingKeyFrames();
        spin.KeyFrames.Add(new LinearDoubleKeyFrame(-10, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200))));
        spin.KeyFrames.Add(new LinearDoubleKeyFrame(10, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(460))));
        spin.KeyFrames.Add(new LinearDoubleKeyFrame(-6, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(680))));
        spin.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(900))));
        RigRotate.BeginAnimation(RotateTransform.AngleProperty, spin);

        // Shadow shrinks when airborne
        var sh = new DoubleAnimationUsingKeyFrames();
        sh.KeyFrames.Add(new LinearDoubleKeyFrame(0.62, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220))));
        sh.KeyFrames.Add(new LinearDoubleKeyFrame(1.05, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(370))));
        sh.KeyFrames.Add(new LinearDoubleKeyFrame(0.72, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(510))));
        sh.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(900))));
        ShadowScale.BeginAnimation(ScaleTransform.ScaleXProperty, sh);

        // Crown golden shimmer pulse
        var crownPulse = new DoubleAnimationUsingKeyFrames();
        crownPulse.KeyFrames.Add(new EasingDoubleKeyFrame(1.26, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(240)), new BackEase { EasingMode = EasingMode.EaseOut }));
        crownPulse.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(650)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        CrownScale.BeginAnimation(ScaleTransform.ScaleXProperty, crownPulse);
        CrownScale.BeginAnimation(ScaleTransform.ScaleYProperty, crownPulse);

        for (int i = 0; i < 10; i++)
            SpawnGoldenSparkle(burst: true);

        var done = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(960) };
        done.Tick += (_, _) =>
        {
            done.Stop();
            if (_enabled && !_typeTimer.IsEnabled && _mood == MascotMood.RoyalCelebrate)
                ApplyMoodVisual(MascotMood.Idle);
        };
        done.Start();
    }

    public void NotifyMessage(string text, IReadOnlyList<MascotTopic>? related = null)
    {
        if (!_enabled) return;
        if (_isChatOpen)
        {
            AppendMascotMessageWithTyping(text, related ?? MascotKnowledgeBase.GetStarterTopics().Take(3).ToArray());
            return;
        }

        _queuedNotificationText = text;
        _queuedNotificationRelated = related;
        NotifyBadge.Visibility = Visibility.Visible;
        NotifyActivity();

        var hop = new DoubleAnimationUsingKeyFrames();
        hop.KeyFrames.Add(new EasingDoubleKeyFrame(-8, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        hop.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(320)), new BounceEase { Bounces = 1, Bounciness = 2 }));
        RigTranslate.BeginAnimation(TranslateTransform.YProperty, hop);
    }

    public bool HandleEscapeKey()
    {
        if (_isChatOpen)
        {
            CloseChat();
            return true;
        }
        return false;
    }

    #region Position & Drag/Drop

    private double _savedX = -1;
    private double _savedY = -1;

    private void ApplyInitialPosition(double x, double y)
    {
        _savedX = x;
        _savedY = y;
        EnsureValidPosition();
    }

    private void Overlay_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        EnsureValidPosition();
        if (_isChatOpen)
            PositionSpeechBubble();
    }

    private void EnsureValidPosition()
    {
        double w = ActualWidth > 0 ? ActualWidth : 420;
        double h = ActualHeight > 0 ? ActualHeight : 616;

        double maxX = Math.Max(0, w - MascotW - 6);
        double maxY = Math.Max(0, h - MascotH - 6);

        double left = _savedX >= 0 ? _savedX : maxX - 4;
        double top = _savedY >= 0 ? _savedY : maxY - 38;

        left = Math.Clamp(left, 4, Math.Max(4, maxX));
        top = Math.Clamp(top, 4, Math.Max(4, maxY));

        MascotHost.BeginAnimation(Canvas.LeftProperty, null);
        MascotHost.BeginAnimation(Canvas.TopProperty, null);
        Canvas.SetLeft(MascotHost, left);
        Canvas.SetTop(MascotHost, top);
    }

    private void MascotHost_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_enabled || _isDragging) return;
        if (_mood == MascotMood.Sleeping)
        {
            NotifyActivity();
            return;
        }

        if (_mood is MascotMood.Idle or MascotMood.Bored && _hoverHeartCooldownTicks == 0)
        {
            _hoverHeartCooldownTicks = 3;
            var patBounce = new DoubleAnimationUsingKeyFrames();
            patBounce.KeyFrames.Add(new EasingDoubleKeyFrame(-6, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            patBounce.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(320)), new BounceEase { Bounces = 1, Bounciness = 2 }));
            RigTranslate.BeginAnimation(TranslateTransform.YProperty, patBounce);

            if (_isPro)
                SpawnGoldenSparkle(burst: false);
            else
                SpawnPixelHeart();
        }
    }

    private void MascotHost_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) { }

    private void MascotHost_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_enabled) return;
        NotifyActivity();
        MascotHost.BeginAnimation(Canvas.LeftProperty, null);
        MascotHost.BeginAnimation(Canvas.TopProperty, null);
        _pointerDown = true;
        _isDragging = false;
        _dragStartInRoot = e.GetPosition(RootLayer);
        _dragStartLeft = Canvas.GetLeft(MascotHost);
        _dragStartTop = Canvas.GetTop(MascotHost);
        _lastDragX = _dragStartInRoot.X;
        MascotHost.CaptureMouse();
        e.Handled = true;
    }

    private void MascotHost_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_pointerDown) return;

        Point current = e.GetPosition(RootLayer);
        double dx = current.X - _dragStartInRoot.X;
        double dy = current.Y - _dragStartInRoot.Y;

        if (!_isDragging && Math.Sqrt(dx * dx + dy * dy) >= DragThresholdPx)
        {
            _isDragging = true;
            if (_isChatOpen)
                CloseChat();
        }

        if (!_isDragging) return;

        double maxX = Math.Max(4, ActualWidth - MascotW - 4);
        double maxY = Math.Max(4, ActualHeight - MascotH - 4);
        double newLeft = Math.Clamp(_dragStartLeft + dx, 4, maxX);
        double newTop = Math.Clamp(_dragStartTop + dy, 4, maxY);
        Canvas.SetLeft(MascotHost, newLeft);
        Canvas.SetTop(MascotHost, newTop);

        // Playful damped pendulum swing while held by the scruff
        double vx = current.X - _lastDragX;
        _lastDragX = current.X;
        double targetAngle = Math.Clamp(-vx * 1.45, -26, 26);
        RigRotate.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(targetAngle, TimeSpan.FromMilliseconds(90)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        RigScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1.06, TimeSpan.FromMilliseconds(90)));
        RigScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.94, TimeSpan.FromMilliseconds(90)));
        ShadowScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.7, TimeSpan.FromMilliseconds(90)));
        GroundShadow.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.45, TimeSpan.FromMilliseconds(90)));
    }

    private void MascotHost_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pointerDown) return;
        _pointerDown = false;
        MascotHost.ReleaseMouseCapture();

        if (_isDragging)
        {
            _isDragging = false;
            _savedX = Canvas.GetLeft(MascotHost);
            _savedY = Canvas.GetTop(MascotHost);
            _savePosition?.Invoke(_savedX, _savedY);

            // Squishy landing bounce + elastic settle back to upright
            var landY = new DoubleAnimationUsingKeyFrames();
            landY.KeyFrames.Add(new EasingDoubleKeyFrame(0.86, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(95)), new QuadraticEase()));
            landY.KeyFrames.Add(new EasingDoubleKeyFrame(1.06, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(210)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            landY.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(340)), new CubicEase { EasingMode = EasingMode.EaseInOut }));
            RigScale.BeginAnimation(ScaleTransform.ScaleYProperty, landY);

            var landX = new DoubleAnimationUsingKeyFrames();
            landX.KeyFrames.Add(new EasingDoubleKeyFrame(1.12, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(95)), new QuadraticEase()));
            landX.KeyFrames.Add(new EasingDoubleKeyFrame(0.96, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(210)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            landX.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(340)), new CubicEase { EasingMode = EasingMode.EaseInOut }));
            RigScale.BeginAnimation(ScaleTransform.ScaleXProperty, landX);

            RigRotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, TimeSpan.FromMilliseconds(300)) { EasingFunction = new ElasticEase { Oscillations = 1, Springiness = 4.5 } });
            ShadowScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220)));
            GroundShadow.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(220)));

            var resume = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            resume.Tick += (_, _) =>
            {
                resume.Stop();
                if (_enabled && !_isDragging && !_typeTimer.IsEnabled && _mood != MascotMood.Sleeping)
                    ApplyMoodVisual(MascotMood.Idle);
            };
            resume.Start();
        }
        else
        {
            ToggleChat();
        }

        e.Handled = true;
    }

    #endregion

    #region Mood Animations & Pixel Particles

    private void OnStateTick(object? sender, EventArgs e)
    {
        if (!_enabled || _isDragging) return;

        if (_hoverHeartCooldownTicks > 0)
            _hoverHeartCooldownTicks--;

        // Occasional golden sparkles for Pro users
        if (_isPro && _mood != MascotMood.Sleeping && _rng.Next(0, 4) == 0)
            SpawnGoldenSparkle(burst: false);

        if (_mood == MascotMood.Talking || _mood == MascotMood.RemoteAction || _mood == MascotMood.RoyalCelebrate)
            return;

        if (_isChatOpen)
        {
            _lastActivityUtc = DateTimeOffset.UtcNow;
            return;
        }

        double idleSec = (DateTimeOffset.UtcNow - _lastActivityUtc).TotalSeconds;
        if (idleSec >= SleepDelaySec)
        {
            if (_mood != MascotMood.Sleeping)
                ApplyMoodVisual(MascotMood.Sleeping);
            else
                SpawnSleepZ();
            return;
        }

        if (idleSec >= BoredDelaySec)
        {
            if (_mood != MascotMood.Bored)
                ApplyMoodVisual(MascotMood.Bored);
            else
            {
                _boredAlt = !_boredAlt;
                BoredBubbleText.Text = _boredAlt ? "..." : "?";
            }
            return;
        }

        // Cute periodic micro-quirks while Idle
        _idleQuirkTicks++;
        if (_mood == MascotMood.Idle && _idleQuirkTicks >= 9)
        {
            _idleQuirkTicks = 0;
            PlayIdleMicroQuirk();
        }
    }

    private void PlayIdleMicroQuirk()
    {
        int pick = _rng.Next(3);
        if (pick == 0)
        {
            // Tiny joyful hop
            var hop = new DoubleAnimationUsingKeyFrames();
            hop.KeyFrames.Add(new EasingDoubleKeyFrame(-5.5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(130)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            hop.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(310)), new BounceEase { Bounces = 1, Bounciness = 2 }));
            RigTranslate.BeginAnimation(TranslateTransform.YProperty, hop);
        }
        else if (pick == 1)
        {
            // Cute quick wiggle tilt
            var wiggle = new DoubleAnimationUsingKeyFrames();
            wiggle.KeyFrames.Add(new LinearDoubleKeyFrame(-5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(110))));
            wiggle.KeyFrames.Add(new LinearDoubleKeyFrame(5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(240))));
            wiggle.KeyFrames.Add(new LinearDoubleKeyFrame(-2.5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(360))));
            wiggle.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(480))));
            RigRotate.BeginAnimation(RotateTransform.AngleProperty, wiggle);
        }
        else if (_isPro)
        {
            // Crown glint sparkle
            var glint = new DoubleAnimationUsingKeyFrames();
            glint.KeyFrames.Add(new EasingDoubleKeyFrame(1.16, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180)), new CubicEase()));
            glint.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420)), new CubicEase()));
            CrownScale.BeginAnimation(ScaleTransform.ScaleXProperty, glint);
            CrownScale.BeginAnimation(ScaleTransform.ScaleYProperty, glint);
            SpawnGoldenSparkle(burst: false);
        }
    }

    private void ApplyMoodVisual(MascotMood next)
    {
        bool wasSleeping = _mood == MascotMood.Sleeping;
        _mood = next;

        if (next != MascotMood.Bored)
            BoredBubble.Visibility = Visibility.Collapsed;
        if (next != MascotMood.Talking)
            TalkWavesCanvas.Visibility = Visibility.Collapsed;

        // Smoothly tuck pillow/blanket away & restore clamped host position when waking up
        if (wasSleeping && next != MascotMood.Sleeping)
        {
            HideSleepPropsSmoothly();
            SleepZzzCanvas.Visibility = Visibility.Collapsed;
            SleepZzzCanvas.Children.Clear();
            RestoreHostAfterSleep();
        }

        switch (next)
        {
            case MascotMood.Idle:
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                var resetDur = TimeSpan.FromMilliseconds(wasSleeping ? 420 : 220);

                // Smoothly settle back upright (wake-up stretch hop if just woke from sleep!)
                if (wasSleeping)
                {
                    var wakeY = new DoubleAnimationUsingKeyFrames();
                    wakeY.KeyFrames.Add(new EasingDoubleKeyFrame(-10, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220)), new CubicEase { EasingMode = EasingMode.EaseOut }));
                    wakeY.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(440)), new BounceEase { Bounces = 1, Bounciness = 2.5 }));
                    RigTranslate.BeginAnimation(TranslateTransform.YProperty, wakeY);
                }
                else
                {
                    RigTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, resetDur) { EasingFunction = ease });
                }

                RigTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, resetDur) { EasingFunction = ease });

                var breatheY = new DoubleAnimation(1.0, 1.036, TimeSpan.FromMilliseconds(1550))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                var breatheX = new DoubleAnimation(1.0, 0.976, TimeSpan.FromMilliseconds(1550))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                var sway = new DoubleAnimation(-1.8, 1.8, TimeSpan.FromMilliseconds(2450))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                var shPulse = new DoubleAnimation(1.0, 0.94, TimeSpan.FromMilliseconds(1550))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };

                RigScale.BeginAnimation(ScaleTransform.ScaleYProperty, breatheY);
                RigScale.BeginAnimation(ScaleTransform.ScaleXProperty, breatheX);
                RigRotate.BeginAnimation(RotateTransform.AngleProperty, sway);
                ShadowScale.BeginAnimation(ScaleTransform.ScaleXProperty, shPulse);
                break;
            }
            case MascotMood.Bored:
            {
                BoredBubbleText.Text = _boredAlt ? "..." : "?";
                BoredBubble.Visibility = Visibility.Visible;
                BoredBubble.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));

                RigTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(200)));
                RigTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(2.5, TimeSpan.FromMilliseconds(320)));

                var sighY = new DoubleAnimation(0.965, 1.01, TimeSpan.FromMilliseconds(1800))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                var rock = new DoubleAnimation(-7.5, 7.5, TimeSpan.FromMilliseconds(1250))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                RigScale.BeginAnimation(ScaleTransform.ScaleYProperty, sighY);
                RigScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200)));
                RigRotate.BeginAnimation(RotateTransform.AngleProperty, rock);
                break;
            }
            case MascotMood.Sleeping:
            {
                EnterCozyPillowSleep();
                break;
            }
            case MascotMood.Talking:
            {
                TalkWavesCanvas.Visibility = Visibility.Visible;
                RigTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(150)));
                _talkAnimVariant = (_talkAnimVariant + 1) % 3;

                if (_talkAnimVariant == 0)
                {
                    var hop = new DoubleAnimation(0, -6.5, TimeSpan.FromMilliseconds(165))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                    };
                    var squashY = new DoubleAnimation(0.97, 1.045, TimeSpan.FromMilliseconds(165))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever
                    };
                    var squashX = new DoubleAnimation(1.025, 0.965, TimeSpan.FromMilliseconds(165))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever
                    };
                    RigTranslate.BeginAnimation(TranslateTransform.YProperty, hop);
                    RigScale.BeginAnimation(ScaleTransform.ScaleYProperty, squashY);
                    RigScale.BeginAnimation(ScaleTransform.ScaleXProperty, squashX);
                    RigRotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(150)));
                }
                else if (_talkAnimVariant == 1)
                {
                    var tilt = new DoubleAnimation(-7.0, 7.0, TimeSpan.FromMilliseconds(210))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                    };
                    RigRotate.BeginAnimation(RotateTransform.AngleProperty, tilt);
                    RigTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-2, TimeSpan.FromMilliseconds(160)));
                    RigScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.02, TimeSpan.FromMilliseconds(160)));
                    RigScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.99, TimeSpan.FromMilliseconds(160)));
                }
                else
                {
                    var bounce = new DoubleAnimation(0, -5.0, TimeSpan.FromMilliseconds(140))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                    };
                    var wobble = new DoubleAnimation(-4.5, 4.5, TimeSpan.FromMilliseconds(280))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever
                    };
                    RigTranslate.BeginAnimation(TranslateTransform.YProperty, bounce);
                    RigRotate.BeginAnimation(RotateTransform.AngleProperty, wobble);
                    RigScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.03, TimeSpan.FromMilliseconds(140)));
                    RigScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.98, TimeSpan.FromMilliseconds(140)));
                }

                SpawnTalkWave();
                break;
            }
        }
    }

    private void EnterCozyPillowSleep()
    {
        double w = ActualWidth > 0 ? ActualWidth : 420;
        double h = ActualHeight > 0 ? ActualHeight : 616;
        double curLeft = Canvas.GetLeft(MascotHost);
        double curTop = Canvas.GetTop(MascotHost);
        if (double.IsNaN(curLeft)) curLeft = Math.Max(14, w - MascotW - 14);
        if (double.IsNaN(curTop)) curTop = Math.Max(12, h - MascotH - 36);

        _preSleepHostLeft = curLeft;
        _preSleepHostTop = curTop;

        // Always recline inward toward the center of the window so nothing ever clips!
        double mCx = curLeft + MascotW / 2.0;
        _sleepHeadLeft = mCx >= w / 2.0;

        // Clamp host so pillow, tilted body, crown & Zzz stay strictly inside the window
        double safeLeft = Math.Clamp(curLeft, 14, Math.Max(14, w - MascotW - 14));
        double safeTop = Math.Clamp(curTop, 12, Math.Max(12, h - MascotH - 12));
        MascotHost.BeginAnimation(Canvas.LeftProperty,
            new DoubleAnimation(safeLeft, TimeSpan.FromMilliseconds(420)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        MascotHost.BeginAnimation(Canvas.TopProperty,
            new DoubleAnimation(safeTop, TimeSpan.FromMilliseconds(420)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

        // Place pillow under head side & blanket over legs side
        if (_sleepHeadLeft)
        {
            SleepPillow.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
            SleepPillow.Margin = new Thickness(-2, 0, 0, 2);
            SleepBlanket.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
            SleepBlanket.Margin = new Thickness(0, 0, 2, 2);
        }
        else
        {
            SleepPillow.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
            SleepPillow.Margin = new Thickness(0, 0, -2, 2);
            SleepBlanket.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
            SleepBlanket.Margin = new Thickness(2, 0, 0, 2);
        }

        // 1) Pop fluffy pillow in with cozy spring
        SleepPillow.Visibility = Visibility.Visible;
        SleepPillow.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
        PillowScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.4, 1.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 } });
        PillowScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.4, 1.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 } });
        PillowTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(300)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

        // 2) Gently recline mascot onto the pillow (~74°, tucked cleanly inside MascotHost)
        double targetAngle = _sleepHeadLeft ? -74 : 74;
        double targetShiftX = _sleepHeadLeft ? 28 : -28;
        var reclineEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        RigRotate.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(targetAngle, TimeSpan.FromMilliseconds(600)) { BeginTime = TimeSpan.FromMilliseconds(120), EasingFunction = reclineEase });
        RigTranslate.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(targetShiftX, TimeSpan.FromMilliseconds(600)) { BeginTime = TimeSpan.FromMilliseconds(120), EasingFunction = reclineEase });
        RigTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(-8, TimeSpan.FromMilliseconds(600)) { BeginTime = TimeSpan.FromMilliseconds(120), EasingFunction = reclineEase });

        // Tiny pillow squish as her head lands!
        var pillowSquish = new DoubleAnimationUsingKeyFrames { BeginTime = TimeSpan.FromMilliseconds(560) };
        pillowSquish.KeyFrames.Add(new EasingDoubleKeyFrame(0.84, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140)), new QuadraticEase()));
        pillowSquish.KeyFrames.Add(new EasingDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(340)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        PillowScale.BeginAnimation(ScaleTransform.ScaleYProperty, pillowSquish);

        // 3) Soft cozy blanket slides gently over her legs
        SleepBlanket.Visibility = Visibility.Visible;
        SleepBlanket.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 0.96, TimeSpan.FromMilliseconds(380)) { BeginTime = TimeSpan.FromMilliseconds(460) });
        BlanketTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(420)) { BeginTime = TimeSpan.FromMilliseconds(460), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        BlanketScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.7, 1.0, TimeSpan.FromMilliseconds(420)) { BeginTime = TimeSpan.FromMilliseconds(460), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

        // 4) Slow cozy breathing synced between mascot & blanket
        var slowBreath = new DoubleAnimation(0.985, 1.028, TimeSpan.FromMilliseconds(2200))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        var blanketBreath = new DoubleAnimation(0.98, 1.04, TimeSpan.FromMilliseconds(2200))
        {
            BeginTime = TimeSpan.FromMilliseconds(880),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        RigScale.BeginAnimation(ScaleTransform.ScaleYProperty, slowBreath);
        RigScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(240)));
        BlanketScale.BeginAnimation(ScaleTransform.ScaleYProperty, blanketBreath);
        ShadowScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.38, TimeSpan.FromMilliseconds(480)));

        // 5) Floating pixel Zzz
        SleepZzzCanvas.Visibility = Visibility.Visible;
        SpawnSleepZ();
    }

    private void HideSleepPropsSmoothly()
    {
        if (SleepPillow.Visibility == Visibility.Visible)
        {
            var pf = new DoubleAnimation(SleepPillow.Opacity, 0, TimeSpan.FromMilliseconds(200));
            pf.Completed += (_, _) =>
            {
                if (_mood != MascotMood.Sleeping)
                    SleepPillow.Visibility = Visibility.Collapsed;
            };
            SleepPillow.BeginAnimation(OpacityProperty, pf);
            PillowScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.4, TimeSpan.FromMilliseconds(200)));
            PillowScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.4, TimeSpan.FromMilliseconds(200)));
        }

        if (SleepBlanket.Visibility == Visibility.Visible)
        {
            var bf = new DoubleAnimation(SleepBlanket.Opacity, 0, TimeSpan.FromMilliseconds(180));
            bf.Completed += (_, _) =>
            {
                if (_mood != MascotMood.Sleeping)
                    SleepBlanket.Visibility = Visibility.Collapsed;
            };
            SleepBlanket.BeginAnimation(OpacityProperty, bf);
            BlanketTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, TimeSpan.FromMilliseconds(180)));
        }

        ShadowScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(260)));
        RestoreHostAfterSleep();
    }

    private void RestoreHostAfterSleep()
    {
        if (_preSleepHostLeft >= 0 && _preSleepHostTop >= 0)
        {
            double w = ActualWidth > 0 ? ActualWidth : 420;
            double h = ActualHeight > 0 ? ActualHeight : 616;
            double left = Math.Clamp(_preSleepHostLeft, 4, Math.Max(4, w - MascotW - 4));
            double top = Math.Clamp(_preSleepHostTop, 4, Math.Max(4, h - MascotH - 4));
            var animX = new DoubleAnimation(left, TimeSpan.FromMilliseconds(320)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            var animY = new DoubleAnimation(top, TimeSpan.FromMilliseconds(320)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            animX.Completed += (_, _) =>
            {
                if (_mood != MascotMood.Sleeping)
                {
                    MascotHost.BeginAnimation(Canvas.LeftProperty, null);
                    Canvas.SetLeft(MascotHost, left);
                }
            };
            animY.Completed += (_, _) =>
            {
                if (_mood != MascotMood.Sleeping)
                {
                    MascotHost.BeginAnimation(Canvas.TopProperty, null);
                    Canvas.SetTop(MascotHost, top);
                }
            };
            MascotHost.BeginAnimation(Canvas.LeftProperty, animX);
            MascotHost.BeginAnimation(Canvas.TopProperty, animY);
            _preSleepHostLeft = -1;
            _preSleepHostTop = -1;
        }
    }

    private void SpawnSleepZ()
    {
        var tb = new TextBlock
        {
            Text = "Z",
            FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"),
            FontWeight = FontWeights.Bold,
            FontSize = _rng.Next(9, 13),
            Foreground = (Brush)FindResource("MdPrimaryBrush"),
            Opacity = 0.9
        };
        double baseX = _sleepHeadLeft ? 20 + _rng.Next(-4, 10) : 64 + _rng.Next(-10, 4);
        double driftX = _sleepHeadLeft ? baseX + _rng.Next(6, 16) : baseX - _rng.Next(6, 16);
        Canvas.SetLeft(tb, baseX);
        Canvas.SetTop(tb, 54);
        SleepZzzCanvas.Children.Add(tb);

        var moveY = new DoubleAnimation(54, 4, TimeSpan.FromMilliseconds(2200)) { EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
        var moveX = new DoubleAnimationUsingKeyFrames();
        moveX.KeyFrames.Add(new EasingDoubleKeyFrame(baseX + (driftX - baseX) * 0.4, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1100)), new SineEase()));
        moveX.KeyFrames.Add(new EasingDoubleKeyFrame(driftX, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2200)), new SineEase()));
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(350))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2200))));
        fade.Completed += (_, _) => SleepZzzCanvas.Children.Remove(tb);
        tb.BeginAnimation(Canvas.TopProperty, moveY);
        tb.BeginAnimation(Canvas.LeftProperty, moveX);
        tb.BeginAnimation(OpacityProperty, fade);
    }

    private void SpawnPixelHeart()
    {
        var heart = new Canvas { Width = 10, Height = 9, IsHitTestVisible = false };
        var pink = new SolidColorBrush(Color.FromRgb(0xF4, 0x72, 0xB6));
        var p1 = new Rectangle { Width = 3, Height = 3, Fill = pink };
        Canvas.SetLeft(p1, 1); Canvas.SetTop(p1, 1);
        var p2 = new Rectangle { Width = 3, Height = 3, Fill = pink };
        Canvas.SetLeft(p2, 6); Canvas.SetTop(p2, 1);
        var p3 = new Rectangle { Width = 8, Height = 3, Fill = pink };
        Canvas.SetLeft(p3, 1); Canvas.SetTop(p3, 3);
        var p4 = new Rectangle { Width = 4, Height = 2, Fill = pink };
        Canvas.SetLeft(p4, 3); Canvas.SetTop(p4, 6);
        heart.Children.Add(p1);
        heart.Children.Add(p2);
        heart.Children.Add(p3);
        heart.Children.Add(p4);

        double x = 42 + _rng.Next(-10, 12);
        Canvas.SetLeft(heart, x);
        Canvas.SetTop(heart, 18);
        TalkWavesCanvas.Visibility = Visibility.Visible;
        TalkWavesCanvas.Children.Add(heart);

        var moveY = new DoubleAnimation(18, -2, TimeSpan.FromMilliseconds(750)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(750));
        fade.Completed += (_, _) => TalkWavesCanvas.Children.Remove(heart);
        heart.BeginAnimation(Canvas.TopProperty, moveY);
        heart.BeginAnimation(OpacityProperty, fade);
    }

    private void SpawnTalkWave()
    {
        var glyph = new TextBlock
        {
            Text = _rng.Next(3) switch { 0 => "♪", 1 => "~", _ => "·" },
            FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"),
            FontWeight = FontWeights.Bold,
            FontSize = 11,
            Foreground = (Brush)FindResource("MdPrimaryBrush")
        };
        double sx = _rng.Next(2) == 0 ? 6 : 78;
        Canvas.SetLeft(glyph, sx);
        Canvas.SetTop(glyph, 32);
        TalkWavesCanvas.Children.Add(glyph);

        var moveY = new DoubleAnimation(32, 10, TimeSpan.FromMilliseconds(720)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(720));
        fade.Completed += (_, _) => TalkWavesCanvas.Children.Remove(glyph);
        glyph.BeginAnimation(Canvas.TopProperty, moveY);
        glyph.BeginAnimation(OpacityProperty, fade);
    }

    private void SpawnGoldenSparkle(bool burst)
    {
        var star = new Canvas { Width = 9, Height = 9, IsHitTestVisible = false };
        var color = _rng.Next(2) == 0
            ? new SolidColorBrush(Color.FromRgb(0xFF, 0xD8, 0x4A))
            : new SolidColorBrush(Color.FromRgb(0xFF, 0xF3, 0xA3));
        star.Children.Add(new Rectangle { Width = 3, Height = 9, Fill = color, Margin = new Thickness(3, 0, 0, 0) });
        star.Children.Add(new Rectangle { Width = 9, Height = 3, Fill = color, Margin = new Thickness(0, 3, 0, 0) });

        double x = burst ? 43 + _rng.Next(-14, 15) : _rng.Next(6, 82);
        double y = burst ? 36 + _rng.Next(-14, 15) : _rng.Next(2, 62);
        Canvas.SetLeft(star, x);
        Canvas.SetTop(star, y);
        ProSparklesCanvas.Children.Add(star);

        int dur = burst ? 860 : 1200;
        double dx = burst ? _rng.Next(-34, 35) : _rng.Next(-6, 7);
        double dy = burst ? _rng.Next(-42, -10) : -14;

        var moveY = new DoubleAnimation(y, Math.Max(-4, y + dy), TimeSpan.FromMilliseconds(dur)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        var moveX = new DoubleAnimation(x, Math.Clamp(x + dx, 0, MascotW - 9), TimeSpan.FromMilliseconds(dur)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(dur * 0.22))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(dur))));
        fade.Completed += (_, _) => ProSparklesCanvas.Children.Remove(star);

        star.BeginAnimation(Canvas.TopProperty, moveY);
        star.BeginAnimation(Canvas.LeftProperty, moveX);
        star.BeginAnimation(OpacityProperty, fade);
    }

    private void SpawnSignalWave(double sx, double sy, double tx, double ty, bool activating, int delayMs)
    {
        var ring = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(2),
            BorderThickness = new Thickness(2),
            BorderBrush = new SolidColorBrush(activating
                ? Color.FromRgb(0x4A, 0xDE, 0x80)
                : Color.FromRgb(0xF8, 0x71, 0x71)),
            Opacity = 0,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(ring, sx - 5);
        Canvas.SetTop(ring, sy - 5);
        SignalWaveCanvas.Children.Add(ring);

        var delay = TimeSpan.FromMilliseconds(delayMs);
        var dur = TimeSpan.FromMilliseconds(460);

        ring.BeginAnimation(Canvas.LeftProperty, new DoubleAnimation(sx - 5, tx - 14, dur) { BeginTime = delay });
        ring.BeginAnimation(Canvas.TopProperty, new DoubleAnimation(sy - 5, ty - 14, dur) { BeginTime = delay });
        ring.BeginAnimation(WidthProperty, new DoubleAnimation(10, 28, dur) { BeginTime = delay });
        ring.BeginAnimation(HeightProperty, new DoubleAnimation(10, 28, dur) { BeginTime = delay });

        var fade = new DoubleAnimationUsingKeyFrames { BeginTime = delay };
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(dur)));
        fade.Completed += (_, _) => SignalWaveCanvas.Children.Remove(ring);
        ring.BeginAnimation(OpacityProperty, fade);
    }

    #endregion

    #region Speech Bubble Chat, Typewriter & Quick Commands

    private void ToggleChat()
    {
        if (_isChatOpen)
            CloseChat();
        else
            OpenChat();
    }

    private void OpenChat()
    {
        NotifyActivity();
        _isChatOpen = true;
        ChatDimBackdrop.Visibility = Visibility.Visible;
        ChatDimBackdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));

        BubbleCanvas.Visibility = Visibility.Visible;
        PositionSpeechBubble();
        var popEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.32 };
        BubbleScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.88, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = popEase });
        BubbleScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.88, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = popEase });
        BubbleTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

        NotifyBadge.Visibility = Visibility.Collapsed;
        if (_queuedNotificationText is not null)
        {
            _hasGreeted = true;
            string note = _queuedNotificationText;
            var rel = _queuedNotificationRelated;
            _queuedNotificationText = null;
            _queuedNotificationRelated = null;
            AppendMascotMessageWithTyping(note, rel ?? MascotKnowledgeBase.GetStarterTopics().Take(3).ToArray());
        }
        else if (!_hasGreeted)
        {
            _hasGreeted = true;
            string greeting = _isPro
                ? "Привет, мой королевский Pro-пользователь! Золотая корона на месте — чем помочь или какую команду запустить?"
                : "Привет! Я помощник ouRoute. Спроси что угодно про профили, TG Proxy и ошибки — или открой вкладку «Быстрые команды».";
            AppendMascotMessageWithTyping(greeting, MascotKnowledgeBase.GetStarterTopics());
        }
    }

    public void CloseChat()
    {
        if (!_isChatOpen) return;
        _isChatOpen = false;
        FinishTypingImmediately();

        var fade = new DoubleAnimation(ChatDimBackdrop.Opacity, 0, TimeSpan.FromMilliseconds(150));
        fade.Completed += (_, _) =>
        {
            if (!_isChatOpen)
                ChatDimBackdrop.Visibility = Visibility.Collapsed;
        };
        ChatDimBackdrop.BeginAnimation(OpacityProperty, fade);
        BubbleCanvas.Visibility = Visibility.Collapsed;
    }

    private void PositionSpeechBubble()
    {
        double hostW = ActualWidth > 0 ? ActualWidth : 420;
        double hostH = ActualHeight > 0 ? ActualHeight : 616;
        double mLeft = Canvas.GetLeft(MascotHost);
        double mTop = Canvas.GetTop(MascotHost);
        double mCx = mLeft + MascotW / 2.0;
        double mCy = mTop + MascotH / 2.0;

        double bubbleW = Math.Min(296, Math.Max(230, hostW - 36));
        BubbleCard.Width = bubbleW;
        BubbleCard.UpdateLayout();
        double bubbleH = Math.Min(370, Math.Max(220, BubbleCard.ActualHeight > 20 ? BubbleCard.ActualHeight : 290));

        // Decide above vs below so bubble never leaves the window
        bool placeAbove = mTop >= bubbleH + 18 || mTop > hostH - (mTop + MascotH);
        double bTop = placeAbove
            ? Math.Clamp(mTop - bubbleH - 12, 8, Math.Max(8, hostH - bubbleH - 8))
            : Math.Clamp(mTop + MascotH + 10, 8, Math.Max(8, hostH - bubbleH - 8));

        double bLeft = Math.Clamp(mCx - bubbleW / 2.0, 10, Math.Max(10, hostW - bubbleW - 10));

        Canvas.SetLeft(BubbleCard, bLeft);
        Canvas.SetTop(BubbleCard, bTop);

        // Build triangular tail pointing directly at the mascot
        double tailX = Math.Clamp(mCx, bLeft + 24, bLeft + bubbleW - 24);
        var pts = new PointCollection();
        if (placeAbove)
        {
            double yBase = bTop + bubbleH - 1;
            pts.Add(new Point(tailX - 9, yBase));
            pts.Add(new Point(tailX + 9, yBase));
            pts.Add(new Point(Math.Clamp(mCx, bLeft + 10, bLeft + bubbleW - 10), Math.Min(mTop + 10, yBase + 16)));
        }
        else
        {
            double yBase = bTop + 1;
            pts.Add(new Point(tailX - 9, yBase));
            pts.Add(new Point(tailX + 9, yBase));
            pts.Add(new Point(Math.Clamp(mCx, bLeft + 10, bLeft + bubbleW - 10), Math.Max(mTop + MascotH - 6, yBase - 16)));
        }
        BubbleTail.Points = pts;
    }

    private void ChatDimBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => CloseChat();
    private void CloseBubbleButton_Click(object sender, RoutedEventArgs e) => CloseChat();

    private void TabChatButton_Click(object sender, RoutedEventArgs e) => SwitchChatTab(commands: false);
    private void TabCommandsButton_Click(object sender, RoutedEventArgs e) => SwitchChatTab(commands: true);

    private void SwitchChatTab(bool commands)
    {
        ChatScrollViewer.Visibility = commands ? Visibility.Collapsed : Visibility.Visible;
        ChatInputRow.Visibility = commands ? Visibility.Collapsed : Visibility.Visible;
        CommandsScrollViewer.Visibility = commands ? Visibility.Visible : Visibility.Collapsed;
        StyleTabButtons(chatSelected: !commands);
        Dispatcher.BeginInvoke(PositionSpeechBubble, DispatcherPriority.Loaded);
    }

    private void StyleTabButtons(bool chatSelected)
    {
        TabChatBtn.Background = chatSelected ? (Brush)FindResource("MdPrimaryContainerBrush") : Brushes.Transparent;
        TabChatBtn.Foreground = chatSelected ? (Brush)FindResource("MdOnPrimaryContainerBrush") : (Brush)FindResource("MdOnSurfaceVariantBrush");
        TabCommandsBtn.Background = !chatSelected ? (Brush)FindResource("MdPrimaryContainerBrush") : Brushes.Transparent;
        TabCommandsBtn.Foreground = !chatSelected ? (Brush)FindResource("MdOnPrimaryContainerBrush") : (Brush)FindResource("MdOnSurfaceVariantBrush");
        TabChatBtn.Template = CreateTabTemplate();
        TabCommandsBtn.Template = CreateTabTemplate();
    }

    private static ControlTemplate CreateTabTemplate()
    {
        var t = new ControlTemplate(typeof(System.Windows.Controls.Button));
        var b = new FrameworkElementFactory(typeof(Border));
        b.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        b.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        b.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        b.AppendChild(cp);
        t.VisualTree = b;
        return t;
    }

    private void QuestionTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SubmitQuestion();
            e.Handled = true;
        }
    }

    private void SendQuestionButton_Click(object sender, RoutedEventArgs e) => SubmitQuestion();

    private void SubmitQuestion()
    {
        string q = QuestionTextBox.Text.Trim();
        QuestionTextBox.Text = string.Empty;
        if (string.IsNullOrWhiteSpace(q)) return;

        NotifyActivity();
        AppendUserMessage(q);
        var (answer, related) = MascotKnowledgeBase.FindBestAnswer(q);
        AppendMascotMessageWithTyping(answer, related);
    }

    private void AppendUserMessage(string text)
    {
        var msg = new Border
        {
            Background = (Brush)FindResource("MdPrimaryContainerBrush"),
            CornerRadius = new CornerRadius(12, 12, 3, 12),
            Padding = new Thickness(9, 6, 9, 6),
            Margin = new Thickness(34, 3, 0, 5),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)FindResource("MdOnPrimaryContainerBrush")
            }
        };
        MessagesPanel.Children.Add(msg);
        ChatScrollViewer.ScrollToEnd();
    }

    private void AppendMascotMessageWithTyping(string text, IReadOnlyList<MascotTopic>? related)
    {
        FinishTypingImmediately();

        var tb = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("MdOnSurfaceBrush"),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = "Нажмите, чтобы допечатать сразу"
        };
        var bubble = new Border
        {
            Background = (Brush)FindResource("MdSurfaceContainerBrush"),
            BorderBrush = (Brush)FindResource("MdOutlineVariantBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12, 12, 12, 3),
            Padding = new Thickness(9, 7, 9, 7),
            Margin = new Thickness(0, 3, 18, 4),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            Child = tb
        };
        bubble.MouseLeftButtonDown += (_, _) => FinishTypingImmediately();

        MessagesPanel.Children.Add(bubble);
        ChatScrollViewer.ScrollToEnd();

        _fullTypingText = text;
        _typingIndex = 0;
        _typingTextBlock = tb;
        _pendingRelatedTopics = related ?? [];

        ApplyMoodVisual(MascotMood.Talking);
        _typeTimer.Start();
    }

    private void OnTypeTick(object? sender, EventArgs e)
    {
        if (_typingTextBlock is null)
        {
            _typeTimer.Stop();
            return;
        }

        // Fast, silky typing (2 chars per 16ms tick)
        _typingIndex = Math.Min(_fullTypingText.Length, _typingIndex + 2);
        _typingTextBlock.Text = _fullTypingText[.._typingIndex];
        ChatScrollViewer.ScrollToEnd();

        if (_typingIndex % 18 == 0)
            SpawnTalkWave();

        if (_typingIndex >= _fullTypingText.Length)
            FinishTypingImmediately();
    }

    private void FinishTypingImmediately()
    {
        _typeTimer.Stop();
        if (_typingTextBlock is not null)
        {
            _typingTextBlock.Text = _fullTypingText;
            _typingTextBlock = null;

            if (_pendingRelatedTopics.Count > 0)
            {
                AppendTopicChips(_pendingRelatedTopics);
                _pendingRelatedTopics = [];
            }

            ChatScrollViewer.ScrollToEnd();
            Dispatcher.BeginInvoke(PositionSpeechBubble, DispatcherPriority.Loaded);
        }

        if (_enabled && _mood == MascotMood.Talking)
            ApplyMoodVisual(MascotMood.Idle);
    }

    private void AppendTopicChips(IReadOnlyList<MascotTopic> topics)
    {
        var label = new TextBlock
        {
            Text = "Похожие темы:",
            FontSize = 10,
            Foreground = (Brush)FindResource("MdMutedBrush"),
            Margin = new Thickness(2, 2, 0, 3)
        };
        var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };

        foreach (var topic in topics.Take(3))
        {
            var chip = new System.Windows.Controls.Button
            {
                Content = topic.Title,
                FontSize = 10.5,
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 4, 4),
                Cursor = System.Windows.Input.Cursors.Hand,
                Background = (Brush)FindResource("MdSurfaceHighBrush"),
                Foreground = (Brush)FindResource("MdOnSurfaceBrush"),
                BorderBrush = (Brush)FindResource("MdOutlineVariantBrush"),
                BorderThickness = new Thickness(1),
                Template = CreateChipTemplate()
            };
            var captured = topic;
            chip.Click += (_, _) =>
            {
                NotifyActivity();
                AppendUserMessage(captured.Title);
                AppendMascotMessageWithTyping(captured.Answer, MascotKnowledgeBase.GetRelatedTopics(captured));
            };
            wrap.Children.Add(chip);
        }

        MessagesPanel.Children.Add(label);
        MessagesPanel.Children.Add(wrap);
    }

    private static ControlTemplate CreateChipTemplate()
    {
        var t = new ControlTemplate(typeof(System.Windows.Controls.Button));
        var b = new FrameworkElementFactory(typeof(Border));
        b.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        b.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(BorderBrushProperty));
        b.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(BorderThicknessProperty));
        b.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        b.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        b.AppendChild(cp);
        t.VisualTree = b;
        return t;
    }

    private async void QuickCmd_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunningCommand || sender is not System.Windows.Controls.Button btn || btn.Tag is not string tag)
            return;

        _isRunningCommand = true;
        NotifyActivity();
        SwitchChatTab(commands: false);

        string title = tag switch
        {
            "reliable" => "Надёжное подключение",
            "all_in_one" => "Всё в одном",
            "deep_check" => "Глубокий анализ",
            "restart_core" => "Перезапуск ядра",
            "check_access" => "Проверка доступа",
            _ => "Команда"
        };
        AppendUserMessage(title);

        Func<Task<string>>? action = tag switch
        {
            "reliable" => _cmdReliable,
            "all_in_one" => _cmdAllInOne,
            "deep_check" => _cmdDeepCheck,
            "restart_core" => _cmdRestartCore,
            "check_access" => _cmdAccessCheckProxy(_cmdCheckAccess),
            _ => null
        };

        try
        {
            if (action is null)
            {
                AppendMascotMessageWithTyping("Эта команда пока не подключена.", MascotKnowledgeBase.GetStarterTopics().Take(3).ToArray());
                return;
            }

            AppendMascotMessageWithTyping("Выполняю команду... Подожди пару секунд!", null);
            string result = await action();
            IReadOnlyList<MascotTopic> related = tag switch
            {
                "reliable" => [MascotKnowledgeBase.GetById("deep_check")!, MascotKnowledgeBase.GetById("telegram")!],
                "all_in_one" => [MascotKnowledgeBase.GetById("telegram")!, MascotKnowledgeBase.GetById("modes")!],
                "deep_check" => [MascotKnowledgeBase.GetById("strategies")!, MascotKnowledgeBase.GetById("tspu_dnr")!],
                "restart_core" => [MascotKnowledgeBase.GetById("errors_reset")!, MascotKnowledgeBase.GetById("zapret_conflict")!],
                _ => [MascotKnowledgeBase.GetById("auto_select")!, MascotKnowledgeBase.GetById("telegram")!]
            };
            AppendMascotMessageWithTyping(result, related);
        }
        catch (Exception ex)
        {
            AppendMascotMessageWithTyping($"Не получилось выполнить: {ex.Message}", [MascotKnowledgeBase.GetById("errors_reset")!, MascotKnowledgeBase.GetById("zapret_conflict")!]);
        }
        finally
        {
            _isRunningCommand = false;
        }
    }

    private static Func<Task<string>>? _cmdAccessCheckProxy(Func<Task<string>>? fn) => fn;

    #endregion
}
