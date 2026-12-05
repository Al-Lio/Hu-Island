using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WinNotch.Services;

namespace WinNotch.Views;

public partial class HudOverlay : UserControl
{
    private VolumeService? _volumeService;
    private BrightnessService? _brightnessService;
    private DispatcherTimer? _dismissTimer;
    private HudType _currentType;
    private float _lastFraction;
    private bool _isDragging;
    private Border? _dragTrack;
    private bool _brightnessInteractionActive;

    private static readonly TimeSpan EnterDuration = TimeSpan.FromMilliseconds(180);
    private static readonly IEasingFunction EnterEase = new CubicEase { EasingMode = EasingMode.EaseOut };

    /// <summary>
    /// When false, Show() is a no-op. The host disables the inactive instance
    /// and also parks the top HUD while the expanded hub is open.
    /// </summary>
    public bool IsActive { get; set; } = true;

    /// <summary>Reflects the ShowVolumeHud setting.</summary>
    public bool VolumeHudEnabled { get; set; } = true;

    /// <summary>Reflects the ShowBrightnessHud setting.</summary>
    public bool BrightnessHudEnabled { get; set; } = true;

    private enum HudType { None, Volume, Brightness }

    public event Action? HudShown;
    public event Action? HudDismissed;

    public HudOverlay()
    {
        InitializeComponent();

        // The fill is proportional to the track width, which is 0 while the HUD
        // is collapsed — re-apply once layout produces a real width.
        if (SliderFill.Parent is Border track)
            track.SizeChanged += (_, _) => UpdateSliderFill(_lastFraction);
    }

    public void Bind(VolumeService volumeService, BrightnessService brightnessService)
    {
        _volumeService = volumeService;
        _brightnessService = brightnessService;

        // Callbacks can arrive on non-UI threads (CoreAudio/WMI) — never block
        // them. Local slider changes already run on the UI thread, so apply
        // those synchronously for a zero-latency label/fill update.
        volumeService.VolumeChanged += (volume, muted) =>
            RunOnUiThread(() =>
            {
                if (VolumeHudEnabled)
                    ShowVolume(volume, muted);
            });

        if (brightnessService.IsSupported)
        {
            brightnessService.BrightnessChanged += brightness =>
                RunOnUiThread(() =>
                {
                    if (!BrightnessHudEnabled) return;

                    // While the user drags, the pointer preview is authoritative:
                    // an echoed service value must not pull the number or fill
                    // backwards mid-drag.
                    if (_isDragging && _currentType == HudType.Brightness)
                        return;

                    ShowBrightness(brightness);
                });
        }
    }

    private void RunOnUiThread(Action action)
    {
        if (Dispatcher.CheckAccess())
            action();
        else
            Dispatcher.BeginInvoke(action);
    }

    private void BeginBrightnessInteraction()
    {
        if (_brightnessInteractionActive) return;
        _brightnessInteractionActive = true;
        _brightnessService?.BeginInteraction();
    }

    private void EndBrightnessInteraction()
    {
        if (!_brightnessInteractionActive) return;
        _brightnessInteractionActive = false;
        _brightnessService?.EndInteraction();
    }

    private void ShowVolume(float volume, bool muted)
    {
        _currentType = HudType.Volume;

        string icon = muted ? "🔇" : volume switch
        {
            < 0.01f => "🔇",
            < 0.33f => "🔈",
            < 0.66f => "🔉",
            _ => "🔊"
        };

        HudIcon.Text = icon;
        int percent = (int)(volume * 100);
        HudPercent.Text = muted ? "Mute" : $"{percent}%";
        UpdateSliderFill(muted ? 0 : volume);

        Show();
    }

    private void ShowBrightness(int brightness)
    {
        _currentType = HudType.Brightness;

        HudIcon.Text = brightness switch
        {
            < 33 => "🔅",
            _ => "🔆"
        };

        HudPercent.Text = $"{brightness}%";
        UpdateSliderFill(brightness / 100f);

        Show();
    }

    private void UpdateSliderFill(float fraction)
    {
        _lastFraction = fraction;
        if (SliderFill.Parent is Border parent && parent.ActualWidth > 0)
        {
            SliderFill.Width = Math.Max(0, fraction * parent.ActualWidth);
        }
    }

    private void Show()
    {
        if (!IsActive) return;

        // Only swap the notch centre on the hidden -> visible transition. A
        // drag emits many updates per second; re-raising HudShown on every move
        // would make the host restart its width spring each frame.
        if (Visibility != Visibility.Visible)
        {
            HudShown?.Invoke();
            Visibility = Visibility.Visible;
            PlayEnterAnimation();
        }

        if (_isDragging)
        {
            // Keep the HUD alive while the user holds the bar.
            _dismissTimer?.Stop();
            return;
        }

        RestartDismissTimer();
    }

    /// <summary>
    /// Soft entrance for the hidden -> visible swap: a quick fade, a small
    /// upward drift and a hair of scale, all on RenderTransform so the host's
    /// width spring is the only layout mover.
    /// </summary>
    private void PlayEnterAnimation()
    {
        ClearEnterAnimation();

        if (!SystemParameters.ClientAreaAnimation)
            return;

        var fade = new DoubleAnimation(0, 1, EnterDuration)
        {
            EasingFunction = EnterEase,
            FillBehavior = FillBehavior.Stop
        };
        var slide = new DoubleAnimation(3, 0, EnterDuration)
        {
            EasingFunction = EnterEase,
            FillBehavior = FillBehavior.Stop
        };
        var scale = new DoubleAnimation(0.985, 1, EnterDuration)
        {
            EasingFunction = EnterEase,
            FillBehavior = FillBehavior.Stop
        };

        BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        HudSlide.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
        HudScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale, HandoffBehavior.SnapshotAndReplace);
        HudScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale, HandoffBehavior.SnapshotAndReplace);
    }

    private void ClearEnterAnimation()
    {
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        HudSlide.BeginAnimation(TranslateTransform.YProperty, null);
        HudSlide.Y = 0;
        HudScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        HudScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        HudScale.ScaleX = 1;
        HudScale.ScaleY = 1;
    }

    private void RestartDismissTimer()
    {
        if (_dismissTimer == null)
        {
            _dismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _dismissTimer.Tick += (_, _) =>
            {
                _dismissTimer!.Stop();
                Dismiss();
            };
        }

        _dismissTimer.Stop();
        _dismissTimer.Start();
    }

    private void Dismiss()
    {
        if (Visibility != Visibility.Visible) return;

        Visibility = Visibility.Collapsed;
        _currentType = HudType.None;
        ClearEnterAnimation();
        HudDismissed?.Invoke();
    }

    /// <summary>
    /// Hides the HUD immediately (e.g. when the hub opens or the notch starts
    /// dragging) and restores the normal closed-notch centre.
    /// </summary>
    public void DismissNow()
    {
        _dismissTimer?.Stop();
        EndDrag(restartTimer: false);

        if (Visibility != Visibility.Visible)
            return;

        Dismiss();
    }

    private void OnSliderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border bar || bar.ActualWidth <= 0) return;

        _dismissTimer?.Stop();
        _isDragging = true;
        _dragTrack = bar;

        if (_currentType == HudType.Brightness)
            BeginBrightnessInteraction();

        bar.CaptureMouse();
        ApplyFractionFromPoint(bar, e.GetPosition(bar));
        e.Handled = true;
    }

    private void OnSliderMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDragging || _dragTrack == null) return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag();
            return;
        }

        ApplyFractionFromPoint(_dragTrack, e.GetPosition(_dragTrack));
        e.Handled = true;
    }

    private void OnSliderMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;

        if (_dragTrack != null)
            ApplyFractionFromPoint(_dragTrack, e.GetPosition(_dragTrack));

        EndDrag();
        e.Handled = true;
    }

    private void OnSliderLostCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        EndDrag();
    }

    private void ApplyFractionFromPoint(Border track, Point point)
    {
        if (track.ActualWidth <= 0) return;

        float fraction = (float)Math.Clamp(point.X / track.ActualWidth, 0, 1);

        // Update the local preview first: the label and fill must follow the
        // pointer even while the OS applies the change asynchronously.
        UpdateSliderFill(fraction);
        HudPercent.Text = $"{(int)Math.Round(fraction * 100)}%";

        switch (_currentType)
        {
            case HudType.Volume:
                _volumeService?.SetVolume(fraction);
                break;
            case HudType.Brightness:
                _brightnessService?.SetBrightness((int)Math.Round(fraction * 100));
                break;
        }
    }

    private void EndDrag(bool restartTimer = true)
    {
        if (!_isDragging && _dragTrack == null) return;

        bool wasDragging = _isDragging;
        _isDragging = false;

        if (_dragTrack?.IsMouseCaptured == true)
            _dragTrack.ReleaseMouseCapture();

        _dragTrack = null;

        EndBrightnessInteraction();

        // A drag that ended outside the track (or lost capture) must still
        // schedule its normal auto-dismiss, otherwise the HUD would stick.
        if (restartTimer && wasDragging && Visibility == Visibility.Visible)
            RestartDismissTimer();
    }
}
