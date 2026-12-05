using System.Windows;
using System.Text.Json.Serialization;

namespace WinNotch.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NotchDock
{
    Top,
    Left,
    Right
}

public static class NotchConstants
{
    // Closed dimensions (before DPI scaling)
    // Slim pill: battery ring | eyes + glow | audio visualizer.
    public const double ClosedWidth = 195;
    public const double ClosedHeight = 34;

    // Peek dimensions (slightly expanded on hover)
    public const double PeekWidth = 204;
    public const double PeekHeight = 36;

    // HUD dimensions (wider for volume/brightness slider)
    public const double HudWidth = 320;

    // Open dimensions (compact hub: header, feature page, dock)
    public const double OpenWidth = 440;
    public const double OpenHeight = 215;
    public const double OpenSettingsHeight = 470;

    // Corner radii — small concave "ears" on top, deep pill curves below
    public const double ClosedTopRadius = 10;
    public const double ClosedBottomRadius = 18;
    public const double OpenTopRadius = 12;
    public const double OpenBottomRadius = 28;

    // Window padding around notch for shadow / ambient glow space
    public const double WindowPadding = 20;

    // Animation
    public const double SpringResponse = 0.40;
    public const double SpringDamping = 0.82;

    // Hover
    public const int HoverOpenDelayMs = 200;
    public const int HoverCloseDelayMs = 150;

    // File Shelf
    public const double ShelfRowHeight = 44;
    public const double OpenHeightWithShelf = 215;
    public const double OpenSettingsHeightWithShelf = 470;

    // Shadow
    public static readonly System.Windows.Media.Color ShadowColor = System.Windows.Media.Color.FromArgb(180, 0, 0, 0);
    public const double ShadowBlurRadius = 18;
    public const double ShadowDepth = 4;

    // Side dock vertical open dimensions
    public const double SideOpenWidth = 168;    // how far the notch protrudes from edge
    public const double SideOpenHeight = 470;   // tall axis along screen edge

    // Drag & Dock
    public const double DragThreshold = 3;        // pixels before drag starts
    public const double EdgeSnapDistance = 80;     // px from screen edge to snap
    public const double ThrowVelocityThreshold = 800; // px/s to register as throw
}
