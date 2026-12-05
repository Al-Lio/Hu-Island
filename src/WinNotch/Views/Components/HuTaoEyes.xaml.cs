using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace WinNotch.Views.Components;

/// <summary>
/// Hu Tao's reflective eyes: a five-petal cream pupil over a crimson-amber iris.
/// Follows the desktop cursor, blinks on its own, dozes off after 20 s of AFK,
/// and greets the user with a brief "^^" and a wave when the cursor comes back.
/// </summary>
public partial class HuTaoEyes : UserControl
{
    private static readonly TimeSpan IdleThreshold = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan BlinkDuration = TimeSpan.FromMilliseconds(155);

    // The flower pupil must stay clear of the 14x18 eye clipping geometry.
    private const double MaxOffset = 2.0;
    // A cursor parked at the middle of the screen means "neutral", not "look up".
    private const double ScreenCenterDeadZone = 12.0;

    private readonly DispatcherTimer _gazeTimer;
    private readonly DispatcherTimer _idleTimer;
    private readonly Random _random = new();

    private bool _loaded;
    private bool _active = true;
    private bool _sleeping;
    private bool _blinking;
    private bool _happy;
    private DateTime _happyUntil;
    private bool _hasCursor;
    private bool _cursorMoved;
    private System.Drawing.Point _lastCursor;

    private DateTime _lastActivity = DateTime.UtcNow;
    private DateTime _nextBlink = DateTime.UtcNow.AddSeconds(2.4);
    private DateTime _blinkStarted;

    private double _gazeX;
    private double _gazeY;
    private double _targetX;
    private double _targetY;
    private double _scaleY = 1.0;

    /// <summary>Zeros out the animation cost when the notch is expanded.</summary>
    public bool IsActive
    {
        get => _active;
        set
        {
            if (_active == value) return;
            _active = value;
            if (!_loaded) return;
            if (value) Start(); else Stop();
        }
    }

    public HuTaoEyes()
    {
        InitializeComponent();

        _gazeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _gazeTimer.Tick += (_, _) => OnGazeTick();

        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _idleTimer.Tick += (_, _) => OnIdleTick();

        Loaded += (_, _) =>
        {
            _loaded = true;
            // Neutral default: both flower pupils sit exactly at X=0/Y=0,
            // i.e. the centre of their own eyeball, before any cursor input.
            _gazeX = _gazeY = _targetX = _targetY = 0;
            LeftGaze.X = LeftGaze.Y = RightGaze.X = RightGaze.Y = 0;
            if (_active) Start();
        };
        Unloaded += (_, _) => Stop();
    }

    private void Start()
    {
        _lastActivity = DateTime.UtcNow;
        _nextBlink = DateTime.UtcNow.AddSeconds(2.4);
        _gazeTimer.Start();
        _idleTimer.Start();
    }

    private void Stop()
    {
        _gazeTimer.Stop();
        _idleTimer.Stop();
    }

    private void OnGazeTick()
    {
        if (_active)
            UpdateGazeTarget();
        else
        {
            _targetX = 0;
            _targetY = 0;
        }

        _gazeX += (_targetX - _gazeX) * 0.18;
        _gazeY += (_targetY - _gazeY) * 0.18;

        LeftGaze.X = _gazeX;
        LeftGaze.Y = _gazeY;
        RightGaze.X = _gazeX;
        RightGaze.Y = _gazeY;

        var now = DateTime.UtcNow;
        if (_happy && now >= _happyUntil)
            EndHappy();

        double targetScale = 1.0;

        if (_sleeping)
        {
            targetScale = 0.07;
        }
        else
        {
            if (!_happy && !_blinking && now >= _nextBlink)
            {
                _blinking = true;
                _blinkStarted = now;
                _nextBlink = now.AddSeconds(2.2 + (_random.NextDouble() * 3.8));
            }

            if (_blinking)
            {
                double t = (now - _blinkStarted).TotalMilliseconds / BlinkDuration.TotalMilliseconds;
                if (t >= 1.0)
                {
                    _blinking = false;
                }
                else
                {
                    targetScale = 1.0 - (Math.Sin(Math.PI * t) * 0.94);
                }
            }
        }

        _scaleY += (targetScale - _scaleY) * 0.62;
        LeftBlink.ScaleY = _scaleY;
        RightBlink.ScaleY = _scaleY;
    }

    private void UpdateGazeTarget()
    {
        // Before the first real movement the pupil stays exactly at X=0/Y=0.
        if (!IsVisible || ActualWidth <= 0 || ActualHeight <= 0 || !_cursorMoved)
        {
            _targetX = 0;
            _targetY = 0;
            return;
        }

        try
        {
            var physical = System.Windows.Forms.Cursor.Position;

            // A cursor resting in the middle of the display is the neutral
            // position; without this, a top-docked notch would look upward.
            var screen = System.Windows.Forms.Screen.FromPoint(physical).Bounds;
            double screenCenterX = screen.Left + screen.Width / 2.0;
            double screenCenterY = screen.Top + screen.Height / 2.0;
            if (Math.Abs(physical.X - screenCenterX) <= ScreenCenterDeadZone &&
                Math.Abs(physical.Y - screenCenterY) <= ScreenCenterDeadZone)
            {
                _targetX = 0;
                _targetY = 0;
                return;
            }

            // Origin (0,0) is the visual midpoint of the two eyes on screen.
            // PointToScreen keeps this exact even when the notch is side-docked
            // or the window is moved by drag/snap.
            Point centerOnScreen = PointToScreen(new Point(ActualWidth / 2.0, ActualHeight / 2.0));

            // Cursor.Position is in physical pixels while layout is in DIPs.
            // Bring both points into the same DIP space before subtracting,
            // otherwise DPI scaling skews every look toward one side.
            Point center = PointFromScreen(centerOnScreen);
            Point cursor = PointFromScreen(new Point(physical.X, physical.Y));

            double dx = cursor.X - center.X;
            double dy = cursor.Y - center.Y;

            // Symmetric travel: left/centre/right and down are all reachable.
            // Clamp the offset as a vector, not per axis, so the flower pupil
            // can never touch the edge of the 14x18 eye (max 2.5 px total).
            const double range = 220.0;
            double x = Math.Clamp(dx / range, -1.0, 1.0);
            double y = Math.Clamp(dy / range, -1.0, 1.0);
            double length = Math.Sqrt((x * x) + (y * y));
            if (length > 1.0)
            {
                x /= length;
                y /= length;
            }

            _targetX = x * MaxOffset;
            _targetY = y * MaxOffset;
        }
        catch
        {
            _targetX = 0;
            _targetY = 0;
        }
    }

    private void OnIdleTick()
    {
        var cursor = System.Windows.Forms.Cursor.Position;
        var now = DateTime.UtcNow;

        if (!_hasCursor)
        {
            _hasCursor = true;
            _lastCursor = cursor;
            _lastActivity = now;
            return;
        }

        bool moved = Math.Abs(cursor.X - _lastCursor.X) > 1 ||
                     Math.Abs(cursor.Y - _lastCursor.Y) > 1;

        if (moved)
        {
            _cursorMoved = true;
            _lastCursor = cursor;
            _lastActivity = now;

            if (_sleeping)
                WakeUp();
        }

        if (!_sleeping && now - _lastActivity >= IdleThreshold)
            FallAsleep();
    }

    private void FallAsleep()
    {
        EndHappy();
        _sleeping = true;
        _blinking = false;
        LeftLid.Opacity = 1;
        RightLid.Opacity = 1;
    }

    private void WakeUp()
    {
        _sleeping = false;
        _blinking = false;
        _nextBlink = DateTime.UtcNow.AddSeconds(2.4);
        LeftLid.Opacity = 0;
        RightLid.Opacity = 0;
        _scaleY = 1.0;
        LeftBlink.ScaleY = 1.0;
        RightBlink.ScaleY = 1.0;

        // First 1.5 s: hide the whole eyeball (iris, lash and dark shadow) and
        // leave only two clean amber arcs plus a small wave.
        _happy = true;
        _happyUntil = DateTime.UtcNow.AddMilliseconds(1500);
        NormalLeft.Visibility = Visibility.Collapsed;
        NormalRight.Visibility = Visibility.Collapsed;
        HappyLeft.Visibility = Visibility.Visible;
        HappyRight.Visibility = Visibility.Visible;
        WaveIcon.Visibility = Visibility.Visible;

        ShowGreeting();
    }

    private void EndHappy()
    {
        if (!_happy) return;
        _happy = false;
        NormalLeft.Visibility = Visibility.Visible;
        NormalRight.Visibility = Visibility.Visible;
        HappyLeft.Visibility = Visibility.Collapsed;
        HappyRight.Visibility = Visibility.Collapsed;
        WaveIcon.Visibility = Visibility.Collapsed;
        HappyLeft.Opacity = 0;
        HappyRight.Opacity = 0;
        WaveIcon.Opacity = 0;
        _nextBlink = DateTime.UtcNow.AddSeconds(1.4);
    }

    private void ShowGreeting()
    {
        ShowTransient(HappyLeft);
        ShowTransient(HappyRight);
        ShowTransient(WaveIcon);
    }

    private static void ShowTransient(UIElement element)
    {
        element.Visibility = Visibility.Visible;
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = 0;

        var animation = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(1500)
        };
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(110))));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1350))));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1500))));
        animation.Completed += (_, _) =>
        {
            element.Visibility = Visibility.Collapsed;
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = 0;
        };

        element.BeginAnimation(OpacityProperty, animation);
    }
}
