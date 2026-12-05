using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WinNotch.Services;

namespace WinNotch.Views;

public partial class BatteryIndicator : UserControl
{
    private BatteryService? _batteryService;
    private bool _userEnabled = true;
    private bool _suppressed;

    // The OS power state is the single source of truth for the charging bolt.
    // BatteryService.IsCharging can be stale, so it is deliberately not used here.
    private System.Windows.Threading.DispatcherTimer? _powerPollTimer;
    private bool _chargerConnected;

    public BatteryIndicator()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>Reflects the ShowBattery setting; battery updates never override it.</summary>
    public bool UserEnabled
    {
        get => _userEnabled;
        set { _userEnabled = value; UpdateUI(); }
    }

    /// <summary>Temporarily hidden (e.g. while the HUD occupies the closed notch).</summary>
    public bool Suppressed
    {
        get => _suppressed;
        set { _suppressed = value; UpdateUI(); }
    }

    public void Bind(BatteryService service)
    {
        _batteryService = service;

        service.PropertyChanged += OnServicePropertyChanged;

        // Immediate OS re-read, then keep polling as a fallback for stale caches.
        UpdateUI();
        StartPowerPoll();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Re-check the OS state when the indicator comes back on screen.
        UpdateUI();
        StartPowerPoll();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => StopPowerPoll();

    private void OnServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Any battery change is also a good moment to re-read the OS power state.
        Dispatcher.Invoke(UpdateUI);
    }

    private void StartPowerPoll()
    {
        if (_powerPollTimer == null)
        {
            _powerPollTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _powerPollTimer.Tick += OnPowerPollTick;
        }

        if (!_powerPollTimer.IsEnabled)
        {
            // Prime the baseline so the first tick only reacts to a real change.
            _chargerConnected = IsChargerConnected();
            _powerPollTimer.Start();
        }
    }

    private void StopPowerPoll()
    {
        if (_powerPollTimer == null) return;

        _powerPollTimer.Stop();
        _powerPollTimer.Tick -= OnPowerPollTick;
        _powerPollTimer = null;
    }

    private void OnPowerPollTick(object? sender, EventArgs e)
    {
        bool connected = IsChargerConnected();
        if (connected == _chargerConnected) return;

        _chargerConnected = connected;
        UpdateUI();
    }

    private static bool IsChargerConnected()
    {
        // Fully qualified to avoid WinForms/WPF ambiguity (UseWindowsForms is on).
        return System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus
               == System.Windows.Forms.PowerLineStatus.Online;
    }

    private void UpdateUI()
    {
        if (_batteryService == null) return;

        bool charging = IsChargerConnected();
        _chargerConnected = charging;

        if (!_userEnabled || _suppressed || !_batteryService.HasBattery)
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        Visibility = Visibility.Visible;

        int percent = _batteryService.ChargePercent;

        // Charging swaps the fill body for the lightning bolt inside the ring.
        BatteryBody.Visibility = charging ? Visibility.Collapsed : Visibility.Visible;
        ChargingBolt.Visibility = charging ? Visibility.Visible : Visibility.Collapsed;

        // Battery fill width: body is ~14px inner width
        double maxFillWidth = 12.0;
        BatteryFill.Width = Math.Max(0, (percent / 100.0) * maxFillWidth);

        // Assign the shared theme brushes directly — ThemeService mutates them
        // in place, so colors stay live across theme switches.
        if (charging)
            BatteryFill.Background = GetThemeBrush("SuccessBrush", Color.FromRgb(0x4C, 0xAF, 0x50));
        else if (percent <= 10)
            BatteryFill.Background = GetThemeBrush("DangerBrush", Color.FromRgb(0xF4, 0x43, 0x36));
        else if (percent <= 20)
            BatteryFill.Background = GetThemeBrush("WarningBrush", Color.FromRgb(0xFF, 0x98, 0x00));
        else
            BatteryFill.Background = GetThemeBrush("BatteryNormalFillBrush", Colors.White);
    }

    private System.Windows.Media.Brush GetThemeBrush(string resourceKey, Color fallback)
    {
        return TryFindResource(resourceKey) as System.Windows.Media.Brush
            ?? new SolidColorBrush(fallback);
    }
}
