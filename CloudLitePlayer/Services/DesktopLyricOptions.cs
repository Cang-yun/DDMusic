using System.Text.Json.Serialization;

namespace CloudLitePlayer.Services;

public sealed class DesktopLyricOptions
{
    public const string DefaultText = "#FFFFFF";
    public const string DefaultHighlight = "#ECE6CD";
    public const string DefaultShadow = "#000000";
    public const string DefaultFont = "Microsoft YaHei";

    public string FontFamily { get; set; } = DefaultFont;

    // Older settings always saved the default. Read that key once and keep explicit
    // choices (including YaHei UI) made in the new picker on subsequent launches.
    [JsonPropertyName("Font")]
    public string? LegacyFont
    {
        set
        {
            if (!string.IsNullOrWhiteSpace(value) && value != "Microsoft YaHei UI")
                FontFamily = value;
        }
    }

    public string Align { get; set; } = "Center";
    public bool AnchorStart { get; set; }
    public double Gap { get; set; } = 15;
    public string NormalColor { get; set; } = DefaultText;
    public string ActiveColor { get; set; } = DefaultHighlight;
    public bool Shadow { get; set; } = true;
    public string ShadowColor { get; set; } = DefaultShadow;
    public double ShadowOpacity { get; set; } = .18;
    public bool WordSync { get; set; } = true;
    public bool DelayScroll { get; set; } = true;
    public bool Zoom { get; set; }
    public bool? Translation { get; set; }
    public bool Pin { get; set; } = true;
    public bool HideWhenPaused { get; set; } = true;
    public bool HideInFullscreen { get; set; } = true;
    public bool HideOnHover { get; set; }
    public bool PlaybackControls { get; set; }
    public double VerticalWidth { get; set; } = 360;
    public double VerticalHeight { get; set; } = 520;

    internal static double FontSize(AppSettings settings) => Math.Clamp(
        settings.DesktopLyricsStyle == "Classic" ? settings.DesktopLyricsFontSize : settings.DesktopLyricsImmersiveFontSize, 10, 80);

    internal static void SetFontSize(AppSettings settings, double value)
    {
        value = Math.Clamp(value, 10, 80);
        if (settings.DesktopLyricsStyle == "Classic") settings.DesktopLyricsFontSize = value;
        else settings.DesktopLyricsImmersiveFontSize = value;
    }
}
