using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudLitePlayer;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

internal static partial class Program
{
    private static void CheckNeutralPalette(WindowFixture fixture)
    {
        static string Hex(Brush? value) => (value as SolidColorBrush)?.Color.ToString() ?? "";
        static string Resource(string key) => Hex((Brush)Application.Current.FindResource(key));
        var window = fixture.Window;
        var settings = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
            """{"ThemePreset":"Porcelain","GlassIntensity":"Standard","CoverCacheLimitMB":325}""")!;
        Check(settings.CoverCacheLimitMB == 325 &&
              !System.Text.Json.JsonSerializer.Serialize(settings).Contains("ThemePreset") &&
              window.FindName("CurrentThemeText") == null, "old skin preferences are ignored without changing other settings");
        Set(window, "_settings", settings);
        foreach (var color in new[] { Colors.AliceBlue, Colors.MidnightBlue })
        {
            Call(window, "AnimateAmbientPalette", new AmbientPalette { Primary = color, Secondary = color, Accent = color });
            Check(((AmbientPalette)Get(window, "_lastCoverPalette")!).Primary == color &&
                  Resource("ThemeTextPrimary") == "#FFECEEF0" && Resource("ThemeTextSecondary") == "#FFA2A7AE",
                "light and dark artwork updates keep neutral text");
            var play = fixture.Control<Button>("PlayAllBtn");
            Check(Hex(play.Background) == "#FFE0E1E3" && Hex(play.Foreground) == "#FF30343A" &&
                  Resource("ThemeSurfaceBrush") == "#14FFFFFF", "primary action contrast and secondary surface");
            Check(Hex(fixture.Control<Border>("BigProgressFill").Background) == "#FFD3D7DC" &&
                  Hex(fixture.Control<Border>("MiniProgressFill").Background) == "#FFD3D7DC" &&
                  Resource("ThemeFavoriteBrush") == "#FFCB656B", "transport and like colors survive artwork changes");
        }
        Check(window.Title == "咚咚音乐" && window.Icon != null &&
              fixture.Control<TextBlock>("MiniTitleText").Text == "咚咚音乐" &&
              window.TaskbarItemInfo.Description == "咚咚音乐 · 尚未播放歌曲",
              "window, idle transport and taskbar display the player name");
        Check(fixture.Control<Border>("SidebarLogoBtn").Background is SolidColorBrush { Color.A: 0 } &&
              Hex(fixture.Control<Border>("NavDiscoverIndicator").Background) == "#FFE0E1E3",
              "transparent logo and silver navigation indicator");
        Check(fixture.Control<Border>("SidebarLogoBtn").Child is Image { Source: BitmapImage logo } &&
              fixture.Control<Border>("CompactSidebarLogoBtn").Child is Image compact &&
              ReferenceEquals(logo, compact.Source) && logo.PixelWidth is > 0 and < 512 &&
              compact.Height == CloudLitePlayer.Helpers.UiMetrics.IconSize && compact.Stretch == Stretch.Uniform &&
              window.FindName("SidebarBrandText") == null,
              "both sidebar widths share one downsampled logo without a separate name");
        Console.WriteLine("PASS neutral palette: legacy settings, cover changes, primary and secondary controls, transport, favorites and sidebar");
    }

    // Exercise a native desktop overlay only in a fresh staging directory, never against a user's settings.
    private static void CheckDesktopLyricsWindow(WindowFixture fixture)
    {
        Check(MediaIdentity.IsInstalled && AppContext.BaseDirectory.StartsWith(Path.Combine(Path.GetTempPath(), "DDMusic-"),
                  StringComparison.OrdinalIgnoreCase) && !Directory.Exists(MediaIdentity.DataDirectory), "isolated desktop lyric settings");
        var window = fixture.Window;
        var desktop = new DesktopLyricsWindow { Opacity = 0, ShowActivated = false };
        try
        {
            Check(desktop.Title == "咚咚音乐 桌面歌词", "desktop lyrics use the player name");
            Set(window, "_fgClassBuf", new char[64]);
            Set(window, "_desktopLyricsWindow", desktop);
            Set(window, "_lyrics", new List<LyricLine>());
            var settings = (AppSettings)Get(window, "_settings")!;
            settings.DesktopLyricsOnMinimize = true;
            settings.DesktopLyricsClickThrough = true;
            var toggle = fixture.Control<Button>("DesktopLyricsToggleBtn");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(desktop.IsVisible && !desktop.IsHitTestVisible && toggle.ToolTip is "关闭桌面歌词",
                "clicking the character starts desktop lyrics with the previous click-through setting");
            Check(toggle.Background is SolidColorBrush { Color.A: 0 } &&
                  toggle.BorderBrush is SolidColorBrush { Color.A: > 0 },
                "desktop lyrics show a selection marker on a transparent button");
            var clickThrough = fixture.Control<CheckBox>("DesktopClickThroughSwitch");
            clickThrough.IsChecked = false;
            clickThrough.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(desktop.IsHitTestVisible && !settings.DesktopLyricsClickThrough, "preferences unlock the overlay while it is open");
            CheckDesktopRendering(desktop, settings);
            CheckDesktopOptions(fixture, desktop, settings);
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!desktop.IsVisible && toggle.ToolTip is "开启桌面歌词" && settings.DesktopLyricsOnMinimize == false,
                "the same button hides the desktop lyrics and clears the enabled state");
            Check(toggle.BorderBrush is SolidColorBrush { Color.A: 0 },
                "desktop lyrics clear the selection marker when closed");
            Console.WriteLine("PASS desktop lyrics: show, restore saved state, unlock from preferences, hide");
        }
        finally { desktop.Close(); }
    }

    private static void CheckPlaybackSurface(WindowFixture fixture)
    {
        var window = fixture.Window;
        Set(window, "_createdPlaylists", new ObservableCollection<PlaylistItem>());
        Set(window, "_activeViewKey", "search");
        Set(window, "_idleHideTimer", new DispatcherTimer());
        Set(window, "_lyrics", new List<LyricLine>());
        Check(window.FindName("BackNavBtn") == null && window.FindName("CompactBackBtn") == null &&
              window.FindName("SidebarCollapseBtn") is Button, "both sidebar layouts only keep their collapse/expand action");
        var home = fixture.Control<Button>("PlaybackHomeBtn");
        var lyrics = fixture.Control<Button>("DesktopLyricsToggleBtn");
        var actions = (StackPanel)lyrics.Parent;
        int position = actions.Children.IndexOf(lyrics);
        Check(lyrics.Content is "词" && actions.Children[position - 1] == fixture.Control<Button>("BigAddToPlaylistBtn") &&
              actions.Children[position + 1] == fixture.Control<Button>("LyricsActionsBtn") &&
              window.FindName("DesktopLyricsLockBtn") == null && window.FindName("DesktopClickThroughSwitch") != null,
            "desktop lyric toggle sits between playlist and lyric controls, with click-through in preferences");
        Call(window, "UpdateDesktopLyricsToggleVisual");
        Check(lyrics.ToolTip is "开启桌面歌词" && home.Width == 42 && home.Height == 42,
            "the Home button keeps its full click target");
        Check(home.Content is Canvas { Width: 14, Height: 14 } icon &&
              icon.Children[0] is System.Windows.Shapes.Path { StrokeThickness: 1.4 },
            "the Home glyph matches the immersive window controls");
        LayoutPreview(window.RootGrid, 1160, 740);
        var bar = window.TopPlayerBarHost;
        var miniButtons = ((StackPanel)window.PlayModeBtn.Parent).Children.OfType<Button>()
            .Concat([window.MuteBtn, window.MiniLikeBtn, window.QueueBtn]);
        foreach (var button in miniButtons)
        {
            var glyph = (System.Windows.Shapes.Path)((Viewbox)button.Content).Child;
            var bounds = glyph.RenderedGeometry.Bounds;
            var center = glyph.TranslatePoint(new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2), bar);
            Check(!bounds.IsEmpty && Math.Abs(center.Y - bar.ActualHeight / 2) < 0.1,
                $"{button.Name} {button.ToolTip} is centered on the mini player axis");
        }
        var transport = ((Grid)window.BigPlayModeBtn.Parent).Children.OfType<StackPanel>().Single();
        var controls = transport.Children.OfType<Button>().ToArray();
        window.ImmersiveLyricsLayer.Visibility = Visibility.Visible;
        window.BigAddToPlaylistBtn.Visibility = Visibility.Visible;
        LayoutPreview(window.RootGrid, 1160, 740);
        foreach (var button in new[] { window.BigAddToPlaylistBtn, controls.First(), controls.Last() })
        {
            var glyph = (System.Windows.Shapes.Path)button.Content;
            var bounds = glyph.RenderedGeometry.Bounds;
            var center = glyph.TranslatePoint(new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2), button);
            Check(!bounds.IsEmpty && Math.Abs(center.X - button.ActualWidth / 2) < 0.5 &&
                  Math.Abs(center.Y - button.ActualHeight / 2) < 0.5,
                $"{button.ToolTip} centers the visible path in its hit target");
        }
        window.ImmersiveLyricsLayer.Visibility = Visibility.Collapsed;
        window.BigAddToPlaylistBtn.Visibility = Visibility.Collapsed;

        bool Back()
        {
            var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.XButton1)
                { RoutedEvent = Mouse.PreviewMouseDownEvent };
            window.RaiseEvent(e);
            return e.Handled;
        }
        Check(!Back() && Get(window, "_activeViewKey") is "search", "no page history navigation from the main window");
        Set(window, "_isLyricsViewOpen", true);
        Check(Back() && Get(window, "_isLyricsViewOpen") is false && Get(window, "_activeViewKey") is "search" && !Back(),
            "mouse Back closes only the overlay, a second press leaves the current page intact");
        Set(window, "_isLyricsViewOpen", true);
        home.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Get(window, "_isLyricsViewOpen") is false && Get(window, "_activeViewKey") is "search",
            "Home closes playback without navigating away");

        var tracks = Enumerable.Range(1, 10).Select(i => new TrackItem { Name = "曲目" + i, CoverUrl = "cover" + i }).ToList();
        tracks.Add(new TrackItem { Name = "别名", Artists = "林间", CoverUrl = "cover1" });
        tracks.Add(new TrackItem { Name = "无图" });
        var picker = new PlaylistCoverPicker(tracks, "cover9");
        var dialog = picker.CreateDialog();
        LayoutPreview((FrameworkElement)dialog.Content, (int)dialog.Width, (int)dialog.Height);
        Check(picker.Covers.Items.Count == 2 && picker.Covers.SelectedItem == tracks[8] && picker.Previous.IsEnabled,
            "picker opens on the current cover and excludes duplicates and missing art");
        picker.Previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(picker.Covers.Items.Count == 8 && !picker.Confirm.IsEnabled, "off-page selection cannot be submitted");
        picker.Query.Text = "林间";
        Check(picker.Covers.Items.Count == 1 && picker.Covers.Items[0] == tracks[10], "search finds alternate songs sharing an album cover");
        TrackItem? selected = null;
        picker.Accepted += track => selected = track;
        picker.Covers.SelectedIndex = 0;
        picker.Confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(selected == tracks[10], "confirm returns the chosen song");
        picker.Reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(selected == null, "restore automatic choice");
        picker.Query.Text = "无图";
        Check(picker.Empty.Visibility == Visibility.Visible && !picker.Confirm.IsEnabled, "empty search cannot apply a missing cover");
        Console.WriteLine("PASS playback: sidebar, mouse Back, Home, desktop lyric controls and playlist cover picker");
    }

    private static void RenderPlaybackSurface(WindowFixture fixture, string output, MusicFolder folder,
        ImageCacheService images, ImageSource artwork)
    {
        foreach (var song in folder.Tracks)
            AwaitPreview(images.GetImageAsync(song.CoverUrl, 224));
        var picker = new PlaylistCoverPicker(folder.Tracks, folder.CoverUrl);
        var dialog = picker.CreateDialog();
        dialog.DialogGlass.Connect(fixture.Window);
        RenderPreview((FrameworkElement)dialog.Content, output, "playlist-cover-picker.png", (int)dialog.Width, (int)dialog.Height);
        dialog.DialogGlass.Disconnect();

        var window = fixture.Window;
        var track = folder.CoverTrack!;
        fixture.Select(track, folder.Tracks);
        fixture.ChangeTrack(track);
        Set(window, "_isLyricsViewOpen", true);
        Set(window, "_lyrics", new List<LyricLine>());
        Call(window, "BindLyricsToVisualTree");
        Call(window, "UpdateDesktopLyricsToggleVisual");
        Call(window, "SetImmersiveArtwork", artwork, Stretch.UniformToFill);
        fixture.Control<TextBlock>("BigTitleText").BeginAnimation(UIElement.OpacityProperty, null);
        fixture.Control<TextBlock>("BigTotalTimeText").Text = track.DurationText;
        fixture.Control<TextBlock>("BigCurrentTimeText").Text = "00:02";
        Call(window, "UpdateProgressBarVisuals", 2000d / track.DurationMs);
        var shell = fixture.Control<Grid>("MainShellGrid");
        var layer = fixture.Control<Grid>("ImmersiveLyricsLayer");
        shell.Visibility = Visibility.Hidden;
        layer.Visibility = Visibility.Visible;
        layer.Opacity = 1;
        fixture.Control<TranslateTransform>("LyricsLayerTranslate").Y = 0;
        LayoutPreview((FrameworkElement)window.Content, 1160, 740);
        Call(window, "UpdateFullscreenProportions");
        RenderPreview((FrameworkElement)window.Content, output, "playback-controls.png", 1160, 740);
        Set(window, "_isLyricsViewOpen", false);
        layer.Visibility = Visibility.Collapsed;
        shell.Visibility = Visibility.Visible;
    }
}
