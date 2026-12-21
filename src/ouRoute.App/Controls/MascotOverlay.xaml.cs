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

    private string _fullTypingText = string.Empty;
    private int _typingIndex;
    private TextBlock? _typingTextBlock;
    private IReadOnlyList<MascotTopic> _pendingRelatedTopics = [];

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
        RemoteProp.BeginAnimation(OpacityProperty, null);
        RemoteTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        BoredBubble.BeginAnimation(OpacityProperty, null);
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

        // Turn mascot toward the Connect button
        double faceSign = targetIsLeft ? -1.0 : 1.0;
        _mood = MascotMood.RemoteAction;
        BoredBubble.Visibility = Visibility.Collapsed;
        SleepZzzCanvas.Visibility = Visibility.Collapsed;

        RigScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(faceSign, TimeSpan.FromMilliseconds(140)));
        RigRotate.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(targetIsLeft ? -8 : 8, TimeSpan.FromMilliseconds(160)));

        RemoteLed.Fill = new SolidColorBrush(isActivating
            ? Color.FromRgb(0x4A, 0xDE, 0x80)
            : Color.FromRgb(0xEF, 0x44, 0x44));
        RemoteProp.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));

        // Press recoil animation
        var kick = new DoubleAnimationUsingKeyFrames();
        kick.KeyFrames.Add(new LinearDoubleKeyFrame(6, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140))));
        kick.KeyFrames.Add(new LinearDoubleKeyFrame(2, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260))));
        kick.KeyFrames.Add(new LinearDoubleKeyFrame(5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(390))));
        kick.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(600))));
        RemoteTranslate.BeginAnimation(TranslateTransform.XProperty, kick);

        // Fire 2 pixel signal waves traveling toward the Connect button
        double startX = mCx + (faceSign * 30);
        double startY = mCy + 6;
        SpawnSignalWave(startX, startY, buttonCenterInRoot.X, buttonCenterInRoot.Y, isActivating, delayMs: 120);
        SpawnSignalWave(startX, startY, buttonCenterInRoot.X, buttonCenterInRoot.Y, isActivating, delayMs: 260);

        var restore = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(820) };
        restore.Tick += (_, _) =>
        {
            restore.Stop();
            RemoteProp.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180)));
            RigScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)));
            if (_enabled && !_typeTimer.IsEnabled && _mood == MascotMood.RemoteAction)
                ApplyMoodVisual(MascotMood.Idle);
        };
        restore.Start();
    }

    public void TriggerRoyalCelebrate()
    {
        if (!_enabled || !_isPro || !IsLoaded) return;
        NotifyActivity();
        _mood = MascotMood.RoyalCelebrate;

        var hop = new DoubleAnimationUsingKeyFrames();
        hop.KeyFrames.Add(new LinearDoubleKeyFrame(-16, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160))));
        hop.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(300))));
        hop.KeyFrames.Add(new LinearDoubleKeyFrame(-11, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(450))));
        hop.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(620))));
        RigTranslate.BeginAnimation(TranslateTransform.YProperty, hop);

        for (int i = 0; i < 6; i++)
            SpawnGoldenSparkle(burst: true);

        var done = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        done.Tick += (_, _) =>
        {
            done.Stop();
            if (_enabled && !_typeTimer.IsEnabled && _mood == MascotMood.RoyalCelebrate)
                ApplyMoodVisual(MascotMood.Idle);
        };
        done.Start();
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

        Canvas.SetLeft(MascotHost, left);
        Canvas.SetTop(MascotHost, top);
    }

    private void MascotHost_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_mood == MascotMood.Sleeping)
            NotifyActivity();
    }

    private void MascotHost_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) { }

    private void MascotHost_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_enabled) return;
        NotifyActivity();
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

        // Playful swing tilt while held by the scruff
        double vx = current.X - _lastDragX;
        _lastDragX = current.X;
        double targetAngle = Math.Clamp(-vx * 1.4, -22, 22);
        RigRotate.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(targetAngle, TimeSpan.FromMilliseconds(90)));
        RigScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.95, TimeSpan.FromMilliseconds(90)));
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

            // Settle swing back to upright
            RigRotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, TimeSpan.FromMilliseconds(220)) { EasingFunction = new ElasticEase { Oscillations = 1, Springiness = 5 } });
            RigScale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180)));
            ApplyMoodVisual(MascotMood.Idle);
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
        }
        else if (idleSec >= BoredDelaySec)
        {
            if (_mood != MascotMood.Bored)
                ApplyMoodVisual(MascotMood.Bored);
        }
    }

    private void ApplyMoodVisual(MascotMood next)
    {
        _mood = next;
        BoredBubble.Visibility = Visibility.Collapsed;
        SleepZzzCanvas.Visibility = Visibility.Collapsed;
        TalkWavesCanvas.Visibility = Visibility.Collapsed;

        // Stop existing loops cleanly before starting next mood
        RigRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        RigTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        RigScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        RigScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);

        switch (next)
        {
            case MascotMood.Idle:
            {
                var breathe = new DoubleAnimation(1.0, 1.032, TimeSpan.FromMilliseconds(1550))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                var sway = new DoubleAnimation(-1.6, 1.6, TimeSpan.FromMilliseconds(2400))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                RigScale.BeginAnimation(ScaleTransform.ScaleYProperty, breathe);
                RigRotate.BeginAnimation(RotateTransform.AngleProperty, sway);
                break;
            }
            case MascotMood.Bored:
            {
                BoredBubbleText.Text = _rng.Next(2) == 0 ? "..." : "?";
                BoredBubble.Visibility = Visibility.Visible;
                BoredBubble.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));

                var rock = new DoubleAnimation(-7.5, 7.5, TimeSpan.FromMilliseconds(1100))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                RigRotate.BeginAnimation(RotateTransform.AngleProperty, rock);
                break;
            }
            case MascotMood.Sleeping:
            {
                SleepZzzCanvas.Visibility = Visibility.Visible;
                RigRotate.BeginAnimation(RotateTransform.AngleProperty,
                    new DoubleAnimation(86, TimeSpan.FromMilliseconds(480)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
                RigTranslate.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(18, TimeSpan.FromMilliseconds(480)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

                var slowBreath = new DoubleAnimation(0.985, 1.028, TimeSpan.FromMilliseconds(2100))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };
                RigScale.BeginAnimation(ScaleTransform.ScaleYProperty, slowBreath);
                SpawnSleepZ();
                break;
            }
            case MascotMood.Talking:
            {
                TalkWavesCanvas.Visibility = Visibility.Visible;
                _talkAnimVariant = (_talkAnimVariant + 1) % 3;

                if (_talkAnimVariant == 0)
                {
                    var hop = new DoubleAnimation(0, -6.5, TimeSpan.FromMilliseconds(170))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever
                    };
                    RigTranslate.BeginAnimation(TranslateTransform.YProperty, hop);
                }
                else if (_talkAnimVariant == 1)
                {
                    var tilt = new DoubleAnimation(-6.5, 6.5, TimeSpan.FromMilliseconds(210))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever
                    };
                    RigRotate.BeginAnimation(RotateTransform.AngleProperty, tilt);
                }
                else
                {
                    var bounce = new DoubleAnimation(0, -4.5, TimeSpan.FromMilliseconds(140))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever
                    };
                    var wobble = new DoubleAnimation(-4, 4, TimeSpan.FromMilliseconds(280))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever
                    };
                    RigTranslate.BeginAnimation(TranslateTransform.YProperty, bounce);
                    RigRotate.BeginAnimation(RotateTransform.AngleProperty, wobble);
                }

                SpawnTalkWave();
                break;
            }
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
        Canvas.SetLeft(tb, 46 + _rng.Next(-8, 12));
        Canvas.SetTop(tb, 38);
        SleepZzzCanvas.Children.Add(tb);

        var moveY = new DoubleAnimation(38, -6, TimeSpan.FromMilliseconds(1900));
        var moveX = new DoubleAnimation(Canvas.GetLeft(tb), Canvas.GetLeft(tb) + _rng.Next(8, 20), TimeSpan.FromMilliseconds(1900));
        var fade = new DoubleAnimation(0.95, 0, TimeSpan.FromMilliseconds(1900));
        fade.Completed += (_, _) => SleepZzzCanvas.Children.Remove(tb);
        tb.BeginAnimation(Canvas.TopProperty, moveY);
        tb.BeginAnimation(Canvas.LeftProperty, moveX);
        tb.BeginAnimation(OpacityProperty, fade);
    }

    private void SpawnTalkWave()
    {
        var glyph = new TextBlock
        {
            Text = _rng.Next(2) == 0 ? "♪" : "~",
            FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"),
            FontWeight = FontWeights.Bold,
            FontSize = 11,
            Foreground = (Brush)FindResource("MdPrimaryBrush")
        };
        double sx = _rng.Next(2) == 0 ? 6 : 78;
        Canvas.SetLeft(glyph, sx);
        Canvas.SetTop(glyph, 32);
        TalkWavesCanvas.Children.Add(glyph);

        var moveY = new DoubleAnimation(32, 12, TimeSpan.FromMilliseconds(720));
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

        double x = _rng.Next(4, 84);
        double y = burst ? _rng.Next(8, 56) : _rng.Next(2, 68);
        Canvas.SetLeft(star, x);
        Canvas.SetTop(star, y);
        ProSparklesCanvas.Children.Add(star);

        int dur = burst ? 900 : 1200;
        var moveY = new DoubleAnimation(y, y - (burst ? 24 : 14), TimeSpan.FromMilliseconds(dur));
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(dur * 0.25))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(dur))));
        fade.Completed += (_, _) => ProSparklesCanvas.Children.Remove(star);

        star.BeginAnimation(Canvas.TopProperty, moveY);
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
        BubbleScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        BubbleScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

        if (!_hasGreeted)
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
