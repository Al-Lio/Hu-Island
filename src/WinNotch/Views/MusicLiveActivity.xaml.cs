using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WinNotch.Models;
using WinNotch.Services;

namespace WinNotch.Views;

/// <summary>
/// Retired closed-notch media ticker. The closed notch is strictly
/// battery / eyes / visualizer now, so this control stays bound for API
/// compatibility but is never visible and never animates a title marquee.
/// </summary>
public partial class MusicLiveActivity : UserControl
{
    private bool _userEnabled = true;

    /// <summary>Kept in sync with ShowMusicControls for the expanded hub.</summary>
    public bool UserEnabled
    {
        get => _userEnabled;
        set => _userEnabled = value;
    }

    public MusicLiveActivity()
    {
        InitializeComponent();
        Visibility = Visibility.Collapsed;

        // Last-resort guard: even if a caller tries to show it, snap shut.
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Visibility = Visibility.Collapsed;
        };
    }

    public void Bind(MediaService mediaService, AudioCaptureService audioCaptureService)
    {
        var info = mediaService.MediaInfo;
        info.PropertyChanged += (_, _) => Dispatcher.Invoke(() => UpdateCompact(info));
        UpdateCompact(info);
    }

    private void UpdateCompact(MediaInfo info)
    {
        Visibility = Visibility.Collapsed;

        // Keep the hidden content coherent without ever showing or scrolling it.
        CompactAlbumArt.Source = info.AlbumArt;
        CompactTitle.Text = info.Title;

        var color = info.DominantColor;
        double brightness = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255.0;
        CompactVisualizer.BarColor = brightness < 0.3 ? Colors.White : color;
    }
}
