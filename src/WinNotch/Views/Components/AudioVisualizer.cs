using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WinNotch.Views.Components;

/// <summary>
/// Renders audio spectrum as thin pill-shaped bars that grow from center.
/// In pulse mode (used by the closed notch) five bars breathe in a staggered
/// right-to-left wave while media is playing, then settle calmly on pause.
/// Otherwise it draws auto-gain normalized spectrum data.
/// </summary>
public class AudioVisualizer : FrameworkElement
{
    public static readonly DependencyProperty BarColorProperty =
        DependencyProperty.Register(nameof(BarColor), typeof(Color), typeof(AudioVisualizer),
            new FrameworkPropertyMetadata(Colors.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BarCountProperty =
        DependencyProperty.Register(nameof(BarCount), typeof(int), typeof(AudioVisualizer),
            new FrameworkPropertyMetadata(4, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BarWidthProperty =
        DependencyProperty.Register(nameof(BarWidth), typeof(double), typeof(AudioVisualizer),
            new FrameworkPropertyMetadata(3.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BarGapProperty =
        DependencyProperty.Register(nameof(BarGap), typeof(double), typeof(AudioVisualizer),
            new FrameworkPropertyMetadata(2.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Drives the pulsing wave (true) or the live spectrum (false).</summary>
    public static readonly DependencyProperty IsPlayingProperty =
        DependencyProperty.Register(nameof(IsPlaying), typeof(bool), typeof(AudioVisualizer),
            new FrameworkPropertyMetadata(false, OnIsPlayingChanged));

    /// <summary>Enables the self-contained 5-bar wave instead of spectrum input.</summary>
    public static readonly DependencyProperty PulseWhenPlayingProperty =
        DependencyProperty.Register(nameof(PulseWhenPlaying), typeof(bool), typeof(AudioVisualizer),
            new FrameworkPropertyMetadata(false, OnPulseModeChanged));

    // Private animation targets. AffectsRender makes WPF invalidate on every
    // animation frame, so no per-frame rendering hook is needed.
    private static readonly DependencyProperty[] PulseLevels =
    {
        DependencyProperty.Register("PulseLevel0", typeof(double), typeof(AudioVisualizer),
            new FrameworkPropertyMetadata(0.12, FrameworkPropertyMetadataOptions.AffectsRender)),
        DependencyProperty.Register("PulseLevel1", typeof(double), typeof(AudioVisualizer),
            new FrameworkPropertyMetadata(0.12, FrameworkPropertyMetadataOptions.AffectsRender)),
        DependencyProperty.Register("PulseLevel2", typeof(double), typeof(AudioVisualizer),
            new FrameworkPropertyMetadata(0.12, FrameworkPropertyMetadataOptions.AffectsRender)),
        DependencyProperty.Register("PulseLevel3", typeof(double), typeof(AudioVisualizer),
            new FrameworkPropertyMetadata(0.12, FrameworkPropertyMetadataOptions.AffectsRender)),
        DependencyProperty.Register("PulseLevel4", typeof(double), typeof(AudioVisualizer),
            new FrameworkPropertyMetadata(0.12, FrameworkPropertyMetadataOptions.AffectsRender))
    };

    private const double CalmLevel = 0.12;

    public Color BarColor
    {
        get => (Color)GetValue(BarColorProperty);
        set => SetValue(BarColorProperty, value);
    }

    public int BarCount
    {
        get => (int)GetValue(BarCountProperty);
        set => SetValue(BarCountProperty, value);
    }

    public double BarWidth
    {
        get => (double)GetValue(BarWidthProperty);
        set => SetValue(BarWidthProperty, value);
    }

    public double BarGap
    {
        get => (double)GetValue(BarGapProperty);
        set => SetValue(BarGapProperty, value);
    }

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    public bool PulseWhenPlaying
    {
        get => (bool)GetValue(PulseWhenPlayingProperty);
        set => SetValue(PulseWhenPlayingProperty, value);
    }

    // Display-ready levels (one per visual bar)
    private float[] _display = new float[4];
    // Auto-gain: tracks recent peak per bar for normalization
    private float[] _peak = new float[4];
    // Cached frozen brush — OnRender runs every spectrum frame
    private SolidColorBrush? _barBrush;
    private Color _barBrushColor;
    private bool _pulsing;

    public AudioVisualizer()
    {
        Loaded += (_, _) =>
        {
            if (IsPlaying && PulseWhenPlaying) StartPulse();
        };
        Unloaded += (_, _) => StopPulse();
    }

    public void UpdateSpectrum(float[] data)
    {
        if (PulseWhenPlaying) return;

        int barCount = BarCount;
        if (_display.Length != barCount)
        {
            _display = new float[barCount];
            _peak = new float[barCount];
            for (int i = 0; i < barCount; i++) _peak[i] = 0.3f;
        }

        int bandsPerBar = Math.Max(1, data.Length / barCount);

        for (int i = 0; i < barCount; i++)
        {
            // Average a spread of input bands for this visual bar
            int start = i * bandsPerBar;
            int end = Math.Min(start + bandsPerBar, data.Length);
            float sum = 0;
            int count = 0;
            for (int j = start; j < end; j++)
            {
                sum += data[j];
                count++;
            }
            float avg = count > 0 ? sum / count : 0;

            // Auto-gain: slowly adapt peak so bars never stay maxed out
            if (avg > _peak[i])
                _peak[i] = _peak[i] * 0.5f + avg * 0.5f;   // rise toward new peak
            else
                _peak[i] = _peak[i] * 0.998f;               // slowly decay peak
            _peak[i] = Math.Max(_peak[i], 0.15f);            // floor so quiet audio still shows

            // Normalize against recent peak, cap at 0.75 so we never hit max
            float normalized = Math.Min(0.75f, avg / _peak[i] * 0.75f);

            // Smooth: fast rise, slow fall
            if (normalized > _display[i])
                _display[i] = _display[i] * 0.2f + normalized * 0.8f;
            else
                _display[i] = _display[i] * 0.85f + normalized * 0.15f;
        }

        InvalidateVisual();
    }

    private static void OnIsPlayingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var visualizer = (AudioVisualizer)d;
        if (!visualizer.PulseWhenPlaying) return;

        if (visualizer.IsPlaying && visualizer.IsLoaded) visualizer.StartPulse();
        else if (!visualizer.IsPlaying) visualizer.StopPulse();
    }

    private static void OnPulseModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var visualizer = (AudioVisualizer)d;
        if (visualizer.IsPlaying && visualizer.IsLoaded) visualizer.StartPulse();
        else visualizer.StopPulse();
    }

    private void StartPulse()
    {
        if (_pulsing) return;
        _pulsing = true;

        for (int i = 0; i < PulseLevels.Length; i++)
        {
            // Rightmost bar leads (0 ms); each step left waits another 120 ms.
            var animation = new DoubleAnimation(0.18, 1.0, TimeSpan.FromMilliseconds(700))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = TimeSpan.FromMilliseconds((PulseLevels.Length - 1 - i) * 120)
            };
            BeginAnimation(PulseLevels[i], animation);
        }
    }

    private void StopPulse()
    {
        if (!_pulsing) return;
        _pulsing = false;

        for (int i = 0; i < PulseLevels.Length; i++)
        {
            double current = (double)GetValue(PulseLevels[i]);
            BeginAnimation(PulseLevels[i], null);
            BeginAnimation(PulseLevels[i], new DoubleAnimation(current, CalmLevel,
                TimeSpan.FromMilliseconds(320)) { FillBehavior = FillBehavior.Stop });
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double h = ActualHeight;
        int count = BarCount;
        double bw = BarWidth;
        double gap = BarGap;

        if (count <= 0 || h <= 0) return;

        double pillRadius = bw / 2.0;
        double minH = bw;           // min = a circle
        double maxH = h;

        double totalW = count * bw + (count - 1) * gap;
        double startX = (ActualWidth - totalW) / 2.0;
        double centerY = h / 2.0;

        var color = BarColor;
        if (_barBrush == null || _barBrushColor != color)
        {
            _barBrush = new SolidColorBrush(color);
            _barBrush.Freeze();
            _barBrushColor = color;
        }
        var brush = _barBrush;

        for (int i = 0; i < count; i++)
        {
            float level = PulseWhenPlaying
                ? (float)(double)GetValue(PulseLevels[Math.Min(i, PulseLevels.Length - 1)])
                : (i < _display.Length ? _display[i] : 0);
            double barH = minH + level * (maxH - minH);

            double x = startX + i * (bw + gap);
            double y = centerY - barH / 2.0;

            dc.DrawRoundedRectangle(brush, null, new Rect(x, y, bw, barH), pillRadius, pillRadius);
        }
    }
}
