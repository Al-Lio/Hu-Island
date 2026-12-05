using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace WinNotch.Services;

/// <summary>
/// Detects when another application is running true fullscreen (F11,
/// borderless/exclusive games) on a monitor. Used to drop the notch below the
/// fullscreen window instead of letting it sit on top. Merely maximized windows
/// (e.g. Chrome without F11) deliberately do NOT count.
/// </summary>
public class FullscreenService : IDisposable
{
    // Foreground changes, min/max transitions and window moves/resizes are the
    // only things that can turn a normal window into a full/fullscreen window.
    // Reacting to them directly avoids the old "only detected after a shell
    // overlay (Win+Shift+S/R) stole the foreground" behaviour.
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;

    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    private const int OBJID_WINDOW = 0;
    private const uint GA_ROOT = 2;

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int DWMWA_CLOAKED = 14;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    // Chromium/Electron and borderless games can be off by a handful of physical
    // pixels; ±8 keeps F11 Discord/Chrome and HSR detected without pulling in
    // maximized windows (which only cover rcWork, never rcMonitor).
    private const int FullscreenTolerance = 8;

    // QUNS states that mean a full-screen app currently owns the display.
    private const int QUNS_BUSY = 2;
    private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;

    private readonly WinEventDelegate _winEventDelegate;
    private DispatcherTimer? _pollTimer;
    private DispatcherTimer? _debounceTimer;
    private IntPtr _systemHook;
    private IntPtr _locationHook;
    private bool _started;

    /// <summary>Whether a fullscreen/full-window application is currently detected.</summary>
    public bool IsFullscreen { get; private set; }

    /// <summary>Monitor handle hosting the fullscreen app (IntPtr.Zero when none).</summary>
    public IntPtr FullscreenMonitor { get; private set; }

    /// <summary>Fired when fullscreen state changes. Args: isFullscreen</summary>
    public event Action<bool>? FullscreenChanged;

    public FullscreenService()
    {
        // Keep the delegate alive for the lifetime of the hooks.
        _winEventDelegate = OnWinEvent;
    }

    public void Start()
    {
        if (_started) return;
        _started = true;

        // Explicit Normal priority: the default Background priority can be
        // starved while the notch is rendering/animating continuously.
        _debounceTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(60)
        };
        _debounceTimer.Tick += (_, _) =>
        {
            _debounceTimer!.Stop();
            Check();
        };

        // Light fallback poll. Games such as HSR often switch to borderless
        // fullscreen *after* becoming foreground, so events alone aren't enough.
        _pollTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _pollTimer.Tick += (_, _) => Check();
        _pollTimer.Start();

        _systemHook = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_MINIMIZEEND,
            IntPtr.Zero, _winEventDelegate, 0, 0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

        _locationHook = SetWinEventHook(
            EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE,
            IntPtr.Zero, _winEventDelegate, 0, 0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

        Check();
    }

    public void Stop()
    {
        _pollTimer?.Stop();
        _debounceTimer?.Stop();

        if (_systemHook != IntPtr.Zero)
        {
            UnhookWinEvent(_systemHook);
            _systemHook = IntPtr.Zero;
        }

        if (_locationHook != IntPtr.Zero)
        {
            UnhookWinEvent(_locationHook);
            _locationHook = IntPtr.Zero;
        }

        _started = false;
    }

    // Consecutive non-fullscreen checks required before showing the notch again.
    // Overlays, toasts, and alt-tab previews briefly steal the foreground while a
    // game runs fullscreen; without this debounce the notch flashes into view.
    private const int ClearStreakRequired = 2;
    private int _clearStreak;

    /// <summary>Runs an immediate check (e.g. after focus/display changes).</summary>
    public void Refresh() => Check();

    private void ScheduleCheck()
    {
        if (_debounceTimer == null) return;

        if (!_debounceTimer.Dispatcher.CheckAccess())
        {
            _debounceTimer.Dispatcher.BeginInvoke(new Action(ScheduleCheck), DispatcherPriority.Normal);
            return;
        }

        if (_debounceTimer.IsEnabled) return;
        _debounceTimer.Start();
    }

    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild,
        uint thread, uint time)
    {
        // Location events fire for every moving child control (cursor, animations).
        // Only the foreground window's own resize/move matters for full-window state.
        if (eventType == EVENT_OBJECT_LOCATIONCHANGE)
        {
            if (idObject != OBJID_WINDOW || hwnd == IntPtr.Zero) return;

            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero) return;

            IntPtr changedRoot = GetAncestor(hwnd, GA_ROOT);
            IntPtr foregroundRoot = GetAncestor(foreground, GA_ROOT);
            if (changedRoot == IntPtr.Zero || changedRoot != foregroundRoot) return;
        }

        ScheduleCheck();
    }

    private void Check()
    {
        bool fullscreen = IsFullscreenAppRunning(out var monitor);

        if (fullscreen)
        {
            _clearStreak = 0;
            if (!IsFullscreen || monitor != FullscreenMonitor)
            {
                IsFullscreen = true;
                FullscreenMonitor = monitor;
                FullscreenChanged?.Invoke(true);
            }
        }
        else if (IsFullscreen && ++_clearStreak >= ClearStreakRequired)
        {
            IsFullscreen = false;
            FullscreenMonitor = IntPtr.Zero;
            FullscreenChanged?.Invoke(false);
        }
        else if (IsFullscreen)
        {
            // Keep debouncing on the fast path so leaving fullscreen restores
            // the notch almost immediately instead of waiting for the 250ms poll.
            ScheduleCheck();
        }
        else
        {
            _clearStreak = 0;
        }
    }

    private static bool IsFullscreenAppRunning(out IntPtr fullscreenMonitor)
    {
        fullscreenMonitor = IntPtr.Zero;

        IntPtr foreground = GetForegroundWindow();

        // Snipping Tool's capture overlay (ScreenClippingHost) covers the whole
        // monitor. Bail out *before* the D3D/QUNS fallback, otherwise Win+Shift+R
        // would still hide the notch while the user is trying to record it.
        if (foreground != IntPtr.Zero && IsScreenshotOverlay(foreground))
            return false;

        if (foreground != IntPtr.Zero && IsUsableForeground(foreground, out IntPtr root, out IntPtr monitor))
        {
            var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref monitorInfo) && TryGetVisibleBounds(root, out RECT bounds))
            {
                // True fullscreen (F11, borderless/exclusive game) covers the
                // whole monitor. A merely maximized window only covers rcWork,
                // so it is intentionally ignored here.
                if (CoversMonitor(bounds, monitorInfo.rcMonitor))
                {
                    fullscreenMonitor = monitor;
                    return true;
                }

                // Some D3D/borderless games report bounds that never quite match;
                // trust the shell's own full-screen signal for that monitor.
                if (IsD3DFullscreen())
                {
                    fullscreenMonitor = monitor;
                    return true;
                }
            }
        }

        // Exclusive D3D fullscreen often leaves GetForegroundWindow() empty.
        if (IsD3DFullscreen())
        {
            fullscreenMonitor = foreground != IntPtr.Zero
                ? MonitorFromWindow(foreground, MONITOR_DEFAULTTONEAREST)
                : MonitorUnderCursor();
            return fullscreenMonitor != IntPtr.Zero;
        }

        return false;
    }

    /// <summary>
    /// Gets the window bounds used for fullscreen comparison. Prefers DWM's
    /// extended frame bounds (excludes the invisible resize border, so Electron/
    /// Chromium windows match the monitor exactly) and falls back to GetWindowRect.
    /// </summary>
    private static bool TryGetVisibleBounds(IntPtr hwnd, out RECT bounds)
    {
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS,
                out RECT dwmBounds, Marshal.SizeOf<RECT>()) == 0 &&
            dwmBounds.Right > dwmBounds.Left && dwmBounds.Bottom > dwmBounds.Top)
        {
            bounds = dwmBounds;
            return true;
        }

        return GetWindowRect(hwnd, out bounds);
    }

    private static bool IsUsableForeground(IntPtr hwnd, out IntPtr root, out IntPtr monitor)
    {
        root = IntPtr.Zero;
        monitor = IntPtr.Zero;

        // Ignore desktop/shell windows (desktop click foregrounds these).
        if (hwnd == GetDesktopWindow() || hwnd == GetShellWindow())
            return false;

        var className = new System.Text.StringBuilder(128);
        if (GetClassName(hwnd, className, className.Capacity) > 0)
        {
            var cls = className.ToString();
            if (cls is "Progman" or "WorkerW" or "XamlExplorerHostIslandWindow"
                or "ScreenClippingHost" or "SnippingTool")
                return false;
        }

        if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsCloaked(hwnd))
            return false;

        // Avoid treating our own overlay windows as fullscreen.
        int pid = 0;
        _ = GetWindowThreadProcessId(hwnd, out pid);
        if (pid == Environment.ProcessId)
            return false;

        root = GetAncestor(hwnd, GA_ROOT);
        if (root == IntPtr.Zero)
            root = hwnd;

        monitor = MonitorFromWindow(root, MONITOR_DEFAULTTONEAREST);
        return monitor != IntPtr.Zero;
    }

    private static bool CoversMonitor(RECT window, RECT target)
    {
        return window.Left <= target.Left + FullscreenTolerance &&
               window.Top <= target.Top + FullscreenTolerance &&
               window.Right >= target.Right - FullscreenTolerance &&
               window.Bottom >= target.Bottom - FullscreenTolerance;
    }

    /// <summary>
    /// True for the Windows screen-capture overlays (Win+Shift+S / R). Their
    /// windows are monitor-sized but must never suppress the notch.
    /// </summary>
    private static bool IsScreenshotOverlay(IntPtr hwnd)
    {
        try
        {
            _ = GetWindowThreadProcessId(hwnd, out int pid);
            if (pid == 0) return false;

            using var process = System.Diagnostics.Process.GetProcessById(pid);
            var name = process.ProcessName;
            return name.Equals("SnippingTool", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("ScreenSketch", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsD3DFullscreen()
    {
        try
        {
            if (SHQueryUserNotificationState(out int state) != 0) return false;
            return state is QUNS_BUSY or QUNS_RUNNING_D3D_FULL_SCREEN;
        }
        catch
        {
            return false;
        }
    }

    private static IntPtr MonitorUnderCursor()
    {
        return GetCursorPos(out POINT pt) ? MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST) : IntPtr.Zero;
    }

    private static bool IsCloaked(IntPtr hwnd)
    {
        // Cloaked UWP windows are "visible" per user32 but not on screen.
        return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;
    }

    public void Dispose()
    {
        Stop();
    }

    #region P/Invoke

    private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    // Returns S_OK (0) on success.
    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x, y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    #endregion
}
