using System;
using System.Collections.Generic;
using System.Windows.Threading;

namespace WinNotch.Services;

public enum PomodoroPhase
{
    Focus,
    Break
}

/// <summary>
/// Offline Pomodoro timer with two phases (Focus / Break). The countdown is
/// derived from a UTC deadline, so it stays accurate even when the hub is
/// hidden or the UI timer is late. Durations are user-adjustable per phase.
/// </summary>
public sealed class PomodoroService
{
    public const int MinMinutes = 1;
    public const int MaxMinutes = 1440; // 24 hours

    public static readonly TimeSpan FocusDuration = TimeSpan.FromMinutes(25);
    public static readonly TimeSpan BreakDuration = TimeSpan.FromMinutes(5);

    private readonly DispatcherTimer _ticker;
    private readonly Dictionary<PomodoroPhase, TimeSpan> _durations = new()
    {
        [PomodoroPhase.Focus] = FocusDuration,
        [PomodoroPhase.Break] = BreakDuration
    };

    private TimeSpan _remaining = FocusDuration;
    private DateTime _deadlineUtc;
    private bool _running;
    private bool _resetReadyForDefaults;
    private bool _completionRaised;

    public PomodoroPhase Phase { get; private set; } = PomodoroPhase.Focus;
    public TimeSpan Duration => _durations[Phase];
    public bool IsRunning => _running;
    public bool IsCompleted => !_running && _remaining <= TimeSpan.Zero;

    /// <summary>Time left in the current session, clamped at zero.</summary>
    public TimeSpan Remaining => _running
        ? MaxZero(_deadlineUtc - DateTime.UtcNow)
        : _remaining;

    /// <summary>Raised on every UI tick and on start/pause/reset/preset changes.</summary>
    public event Action? StateChanged;

    /// <summary>Raised once when a session reaches 00:00.</summary>
    public event Action<PomodoroPhase>? Completed;

    public PomodoroService()
    {
        // UI-only refresh cadence; the deadline above is the source of truth.
        _ticker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _ticker.Tick += (_, _) => Tick();
    }

    public static TimeSpan DefaultFor(PomodoroPhase phase) => phase switch
    {
        PomodoroPhase.Focus => FocusDuration,
        PomodoroPhase.Break => BreakDuration,
        _ => FocusDuration
    };

    public static TimeSpan DurationFor(PomodoroPhase phase) => DefaultFor(phase);

    /// <summary>Current custom duration of a phase, in whole minutes.</summary>
    public int GetMinutes(PomodoroPhase phase) => (int)_durations[phase].TotalMinutes;

    /// <summary>
    /// Changes a phase's duration while the timer is stopped. Returns false
    /// while running; values are clamped to 1–1440 minutes.
    /// </summary>
    public bool SetDuration(PomodoroPhase phase, int minutes)
    {
        if (_running) return false;

        int clamped = Math.Clamp(minutes, MinMinutes, MaxMinutes);
        _durations[phase] = TimeSpan.FromMinutes(clamped);
        _resetReadyForDefaults = false;
        if (phase == Phase)
            _remaining = _durations[phase];

        StateChanged?.Invoke();
        return true;
    }

    /// <summary>Offsets the active phase's duration by whole minutes.</summary>
    public bool AdjustDuration(int minutes) => SetDuration(Phase, GetMinutes(Phase) + minutes);

    public void SelectPreset(PomodoroPhase phase)
    {
        _running = false;
        _ticker.Stop();
        Phase = phase;
        _remaining = Duration;
        _resetReadyForDefaults = false;
        _completionRaised = false;
        StateChanged?.Invoke();
    }

    public void Start()
    {
        if (_running) return;

        if (_remaining <= TimeSpan.Zero)
            _remaining = Duration;

        _deadlineUtc = DateTime.UtcNow + _remaining;
        _running = true;
        _resetReadyForDefaults = false;
        _completionRaised = false;
        _ticker.Start();
        StateChanged?.Invoke();
    }

    public void Pause()
    {
        if (!_running) return;

        _remaining = Remaining;
        _running = false;
        _ticker.Stop();
        StateChanged?.Invoke();
    }

    public void Toggle()
    {
        if (_running) Pause();
        else Start();
    }

    /// <summary>
    /// First press returns to the phase's current duration and arms a second
    /// press, which restores the factory default (25m Focus / 5m Break).
    /// </summary>
    public void Reset()
    {
        bool atStart = !_running && _remaining == Duration && _durations[Phase] == DefaultFor(Phase);

        _running = false;
        _ticker.Stop();
        _completionRaised = false;

        if (atStart && _resetReadyForDefaults)
        {
            _durations[Phase] = DefaultFor(Phase);
            _resetReadyForDefaults = false;
        }
        else
        {
            _remaining = Duration;
            _resetReadyForDefaults = true;
        }

        StateChanged?.Invoke();
    }

    /// <summary>Adds five minutes to whatever is left and keeps the timer running.</summary>
    public void Snooze()
    {
        double minutes = Math.Min(MaxMinutes, (MaxZero(Remaining) + TimeSpan.FromMinutes(5)).TotalMinutes);
        _remaining = TimeSpan.FromMinutes(minutes);
        _deadlineUtc = DateTime.UtcNow + _remaining;
        _running = true;
        _resetReadyForDefaults = false;
        _completionRaised = false;
        _ticker.Start();
        StateChanged?.Invoke();
    }

    private void Tick()
    {
        if (_running && Remaining <= TimeSpan.Zero)
        {
            _remaining = TimeSpan.Zero;
            _running = false;
            _ticker.Stop();

            if (!_completionRaised)
            {
                _completionRaised = true;
                Completed?.Invoke(Phase);
            }
        }

        StateChanged?.Invoke();
    }

    private static TimeSpan MaxZero(TimeSpan value)
        => value > TimeSpan.Zero ? value : TimeSpan.Zero;
}
