using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WinNotch.Models;
using WinNotch.Services;

namespace WinNotch.Views;

/// <summary>
/// The expanded notch hub: five fully offline features in one compact surface,
/// switched with the bottom pill dock or the side chevrons.
/// </summary>
public partial class HubView : UserControl
{
    private static readonly string[] PageTitles =
    {
        "Universal Player",
        "To-Do List",
        "File Shelf",
        "Pomodoro",
        "Sound & Display"
    };

    private readonly TodoService _todo = new();
    private readonly PomodoroService _pomodoro = new();
    private readonly DispatcherTimer _clockTimer;

    private MediaService? _media;
    private ShelfService? _shelf;
    private VolumeService? _volume;
    private BrightnessService? _brightness;

    private int _pageIndex;
    private bool _pageReady;
    // One physical wheel notch is one section, never a two- or three-page jump.
    // A longer beat keeps rapid back-and-forth scrolling from stacking tab
    // changes, while a genuinely separate scroll still starts immediately.
    private static readonly TimeSpan WheelSectionCooldown = TimeSpan.FromMilliseconds(200);
    private DateTime _lastWheelSectionChange = DateTime.MinValue;

    // Incoming page settles over 420 ms; the outgoing page gets a little more
    // room (490 ms) so it glides well past the frame edge while fading. The
    // longer travel (40 px) reads as a clear slide-through, not a local nudge.
    private static readonly TimeSpan PageEnterDuration = TimeSpan.FromMilliseconds(420);
    private static readonly TimeSpan PageExitDuration = TimeSpan.FromMilliseconds(490);
    private static readonly IEasingFunction PageSlideEase = new QuinticEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction PageFadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };
    // Long enough to visibly cross the frame edge, still clipped by the page
    // row's ClipToBounds so the motion leaves a clean edge.
    private const double PageSlideOffset = 40;
    private const double PageScaleFrom = 0.99;

    // Pages still fading out, keyed by the transition version that owns their
    // exit. A rapid click/wheel burst can leave more than one page mid-exit, so
    // each resolves independently rather than being cut short.
    private readonly Dictionary<FrameworkElement, int> _exitingPages = new();
    private int _pageTransitionVersion;
    private double _lastProgress;
    private bool _isSeeking;
    private bool _syncingVolume;
    private bool _volumeDragging;
    private bool _syncingBrightness;
    private bool _brightnessDragging;
    private TodoItem? _editingTodo;

    /// <summary>Raised when the user taps a gear: toggles inline settings open/closed.</summary>
    public event Action? SettingsToggleRequested;

    /// <summary>Raised when any feature tab is selected, so settings can close.</summary>
    public event Action? PageChanged;

    /// <summary>Raised once when the Pomodoro timer reaches 00:00.</summary>
    public event Action<PomodoroPhase>? PomodoroCompleted;

    /// <summary>Overlay host must drop WS_EX_NOACTIVATE before text entry can work.</summary>
    public event Action? RequestInputFocus;

    /// <summary>Overlay host restores WS_EX_NOACTIVATE once text entry is finished.</summary>
    public event Action? ReleaseInputFocus;

    public HubView()
    {
        InitializeComponent();

        TodoList.ItemsSource = _todo.Items;
        _todo.Changed += () => Dispatcher.BeginInvoke(new Action(RefreshTodo));

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();
        UpdateClock();

        MediaProgressTrack.SizeChanged += (_, _) => UpdateProgressBar(_lastProgress);

        // Brightness drag bookkeeping: while the thumb is held, the pointer
        // owns its position and the service must ignore WMI echoes.
        BrightnessSlider.AddHandler(
            Thumb.DragStartedEvent,
            new DragStartedEventHandler(OnBrightnessDragStarted));
        BrightnessSlider.AddHandler(
            Thumb.DragCompletedEvent,
            new DragCompletedEventHandler(OnBrightnessDragCompleted));

        // Volume drag bookkeeping: WASAPI notifications can land a frame or two
        // behind the pointer, so the held thumb stays authoritative until release.
        foreach (var slider in new[] { VolumeSlider, SoundVolumeSlider })
        {
            slider.AddHandler(
                Thumb.DragStartedEvent,
                new DragStartedEventHandler(OnVolumeDragStarted));
            slider.AddHandler(
                Thumb.DragCompletedEvent,
                new DragCompletedEventHandler(OnVolumeDragCompleted));
        }

        Loaded += (_, _) => _clockTimer.Start();
        Unloaded += (_, _) => _clockTimer.Stop();

        _pomodoro.StateChanged += UpdatePomodoro;
        _pomodoro.Completed += phase => PomodoroCompleted?.Invoke(phase);
        RefreshTodo();
        UpdatePomodoro();
        _pageReady = false;
        SetPage(0);
    }

    public void Bind(MediaService media, ShelfService shelf, VolumeService volume, BrightnessService brightness)
    {
        _media = media;
        _shelf = shelf;
        _volume = volume;
        _brightness = brightness;

        ShelfPanel.Bind(shelf);
        HookMedia();
        HookVolume();
        HookBrightness();
    }

    // ═══════════════════════════════════════════════════════════════
    //  Media (Windows SMTC — works with browsers, Spotify, any player)
    // ═══════════════════════════════════════════════════════════════

    private void HookMedia()
    {
        if (_media == null) return;

        var info = _media.MediaInfo;
        info.PropertyChanged += (_, e) => Dispatcher.BeginInvoke(new Action(() => UpdateMedia(e.PropertyName)));
        _media.SessionChanged += () => Dispatcher.BeginInvoke(new Action(() => UpdateMedia(null)));

        UpdateMedia(null);
    }

    private void UpdateMedia(string? propertyName)
    {
        if (_media == null) return;

        var info = _media.MediaInfo;
        bool hasMedia = info.HasMedia;

        MediaContent.Visibility = hasMedia ? Visibility.Visible : Visibility.Collapsed;
        MediaNoPanel.Visibility = hasMedia ? Visibility.Collapsed : Visibility.Visible;

        if (!hasMedia)
            return;

        MediaAlbumImage.Source = info.AlbumArt;
        MediaTitleText.Text = string.IsNullOrWhiteSpace(info.Title) ? "Unknown title" : info.Title;
        MediaArtistText.Text = string.IsNullOrWhiteSpace(info.Artist) ? "Unknown artist" : info.Artist;
        MediaAlbumText.Text = info.AlbumTitle;

        MediaPlayIcon.Text = info.IsPlaying ? "⏸" : "▶";

        MediaShuffleIcon.Opacity = info.IsShuffle ? 1.0 : 0.45;
        MediaRepeatIcon.Text = info.RepeatMode == 2 ? "↻¹" : "↻";
        MediaRepeatIcon.Opacity = info.RepeatMode > 0 ? 1.0 : 0.45;

        MediaDurationText.Text = FormatTime(info.Duration);

        // While dragging, the local preview owns the fill + elapsed label so
        // automatic position ticks cannot yank the thumb back.
        if (!_isSeeking)
        {
            MediaElapsedText.Text = FormatTime(info.Position);
            _lastProgress = info.ProgressPercent;
            UpdateProgressBar(_lastProgress);
        }
    }

    private void UpdateProgressBar(double percent)
    {
        double width = MediaProgressTrack.ActualWidth;
        if (width <= 0 || double.IsNaN(width) || double.IsInfinity(width)) return;

        MediaProgressFill.Width = Math.Max(0, Math.Min(percent, 1.0) * width);
    }

    private static string FormatTime(TimeSpan value)
    {
        if (value < TimeSpan.Zero) value = TimeSpan.Zero;
        return value.Hours > 0
            ? $"{value.Hours}:{value.Minutes:D2}:{value.Seconds:D2}"
            : $"{value.Minutes}:{value.Seconds:D2}";
    }

    private async void OnMediaPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (_media != null) await _media.PlayPauseAsync();
    }

    private async void OnMediaNextClick(object sender, RoutedEventArgs e)
    {
        if (_media != null) await _media.NextAsync();
    }

    private async void OnMediaPrevClick(object sender, RoutedEventArgs e)
    {
        if (_media != null) await _media.PreviousAsync();
    }

    private async void OnMediaShuffleClick(object sender, RoutedEventArgs e)
    {
        if (_media != null) await _media.ToggleShuffleAsync();
    }

    private async void OnMediaRepeatClick(object sender, RoutedEventArgs e)
    {
        if (_media != null) await _media.CycleRepeatAsync();
    }

    private void OnMediaProgressMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_media == null || _media.MediaInfo.Duration <= TimeSpan.Zero) return;

        _isSeeking = true;
        _media.BeginSeek();
        MediaProgressTrack.CaptureMouse();
        PreviewSeek(e.GetPosition(MediaProgressTrack).X);
        e.Handled = true;
    }

    private void OnMediaProgressMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isSeeking || e.LeftButton != MouseButtonState.Pressed) return;
        PreviewSeek(e.GetPosition(MediaProgressTrack).X);
    }

    private async void OnMediaProgressMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isSeeking || _media == null) return;

        double percent = PreviewSeek(e.GetPosition(MediaProgressTrack).X);
        EndSeeking();

        var target = TimeSpan.FromTicks((long)(percent * _media.MediaInfo.Duration.Ticks));
        await _media.EndSeekAsync(target);
        e.Handled = true;
    }

    private void OnMediaProgressLostCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        // Mouse capture lost without a committed seek (alt-tab, window moved):
        // abort cleanly and let the automatic position resume.
        if (!_isSeeking) return;
        EndSeeking();
        _media?.CancelSeek();
    }

    private void EndSeeking()
    {
        if (!_isSeeking) return;
        _isSeeking = false;
        if (MediaProgressTrack.IsMouseCaptured)
            MediaProgressTrack.ReleaseMouseCapture();
    }

    private double PreviewSeek(double x)
    {
        double width = MediaProgressTrack.ActualWidth;
        if (width <= 0 || double.IsNaN(width) || double.IsInfinity(width) || _media == null)
            return _lastProgress;

        double percent = Math.Clamp(x / width, 0, 1);
        _lastProgress = percent;
        UpdateProgressBar(percent);
        MediaElapsedText.Text = FormatTime(
            TimeSpan.FromTicks((long)(percent * _media.MediaInfo.Duration.Ticks)));
        return percent;
    }

    // ═══════════════════════════════════════════════════════════════
    //  Volume & brightness
    // ═══════════════════════════════════════════════════════════════

    private void HookVolume()
    {
        if (_volume == null) return;

        // CoreAudio callbacks can arrive off the UI thread; local slider changes
        // are already on it, so sync those synchronously (no queued stale ticks).
        _volume.VolumeChanged += (value, muted) =>
            RunOnUiThread(() => SyncVolume(value, muted));

        SyncVolume(_volume.Volume, _volume.IsMuted);
    }

    private void RunOnUiThread(Action action)
    {
        if (Dispatcher.CheckAccess())
            action();
        else
            Dispatcher.BeginInvoke(action);
    }

    private void SyncVolume(float volume, bool muted)
    {
        // While a volume thumb is held the pointer owns the slider and label.
        // CoreAudio echoes from the previous frame would otherwise tug the thumb
        // backwards during a fast drag; the release handler re-syncs it.
        if (_volumeDragging) return;

        _syncingVolume = true;
        VolumeSlider.Value = volume * 100.0;
        SoundVolumeSlider.Value = volume * 100.0;
        _syncingVolume = false;

        string label = muted ? "Mute" : $"{(int)Math.Round(volume * 100)}%";
        VolumeValueText.Text = label;
        SoundVolumeValue.Text = label;

        MuteIcon.Text = muted ? "🔇" : "🔊";
        SoundVolumeIcon.Text = muted ? "🔇" : "🔊";
    }

    private void OnVolumeDragStarted(object sender, DragStartedEventArgs e)
    {
        _volumeDragging = true;
    }

    private void OnVolumeDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _volumeDragging = false;
        if (_volume != null)
            SyncVolume(_volume.Volume, _volume.IsMuted);
    }

    private void OnVolumeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingVolume || _volume == null) return;

        _syncingVolume = true;
        if (ReferenceEquals(sender, VolumeSlider))
            SoundVolumeSlider.Value = e.NewValue;
        else
            VolumeSlider.Value = e.NewValue;
        _syncingVolume = false;

        string label = $"{(int)Math.Round(e.NewValue)}%";
        VolumeValueText.Text = label;
        SoundVolumeValue.Text = label;

        _volume.SetVolume((float)(e.NewValue / 100.0));
    }

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        _volume?.ToggleMute();
    }

    private void HookBrightness()
    {
        if (_brightness == null) return;

        if (!_brightness.IsSupported)
        {
            BrightnessSlider.IsEnabled = false;
            BrightnessValue.Text = "—";
            return;
        }

        _brightness.BrightnessChanged += value =>
            RunOnUiThread(() => SyncBrightness(value));

        SyncBrightness(_brightness.Brightness);
    }

    private void SyncBrightness(int value)
    {
        // While the user drags — or while our own optimistic SetBrightness is
        // echoing back — the pointer and the local label are authoritative.
        // Writing the integer service value back into the slider would
        // quantise it every frame and fight the drag, which reads as lag.
        if (_brightnessDragging || _syncingBrightness)
            return;

        _syncingBrightness = true;
        BrightnessSlider.Value = value;
        _syncingBrightness = false;

        BrightnessValue.Text = $"{value}%";
    }

    private void OnBrightnessSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingBrightness || _brightness == null) return;

        int value = (int)Math.Round(e.NewValue);
        BrightnessValue.Text = $"{value}%";

        // The label is already optimistic. Treat this change as authoritative
        // so the synchronous BrightnessChanged callback does not push a
        // rounded value back into the slider mid-drag.
        _syncingBrightness = true;
        try
        {
            _brightness.SetBrightness(value);
        }
        finally
        {
            _syncingBrightness = false;
        }
    }

    private void OnBrightnessDragStarted(object sender, DragStartedEventArgs e)
    {
        _brightnessDragging = true;
        _brightness?.BeginInteraction();
    }

    private void OnBrightnessDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _brightnessDragging = false;
        _brightness?.EndInteraction();

        // Snap the thumb and label to the integer level the service settled on.
        if (_brightness != null)
            SyncBrightness(_brightness.Brightness);
    }

    // ═══════════════════════════════════════════════════════════════
    //  To-do list (local JSON)
    // ═══════════════════════════════════════════════════════════════

    public void RefreshTodo()
    {
        int done = _todo.DoneCount;
        int total = _todo.TotalCount;

        TodoProgressText.Text = $"{done}/{total}";
        bool empty = total == 0;
        TodoEmptyPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        TodoList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnTodoAddClick(object sender, RoutedEventArgs e)
    {
        RequestInputFocus?.Invoke();
        TodoHintText.Visibility = Visibility.Collapsed;
        _editingTodo = null;
        TodoComposerText.Text = string.Empty;
        ShowComposer();
    }

    private void OnTodoEditClick(object sender, RoutedEventArgs e)
    {
        // Never silently fall back to the first row: the user must pick a task.
        var selected = TodoList.SelectedItem as TodoItem;
        if (selected == null)
        {
            TodoHintText.Visibility = Visibility.Visible;
            return;
        }

        TodoHintText.Visibility = Visibility.Collapsed;
        RequestInputFocus?.Invoke();
        _editingTodo = selected;
        TodoList.SelectedItem = selected;
        TodoComposerText.Text = selected.Text;
        ShowComposer();
    }

    private void ShowComposer()
    {
        TodoComposer.Visibility = Visibility.Visible;
        RequestInputFocus?.Invoke();
        TodoComposerText.Focus();
        TodoComposerText.CaretIndex = TodoComposerText.Text.Length;
        TodoComposerText.SelectAll();
    }

    private void OnTodoComposerGotFocus(object sender, RoutedEventArgs e)
        => RequestInputFocus?.Invoke();

    private void OnTodoComposerPreviewMouseDown(object sender, MouseButtonEventArgs e)
        => RequestInputFocus?.Invoke();

    private void OnTodoSaveClick(object sender, RoutedEventArgs e) => CommitTodoComposer();

    private void OnTodoComposerKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitTodoComposer();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CloseComposer();
            e.Handled = true;
        }
    }

    private void CommitTodoComposer()
    {
        var text = TodoComposerText.Text.Trim();
        if (text.Length == 0)
        {
            CloseComposer();
            return;
        }

        if (_editingTodo == null)
            _todo.Add(text);
        else
            _todo.Update(_editingTodo, text);

        _editingTodo = null;
        CloseComposer();
        RefreshTodo();
    }

    private void OnTodoCancelClick(object sender, RoutedEventArgs e) => CloseComposer();

    private void CloseComposer()
    {
        TodoComposer.Visibility = Visibility.Collapsed;
        TodoComposerText.Text = string.Empty;
        _editingTodo = null;
        TodoList.SelectedItem = null;
        ReleaseInputFocus?.Invoke();
    }

    private void OnDeleteTodoClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TodoItem item })
            _todo.Remove(item);
    }

    private void OnTodoSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count == 0 || e.AddedItems[0] is not TodoItem selected)
            return;

        TodoHintText.Visibility = Visibility.Collapsed;

        // While the edit composer is open, clicking another row retargets the
        // save operation and replaces the text immediately.
        if (TodoComposer.Visibility != Visibility.Visible || _editingTodo == null ||
            ReferenceEquals(_editingTodo, selected))
            return;

        _editingTodo = selected;
        TodoComposerText.Text = selected.Text;
        RequestInputFocus?.Invoke();
        TodoComposerText.Focus();
        TodoComposerText.CaretIndex = TodoComposerText.Text.Length;
        TodoComposerText.SelectAll();
    }

    // ═══════════════════════════════════════════════════════════════
    //  Offline Pomodoro
    // ═══════════════════════════════════════════════════════════════

    private void OnPomoPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse(tag, out PomodoroPhase phase))
            _pomodoro.SelectPreset(phase);
    }

    private void OnPomoAdjustClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out int delta))
            _pomodoro.AdjustDuration(delta);
    }

    private void OnPomoMinutesPreviewMouseDown(object sender, MouseButtonEventArgs e)
        => RequestInputFocus?.Invoke();

    private void OnPomoMinutesGotFocus(object sender, RoutedEventArgs e)
    {
        RequestInputFocus?.Invoke();
        PomoMinutesText.SelectAll();
    }

    private void OnPomoMinutesLostFocus(object sender, RoutedEventArgs e)
    {
        CommitPomoMinutes();
        ReleaseInputFocus?.Invoke();
    }

    private void OnPomoMinutesKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitPomoMinutes();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            PomoMinutesText.Text = _pomodoro.GetMinutes(_pomodoro.Phase)
                .ToString(CultureInfo.InvariantCulture);
            e.Handled = true;
        }
    }

    private void CommitPomoMinutes()
    {
        int current = _pomodoro.GetMinutes(_pomodoro.Phase);
        if (!int.TryParse(PomoMinutesText.Text.Trim(), out int minutes))
            minutes = current;

        if (!_pomodoro.SetDuration(_pomodoro.Phase, minutes))
            minutes = current;

        PomoMinutesText.Text = _pomodoro.GetMinutes(_pomodoro.Phase)
            .ToString(CultureInfo.InvariantCulture);
    }

    private void OnPomoStartPauseClick(object sender, RoutedEventArgs e) => _pomodoro.Toggle();

    private void OnPomoResetClick(object sender, RoutedEventArgs e) => _pomodoro.Reset();

    private void UpdatePomodoro()
    {
        var remaining = _pomodoro.Remaining;
        PomoTimeText.Text = _pomodoro.Duration.TotalMinutes >= 60
            ? $"{(int)remaining.TotalHours:D2}:{remaining.Minutes:D2}:{remaining.Seconds:D2}"
            : $"{(int)remaining.TotalMinutes:D2}:{remaining.Seconds:D2}";
        PomoTimeText.SetResourceReference(TextBlock.ForegroundProperty, _pomodoro.IsCompleted
            ? "HuTaoMutedTextBrush"
            : "HuTaoAmberBrush");

        PomoStartPauseIcon.Text = _pomodoro.IsRunning ? "⏸" : "▶";
        PomoStatusText.Text = _pomodoro.IsCompleted
            ? "Session complete · take a breath"
            : $"{PomoName(_pomodoro.Phase)} · {(_pomodoro.IsRunning ? "in progress" : "ready")}";

        HighlightPreset(PomoFocusPreset, _pomodoro.Phase == PomodoroPhase.Focus);
        HighlightPreset(PomoBreakPreset, _pomodoro.Phase == PomodoroPhase.Break);

        PomoFocusPreset.Content = $"{_pomodoro.GetMinutes(PomodoroPhase.Focus)}m Focus";
        PomoBreakPreset.Content = $"{_pomodoro.GetMinutes(PomodoroPhase.Break)}m Break";

        // Duration controls are editable only while stopped/reset.
        PomoCustomControls.IsEnabled = !_pomodoro.IsRunning;
        if (!PomoMinutesText.IsFocused)
            PomoMinutesText.Text = _pomodoro.GetMinutes(_pomodoro.Phase)
                .ToString(CultureInfo.InvariantCulture);
    }

    private void HighlightPreset(Button button, bool active)
    {
        button.SetResourceReference(Button.BackgroundProperty,
            active ? "HuTaoAmberSoftBrush" : "HuTaoSurfaceBrush");
        button.SetResourceReference(Button.ForegroundProperty,
            active ? "HuTaoAmberBrush" : "HuTaoMutedTextBrush");
    }

    private static string PomoName(PomodoroPhase phase) => phase switch
    {
        PomodoroPhase.Break => "Break",
        _ => "Focus"
    };

    private System.Windows.Media.Brush FindBrush(string key)
        => TryFindResource(key) as System.Windows.Media.Brush
           ?? System.Windows.Media.Brushes.White;

    // ═══════════════════════════════════════════════════════════════
    //  Navigation
    // ═══════════════════════════════════════════════════════════════

    public void NavigateToShelf()
    {
        SetPage(2);
        ShelfPanel.ShowDropZone();
    }

    public void HideShelfDropZone() => ShelfPanel.HideDropZone();

    private void OnPrevPageClick(object sender, RoutedEventArgs e) => SetPage(_pageIndex - 1);

    private void OnNextPageClick(object sender, RoutedEventArgs e) => SetPage(_pageIndex + 1);

    private void OnDockClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out int index))
            SetPage(index);
    }

    private void OnHubPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;
        if (ShouldPreserveWheel(e.OriginalSource as DependencyObject)) return;

        // Cooldown absorbs touchpad inertial bursts: events inside the window are
        // discarded (not queued), so the next separate scroll starts normally.
        DateTime now = DateTime.UtcNow;
        if (now - _lastWheelSectionChange < WheelSectionCooldown)
        {
            e.Handled = true;
            return;
        }

        // Up = previous, down = next (same directionality as the left/right arrows).
        SetPage(e.Delta > 0 ? _pageIndex - 1 : _pageIndex + 1);
        _lastWheelSectionChange = now;
        e.Handled = true;
    }

    private static bool ShouldPreserveWheel(DependencyObject? source)
    {
        // Let native controls keep their own scroll/drag behaviour.
        for (DependencyObject? current = source; current != null; current = GetParent(current))
        {
            // Slider consumes wheel for value changes; only preserve when the user
            // is actually interacting with it (hover/drag), not when passing over.
            if (current is Slider slider)
                return slider.IsMouseOver || slider.IsKeyboardFocusWithin;

            if (current is System.Windows.Controls.Primitives.ScrollBar
                or System.Windows.Controls.TextBox
                or PasswordBox)
                return true;

            // Only a ScrollViewer that can actually scroll should own the wheel.
            // A visible-but-maxed-out/empty viewer must not swallow section switching.
            if (current is ScrollViewer sv && CanScroll(sv))
                return true;
        }

        return false;
    }

    private static bool CanScroll(ScrollViewer sv)
    {
        bool canScrollDown = sv.ScrollableHeight > 0 && sv.VerticalOffset < sv.ScrollableHeight - 0.5;
        bool canScrollUp = sv.ScrollableHeight > 0 && sv.VerticalOffset > 0.5;
        bool canScrollRight = sv.ScrollableWidth > 0 && sv.HorizontalOffset < sv.ScrollableWidth - 0.5;
        bool canScrollLeft = sv.ScrollableWidth > 0 && sv.HorizontalOffset > 0.5;
        return canScrollDown || canScrollUp || canScrollRight || canScrollLeft;
    }

    private static DependencyObject? GetParent(DependencyObject current)
    {
        if (current is Visual or System.Windows.Media.Media3D.Visual3D)
            return VisualTreeHelper.GetParent(current);
        return LogicalTreeHelper.GetParent(current);
    }

    private void SetPage(int index)
    {
        PageChanged?.Invoke();

        int pageCount = PageTitles.Length;
        int previous = _pageIndex;
        int next = ((index % pageCount) + pageCount) % pageCount;
        if (_pageReady && next == previous) return;

        int direction = ResolvePageDirection(previous, next);
        FrameworkElement? previousPage = _pageReady ? GetPageElement(previous) : null;
        _pageIndex = next;
        _pageReady = true;

        if (_pageIndex != 1 && TodoComposer.Visibility == Visibility.Visible)
            CloseComposer();

        // Keep the immediate previous page and any page still fading out
        // alive. Only pages that are truly idle get collapsed here, so a fast
        // burst never hard-cuts a dissolve that is already in flight.
        var pages = new[] { MediaPage, TodoPage, ShelfPage, CalcPage, SoundPage };
        for (int i = 0; i < pages.Length; i++)
        {
            var page = pages[i];
            if (i == _pageIndex)
            {
                page.Visibility = Visibility.Visible;
                page.IsHitTestVisible = true;
            }
            else if (ReferenceEquals(page, previousPage) || _exitingPages.ContainsKey(page))
            {
                page.Visibility = Visibility.Visible;
                page.IsHitTestVisible = false;
            }
            else
            {
                page.Visibility = Visibility.Collapsed;
                ResetPageMotion(page);
            }
        }

        PageTitle.Text = PageTitles[_pageIndex];

        var docks = new[] { DockMedia, DockTodo, DockShelf, DockCalc, DockSound };
        var activeForeground = FindBrush("HuTaoAmberBrush");
        var idleForeground = FindBrush("HuTaoMutedTextBrush");
        var activeBackground = FindBrush("HuTaoAmberSoftBrush");
        var idleBackground = Brushes.Transparent;

        for (int i = 0; i < docks.Length; i++)
        {
            bool active = i == _pageIndex;
            docks[i].Foreground = active ? activeForeground : idleForeground;
            docks[i].Background = active ? activeBackground : idleBackground;
        }

        AnimatePageTransition(previousPage, GetPageElement(_pageIndex), direction);
    }

    private FrameworkElement? GetPageElement(int index) => index switch
    {
        0 => MediaPage,
        1 => TodoPage,
        2 => ShelfPage,
        3 => CalcPage,
        4 => SoundPage,
        _ => null
    };

    private static int ResolvePageDirection(int previous, int next)
    {
        int count = PageTitles.Length;
        int forward = (next - previous + count) % count;
        int backward = (previous - next + count) % count;
        // Wrap-around keeps the nearest physical direction (e.g. last -> first is "next").
        return forward <= backward ? 1 : -1;
    }

    /// <summary>
    /// Cross-fades/slides the outgoing page toward the exit direction while the
    /// incoming page eases in from the opposite side. Everything is driven by
    /// RenderTransform (translate + tiny scale) and Opacity, so no layout pass
    /// is scheduled per frame. Each exit owns a transition version, so a rapid
    /// wheel burst lets every fading page finish instead of cutting it short.
    /// </summary>
    private void AnimatePageTransition(
        FrameworkElement? outgoing,
        FrameworkElement? incoming,
        int direction)
    {
        if (incoming == null) return;

        int version = ++_pageTransitionVersion;

        if (!SystemParameters.ClientAreaAnimation)
        {
            foreach (var stale in _exitingPages.Keys)
            {
                stale.Visibility = Visibility.Collapsed;
                ResetPageMotion(stale);
            }
            _exitingPages.Clear();

            if (outgoing != null && !ReferenceEquals(outgoing, incoming))
            {
                outgoing.Visibility = Visibility.Collapsed;
                ResetPageMotion(outgoing);
            }
            ResetPageMotion(incoming);
            return;
        }

        // A page that comes back before its exit ends is now the incoming page;
        // it must stop being treated as an exiting layer.
        _exitingPages.Remove(incoming);

        if (outgoing != null && !ReferenceEquals(outgoing, incoming))
        {
            outgoing.IsHitTestVisible = false;
            System.Windows.Controls.Panel.SetZIndex(outgoing, 0);
            _exitingPages[outgoing] = version;
            AnimatePageExit(outgoing, direction, version);
        }

        System.Windows.Controls.Panel.SetZIndex(incoming, 1);
        AnimatePageEnter(incoming, direction, version);
    }

    private void AnimatePageEnter(FrameworkElement page, int direction, int version)
    {
        var (scale, slide) = EnsurePageTransform(page);

        // Read the effective (possibly mid-animation) values before removing the
        // animations so a fast back-and-forth continues from where it is.
        double startOpacity = page.Opacity;
        double startX = slide.X;
        double startScale = scale.ScaleX;

        page.BeginAnimation(UIElement.OpacityProperty, null);
        slide.BeginAnimation(TranslateTransform.XProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        // A page sitting at rest starts fully offscreen/faded. A page caught
        // mid-transition keeps its current visual state for continuity.
        bool atRest = startOpacity > 0.999 &&
                      Math.Abs(startX) < 0.5 &&
                      Math.Abs(startScale - 1.0) < 0.002;
        if (atRest)
        {
            startOpacity = 0;
            startX = direction >= 0 ? PageSlideOffset : -PageSlideOffset;
            startScale = PageScaleFrom;
        }

        // Seed the base values with the start pose too, so even the very first
        // frame after BeginAnimation cannot flash the resting page.
        page.Opacity = startOpacity;
        slide.X = startX;
        scale.ScaleX = startScale;
        scale.ScaleY = startScale;

        var fadeAnim = new DoubleAnimation(startOpacity, 1, PageEnterDuration)
        {
            EasingFunction = PageFadeEase,
            FillBehavior = FillBehavior.HoldEnd
        };
        fadeAnim.Completed += (_, _) =>
        {
            if (version != _pageTransitionVersion) return;
            page.BeginAnimation(UIElement.OpacityProperty, null);
            page.Opacity = 1;
        };

        var slideAnim = new DoubleAnimation(startX, 0, PageEnterDuration)
        {
            EasingFunction = PageSlideEase,
            FillBehavior = FillBehavior.HoldEnd
        };
        slideAnim.Completed += (_, _) =>
        {
            if (version != _pageTransitionVersion) return;
            slide.BeginAnimation(TranslateTransform.XProperty, null);
            slide.X = 0;
        };

        var scaleAnim = new DoubleAnimation(startScale, 1, PageEnterDuration)
        {
            EasingFunction = PageSlideEase,
            FillBehavior = FillBehavior.HoldEnd
        };
        scaleAnim.Completed += (_, _) =>
        {
            if (version != _pageTransitionVersion) return;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1;
            scale.ScaleY = 1;
            System.Windows.Controls.Panel.SetZIndex(page, 0);
        };

        page.BeginAnimation(UIElement.OpacityProperty, fadeAnim, HandoffBehavior.SnapshotAndReplace);
        slide.BeginAnimation(TranslateTransform.XProperty, slideAnim, HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim, HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim, HandoffBehavior.SnapshotAndReplace);
    }

    private void AnimatePageExit(FrameworkElement page, int direction, int version)
    {
        var (scale, slide) = EnsurePageTransform(page);

        double startOpacity = page.Opacity;
        double startX = slide.X;
        double startScale = scale.ScaleX;

        page.BeginAnimation(UIElement.OpacityProperty, null);
        slide.BeginAnimation(TranslateTransform.XProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        // The outgoing page drifts the full offset in the opposite direction
        // while fading, so the cross-fade reads as one continuous motion.
        double endX = direction >= 0 ? -PageSlideOffset : PageSlideOffset;
        double endScale = PageScaleFrom;

        page.Opacity = startOpacity;
        slide.X = startX;
        scale.ScaleX = startScale;
        scale.ScaleY = startScale;

        var fadeAnim = new DoubleAnimation(startOpacity, 0, PageExitDuration)
        {
            EasingFunction = PageFadeEase,
            FillBehavior = FillBehavior.HoldEnd
        };

        var slideAnim = new DoubleAnimation(startX, endX, PageExitDuration)
        {
            EasingFunction = PageSlideEase,
            FillBehavior = FillBehavior.HoldEnd
        };

        var scaleAnim = new DoubleAnimation(startScale, endScale, PageExitDuration)
        {
            EasingFunction = PageSlideEase,
            FillBehavior = FillBehavior.HoldEnd
        };

        // The opacity animation is the gate: once this page's own exit finishes
        // (and no newer transition retargeted it) the page can be collapsed.
        fadeAnim.Completed += (_, _) =>
        {
            if (!_exitingPages.TryGetValue(page, out int ownerVersion) ||
                ownerVersion != version)
            {
                return;
            }

            _exitingPages.Remove(page);

            // The user may have navigated back to this page while it faded.
            if (ReferenceEquals(page, GetPageElement(_pageIndex))) return;

            page.Visibility = Visibility.Collapsed;
            ResetPageMotion(page);
        };

        page.BeginAnimation(UIElement.OpacityProperty, fadeAnim, HandoffBehavior.SnapshotAndReplace);
        slide.BeginAnimation(TranslateTransform.XProperty, slideAnim, HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim, HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim, HandoffBehavior.SnapshotAndReplace);
    }

    private static (ScaleTransform Scale, TranslateTransform Slide) EnsurePageTransform(
        FrameworkElement page)
    {
        if (page.RenderTransform is TransformGroup group &&
            group.Children.Count == 2 &&
            group.Children[0] is ScaleTransform scale &&
            group.Children[1] is TranslateTransform slide)
        {
            return (scale, slide);
        }

        scale = new ScaleTransform(1, 1);
        slide = new TranslateTransform();
        var motion = new TransformGroup();
        motion.Children.Add(scale);
        motion.Children.Add(slide);
        page.RenderTransform = motion;
        page.RenderTransformOrigin = new Point(0.5, 0.5);
        return (scale, slide);
    }

    private static void ResetPageMotion(FrameworkElement? page)
    {
        if (page == null) return;

        page.BeginAnimation(UIElement.OpacityProperty, null);
        page.Opacity = 1;
        System.Windows.Controls.Panel.SetZIndex(page, 0);

        if (page.RenderTransform is TransformGroup group &&
            group.Children.Count == 2 &&
            group.Children[0] is ScaleTransform scale &&
            group.Children[1] is TranslateTransform slide)
        {
            slide.BeginAnimation(TranslateTransform.XProperty, null);
            slide.X = 0;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1;
            scale.ScaleY = 1;
        }
    }

    private void OnGearClick(object sender, RoutedEventArgs e) => SettingsToggleRequested?.Invoke();

    /// <summary>Lets the host snooze an elapsed session from the peek banner.</summary>
    public void SnoozePomodoro() => _pomodoro.Snooze();

    // ═══════════════════════════════════════════════════════════════
    //  Clock
    // ═══════════════════════════════════════════════════════════════

    private void UpdateClock()
    {
        var now = DateTime.Now;
        HeaderDate.Text = now.ToString("ddd d MMM yyyy", CultureInfo.CurrentCulture);
        HeaderTime.Text = now.ToString("HH:mm", CultureInfo.CurrentCulture);
    }
}
