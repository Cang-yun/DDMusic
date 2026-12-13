using System.Windows;

namespace CloudLitePlayer.Helpers;

/// <summary>Shared dimensions in WPF device-independent pixels, including the glass shader and image clips.</summary>
public static class UiMetrics
{
    public static CornerRadius WindowCorners { get; } = new(6);
    public static CornerRadius PanelCorners { get; } = new(6);
    public static CornerRadius SectionCorners { get; } = new(4);
    public static CornerRadius ControlCorners { get; } = new(3);
    public static CornerRadius ArtworkCorners { get; } = new(2);
    public static CornerRadius RowCorners { get; } = new(1);

    public static double ArtworkRadius => ArtworkCorners.TopLeft;
    public static double PanelRadius => PanelCorners.TopLeft;
    public static double PanelInsetRadius => PanelRadius - 1;

    public const double IconSize = 14;
    public const double IconStroke = 1.4;
    public const double TrackThickness = 2;
    public const double ImmersiveTrackThickness = 4;
    public const double PlayerHeight = 56;
    private const double PlayerBottom = 16;
    private const double ContentGap = 12;
    public static Thickness PlayerMargin { get; } = new(92, 0, 18, PlayerBottom);
    public static Thickness TrackListInset { get; } = new(0, 0, 0, PlayerHeight + PlayerBottom + ContentGap);
    public static Thickness TrackPadding { get; } = new(13, 7, 13, 7);
    public static Thickness SectionPadding { get; } = new(14);
    public static Thickness SectionSpacing { get; } = new(0, 0, 0, 16);
    public static Thickness IconGap { get; } = new(0, 0, 7, 0);
}
