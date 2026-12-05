using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Media.Control;
using Windows.Storage.Streams;
using WinNotch.Models;

namespace WinNotch.Services;

public class MediaService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private readonly DispatcherTimer _positionTimer;

    // Local interpolation baseline. SMTC's Position describes the track at
    // timeline.LastUpdatedTime, NOT at the moment GetTimelineProperties() is
    // called. Anchoring to UtcNow made the counter run ahead and then rewind a
    // second on every resync (the "repeating seconds" bug).
    private DateTime _timelineAnchorUtc = DateTime.MinValue;
    private DateTime _lastTimelineSyncUtc = DateTime.MinValue;
    private TimeSpan _basePosition = TimeSpan.Zero;

    // While the user drags the seek bar (or for a short window after a seek) we
    // must not let a stale SMTC timeline yank the position back.
    private bool _isSeeking;
    private DateTime _ignoreTimelineUntilUtc = DateTime.MinValue;

    public MediaInfo MediaInfo { get; } = new();

    public event Action? SessionChanged;

    public MediaService()
    {
        _positionTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(200) // Update more frequently for smoother progress
        };
        _positionTimer.Tick += OnPositionTimerTick;
    }

    public async Task InitializeAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            AttachSession(_manager.GetCurrentSession());
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"MediaService init failed: {ex.Message}");
        }
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender,
        CurrentSessionChangedEventArgs args)
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            AttachSession(sender.GetCurrentSession());
            SessionChanged?.Invoke();
        });
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        // Detach old
        if (_session != null)
        {
            _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            _session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            _session.TimelinePropertiesChanged -= OnTimelineChanged;
        }

        _session = session;
        _isSeeking = false;
        _ignoreTimelineUntilUtc = DateTime.MinValue;
        _timelineAnchorUtc = DateTime.MinValue;
        _lastTimelineSyncUtc = DateTime.MinValue;

        if (_session != null)
        {
            _session.MediaPropertiesChanged += OnMediaPropertiesChanged;
            _session.PlaybackInfoChanged += OnPlaybackInfoChanged;
            _session.TimelinePropertiesChanged += OnTimelineChanged;

            MediaInfo.HasMedia = true;
            _ = UpdateMediaPropertiesAsync();
            UpdatePlaybackInfo();
            UpdateTimeline();
            _positionTimer.Start();
        }
        else
        {
            MediaInfo.HasMedia = false;
            MediaInfo.IsPlaying = false;
            // Clear stale metadata so nothing from the old session lingers
            MediaInfo.Title = string.Empty;
            MediaInfo.Artist = string.Empty;
            MediaInfo.AlbumTitle = string.Empty;
            MediaInfo.AlbumArt = null;
            MediaInfo.Position = TimeSpan.Zero;
            MediaInfo.Duration = TimeSpan.Zero;
            _positionTimer.Stop();
        }
    }

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        Application.Current?.Dispatcher.Invoke(() => _ = UpdateMediaPropertiesAsync());
    }

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        Application.Current?.Dispatcher.Invoke(UpdatePlaybackInfo);
    }

    private void OnTimelineChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        Application.Current?.Dispatcher.Invoke(UpdateTimeline);
    }

    private async Task UpdateMediaPropertiesAsync()
    {
        if (_session == null) return;

        try
        {
            var props = await _session.TryGetMediaPropertiesAsync();
            if (props == null) return;

            MediaInfo.Title = props.Title ?? string.Empty;
            MediaInfo.Artist = props.Artist ?? string.Empty;
            MediaInfo.AlbumTitle = props.AlbumTitle ?? string.Empty;

            // Load album art
            if (props.Thumbnail != null)
            {
                try
                {
                    using var stream = await props.Thumbnail.OpenReadAsync();
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = stream.AsStreamForRead();
                    bitmap.DecodePixelWidth = 300;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    MediaInfo.AlbumArt = bitmap;

                    // Extract dominant color
                    MediaInfo.DominantColor = ColorExtractionService.GetDominantColor(bitmap);
                }
                catch
                {
                    MediaInfo.AlbumArt = null;
                }
            }
            else
            {
                MediaInfo.AlbumArt = null;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"UpdateMediaProperties failed: {ex.Message}");
        }
    }

    private void UpdatePlaybackInfo()
    {
        if (_session == null) return;

        try
        {
            var info = _session.GetPlaybackInfo();
            if (info == null) return;

            bool wasPlaying = MediaInfo.IsPlaying;
            bool isPlaying = info.PlaybackStatus ==
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            MediaInfo.IsPlaying = isPlaying;

            // Rebase on the position that is currently on screen. Re-reading the
            // timeline on a pause can report a slightly older position, which
            // makes the seconds visibly jump backwards.
            if (wasPlaying != isPlaying && !_isSeeking)
            {
                _basePosition = MediaInfo.Position;
                _timelineAnchorUtc = DateTime.UtcNow;
                _lastTimelineSyncUtc = DateTime.UtcNow;
                _ignoreTimelineUntilUtc = DateTime.UtcNow.AddMilliseconds(500);
            }

            MediaInfo.IsShuffle = info.IsShuffleActive ?? false;

            MediaInfo.RepeatMode = info.AutoRepeatMode switch
            {
                Windows.Media.MediaPlaybackAutoRepeatMode.List => 1,
                Windows.Media.MediaPlaybackAutoRepeatMode.Track => 2,
                _ => 0
            };
        }
        catch { }
    }

    private void UpdateTimeline()
    {
        if (_session == null) return;

        try
        {
            var timeline = _session.GetTimelineProperties();
            if (timeline == null) return;

            _lastTimelineSyncUtc = DateTime.UtcNow;

            // Never fight the user's drag, and ignore the stale timeline that
            // players emit for a moment after a seek.
            if (_isSeeking || DateTime.UtcNow < _ignoreTimelineUntilUtc)
                return;

            MediaInfo.Duration = timeline.EndTime;
            _basePosition = ClampPosition(timeline.Position);

            if (MediaInfo.IsPlaying)
            {
                // Interpolate from the moment SMTC actually sampled the
                // position, so resyncs land on the exact same second instead
                // of rewinding.
                var anchor = timeline.LastUpdatedTime.UtcDateTime;
                if (anchor == default || anchor > DateTime.UtcNow)
                    anchor = DateTime.UtcNow;
                _timelineAnchorUtc = anchor;

                double elapsed = Math.Max(0, (DateTime.UtcNow - anchor).TotalSeconds);
                MediaInfo.Position = ClampPosition(_basePosition + TimeSpan.FromSeconds(elapsed));
            }
            else
            {
                // Paused: hold the displayed second. Ignore sub-second drift and
                // any backward value so a late/rewound timeline event can never
                // repeat a second. Only a meaningful forward jump (an external
                // seek) is accepted.
                _timelineAnchorUtc = DateTime.UtcNow;
                if (_basePosition - MediaInfo.Position > TimeSpan.FromSeconds(1))
                    MediaInfo.Position = _basePosition;
            }
        }
        catch { }
    }

    private TimeSpan ClampPosition(TimeSpan position)
    {
        var duration = MediaInfo.Duration;
        if (position < TimeSpan.Zero) return TimeSpan.Zero;
        if (duration > TimeSpan.Zero && position > duration) return duration;
        return position;
    }

    private void OnPositionTimerTick(object? sender, EventArgs e)
    {
        if (_session == null) return;

        // Paused (or stopped/opening): freeze the counter exactly where it was.
        // No interpolation, no background timeline re-reads.
        if (!MediaInfo.IsPlaying || _isSeeking) return;

        var now = DateTime.UtcNow;

        // Smooth local interpolation between the (roughly once per second)
        // SMTC timeline updates.
        if (_timelineAnchorUtc != DateTime.MinValue && MediaInfo.Duration > TimeSpan.Zero)
        {
            double elapsed = Math.Max(0, (now - _timelineAnchorUtc).TotalSeconds);
            MediaInfo.Position = ClampPosition(_basePosition + TimeSpan.FromSeconds(elapsed));
        }

        // Resync against the real timeline about once per second.
        if (now < _ignoreTimelineUntilUtc) return;
        if ((now - _lastTimelineSyncUtc).TotalSeconds >= 1.0)
            UpdateTimeline();
    }

    // Transport controls
    public async Task PlayPauseAsync()
    {
        if (_session == null) return;
        try { await _session.TryTogglePlayPauseAsync(); } catch { }
    }

    public async Task NextAsync()
    {
        if (_session == null) return;
        try { await _session.TrySkipNextAsync(); } catch { }
    }

    public async Task PreviousAsync()
    {
        if (_session == null) return;
        try { await _session.TrySkipPreviousAsync(); } catch { }
    }

    public async Task ToggleShuffleAsync()
    {
        if (_session == null) return;
        try { await _session.TryChangeShuffleActiveAsync(!MediaInfo.IsShuffle); } catch { }
    }

    public async Task CycleRepeatAsync()
    {
        if (_session == null) return;
        try
        {
            var next = MediaInfo.RepeatMode switch
            {
                0 => Windows.Media.MediaPlaybackAutoRepeatMode.List,
                1 => Windows.Media.MediaPlaybackAutoRepeatMode.Track,
                _ => Windows.Media.MediaPlaybackAutoRepeatMode.None
            };
            await _session.TryChangeAutoRepeatModeAsync(next);
        }
        catch { }
    }

    /// <summary>
    /// Call when the user starts dragging the seek bar. Freezes automatic
    /// position updates until <see cref="EndSeekAsync"/> or <see cref="CancelSeek"/>.
    /// </summary>
    public void BeginSeek() => _isSeeking = true;

    /// <summary>Aborts a drag without seeking (e.g. the mouse capture was lost).</summary>
    public void CancelSeek()
    {
        _isSeeking = false;
        _basePosition = MediaInfo.Position;
        _timelineAnchorUtc = DateTime.UtcNow;
        _lastTimelineSyncUtc = DateTime.MinValue;
    }

    /// <summary>
    /// Commits a seek. Rebases the local clock to the target immediately so the
    /// slider does not snap back while waiting for the next SMTC timeline event.
    /// </summary>
    public async Task EndSeekAsync(TimeSpan targetPosition)
    {
        _isSeeking = false;

        if (_session == null || MediaInfo.Duration <= TimeSpan.Zero)
            return;

        targetPosition = ClampPosition(targetPosition);

        // Optimistic local update + fresh interpolation baseline.
        _basePosition = targetPosition;
        _timelineAnchorUtc = DateTime.UtcNow;
        _lastTimelineSyncUtc = DateTime.UtcNow;
        _ignoreTimelineUntilUtc = DateTime.UtcNow.AddMilliseconds(1500);
        MediaInfo.Position = targetPosition;

        try
        {
            await _session.TryChangePlaybackPositionAsync(targetPosition.Ticks);
        }
        catch { }
    }

    public Task SeekToAsync(double percent)
    {
        if (_session == null || MediaInfo.Duration.TotalSeconds <= 0)
            return Task.CompletedTask;

        double clamped = Math.Clamp(percent, 0, 1);
        var target = TimeSpan.FromTicks((long)(clamped * MediaInfo.Duration.Ticks));
        return EndSeekAsync(target);
    }

    public void Dispose()
    {
        _positionTimer.Stop();
        if (_session != null)
        {
            _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            _session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            _session.TimelinePropertiesChanged -= OnTimelineChanged;
        }
        if (_manager != null)
        {
            _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
        }
    }
}
