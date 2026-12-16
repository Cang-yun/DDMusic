using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Views;

public partial class DesktopLyricsSettings : UserControl
{
    private sealed record FontChoice(string Family)
    {
        public string Label => Family == DesktopLyricOptions.DefaultFont ? "微软雅黑 Bold" : Family;
    }

    private readonly AppSettings _settings;
    private DesktopLyricOptions Options => _settings.DesktopLyrics;
    private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private bool _loading = true;
    internal event Action? Changed;

    internal DesktopLyricsSettings(AppSettings settings)
    {
        _settings = settings;
        InitializeComponent();
        _save.Tick += (_, _) => Flush();
        Faces.ItemsSource = Fonts.SystemFontFamilies.Select(f => f.Source).Append(Options.FontFamily)
            .Append(DesktopLyricOptions.DefaultFont).Distinct().Order(StringComparer.CurrentCultureIgnoreCase)
            .Select(f => new FontChoice(f)).ToArray();
        PopulateSwatches(NormalInkSwatches, NormalInk);
        PopulateSwatches(ActiveInkSwatches, ActiveInk);
        PopulateSwatches(ShadowInkSwatches, ShadowInk);
        Refresh();
    }

    private void PopulateSwatches(Panel panel, TextBox editor)
    {
        foreach (string color in new[] { DesktopLyricOptions.DefaultText, DesktopLyricOptions.DefaultHighlight,
                     "#ABCBFA", "#D9BBE9", "#F1BAAA", "#EDD7A6", editor == ShadowInk ? DesktopLyricOptions.DefaultShadow : "#343943" })
        {
            var button = new Button
            {
                Width = 25, Height = 26, ToolTip = color, Style = (Style)FindResource("GhostIconButtonStyle"),
                Content = new Border { Width = 15, Height = 15, CornerRadius = new(2),
                    Background = DesktopLyricView.ColorBrush(color, DesktopLyricOptions.DefaultText) }
            };
            button.Click += (_, _) => editor.Text = color;
            panel.Children.Add(button);
        }
    }

    internal void Refresh()
    {
        _loading = true;
        var options = Options;
        bool vertical = _settings.DesktopLyricsStyle == "Vertical";
        bool single = _settings.DesktopLyricsStyle == "Classic";
        ((Button)Alignment.Children[0]).Content = vertical ? "靠上" : "左对齐";
        ((Button)Alignment.Children[2]).Content = vertical ? "靠下" : "右对齐";
        ((Button)Anchor.Children[1]).Content = vertical ? "靠右" : "靠上";
        AnchorRow.Visibility = LineGapRow.Visibility = single ? Visibility.Collapsed : Visibility.Visible;
        DelayScroll.IsEnabled = !single;
        Select(Mode, _settings.DesktopLyricsStyle);
        Select(Alignment, options.Align);
        Select(Anchor, options.AnchorStart ? "Start" : "Center");
        Faces.SelectedValue = options.FontFamily;
        SizeSetting.Value = DesktopLyricOptions.FontSize(_settings);
        LineGap.Value = options.Gap;
        Alpha.Value = Math.Round(_settings.DesktopLyricsOpacity * 100);
        ShadowAlpha.Value = Math.Round(options.ShadowOpacity * 100);
        UpdateValues();
        NormalInk.Text = options.NormalColor;
        ActiveInk.Text = options.ActiveColor;
        NormalInkSample.Background = DesktopLyricView.ColorBrush(options.NormalColor, DesktopLyricOptions.DefaultText);
        ActiveInkSample.Background = DesktopLyricView.ColorBrush(options.ActiveColor, DesktopLyricOptions.DefaultHighlight);
        ShadowSetting.IsChecked = options.Shadow;
        ShadowInk.Text = options.ShadowColor;
        ShadowInkSample.Background = DesktopLyricView.ColorBrush(options.ShadowColor, DesktopLyricOptions.DefaultShadow);
        ShowTranslation.IsChecked = options.Translation ?? _settings.ShowLyricsTranslation;
        WordSync.IsChecked = options.WordSync;
        Zoom.IsChecked = options.Zoom;
        DelayScroll.IsChecked = options.DelayScroll;
        Pin.IsChecked = options.Pin;
        PlaybackControls.IsChecked = options.PlaybackControls;
        PauseHide.IsChecked = options.HideWhenPaused;
        FullscreenHide.IsChecked = options.HideInFullscreen;
        HoverHide.IsChecked = options.HideOnHover;
        _loading = false;
    }

    private void Select(Panel panel, string selected)
    {
        foreach (Button button in panel.Children)
        {
            bool active = (string)button.Tag == selected;
            button.Background = active ? (Brush)FindResource("ThemeAccentSoftBrush") : Brushes.Transparent;
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void Select_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var value = (string)button.Tag;
        if (button.Parent == Mode) _settings.DesktopLyricsStyle = value;
        else if (button.Parent == Alignment) Options.Align = value;
        else Options.AnchorStart = value == "Start";
        Refresh();
        Apply();
    }

    private void UpdateValues()
    {
        SizeSettingValue.Text = SizeSetting.Value.ToString("0");
        LineGapValue.Text = LineGap.Value.ToString("0");
        AlphaValue.Text = Alpha.Value.ToString("0") + "%";
        ShadowAlphaValue.Text = ShadowAlpha.Value.ToString("0") + "%";
    }

    private void Adjust_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        if (sender == Alpha) _settings.DesktopLyricsOpacity = e.NewValue / 100;
        else if (sender == ShadowAlpha) Options.ShadowOpacity = e.NewValue / 100;
        else if (sender == LineGap) Options.Gap = e.NewValue;
        else DesktopLyricOptions.SetFontSize(_settings, e.NewValue);
        UpdateValues();
        Apply();
    }

    private void Faces_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || Faces.SelectedItem is not FontChoice face) return;
        Options.FontFamily = face.Family;
        Apply();
    }

    private void Color_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        var value = ((TextBox)sender).Text.Trim().TrimStart('#');
        if (value.Length != 6 || !value.All(Uri.IsHexDigit)) return;
        string hex = "#" + value.ToUpperInvariant();
        if (sender == NormalInk) Options.NormalColor = hex;
        else if (sender == ShadowInk) Options.ShadowColor = hex;
        else Options.ActiveColor = hex;
        (sender == NormalInk ? NormalInkSample : sender == ShadowInk ? ShadowInkSample : ActiveInkSample).Background =
            DesktopLyricView.ColorBrush(hex, DesktopLyricOptions.DefaultText);
        Apply();
    }

    private void Color_LostFocus(object sender, RoutedEventArgs e)
    {
        ((TextBox)sender).Text = sender == NormalInk ? Options.NormalColor :
            sender == ShadowInk ? Options.ShadowColor : Options.ActiveColor;
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        Options.Shadow = ShadowSetting.IsChecked == true;
        if (sender == ShowTranslation) Options.Translation = ShowTranslation.IsChecked == true;
        Options.WordSync = WordSync.IsChecked == true;
        Options.Zoom = Zoom.IsChecked == true;
        Options.DelayScroll = DelayScroll.IsChecked == true;
        Options.Pin = Pin.IsChecked == true;
        Options.PlaybackControls = PlaybackControls.IsChecked == true;
        Options.HideWhenPaused = PauseHide.IsChecked == true;
        Options.HideInFullscreen = FullscreenHide.IsChecked == true;
        Options.HideOnHover = HoverHide.IsChecked == true;
        Apply();
    }

    private void Apply()
    {
        Changed?.Invoke();
        _save.Stop();
        _save.Start();
    }

    internal void Flush()
    {
        if (!_save.IsEnabled) return;
        _save.Stop();
        AppSettingsService.Save(_settings);
    }
}
