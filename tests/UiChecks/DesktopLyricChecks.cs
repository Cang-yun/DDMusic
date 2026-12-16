using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudLitePlayer;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

internal static partial class Program
{
    private static void CheckLyricInk(WindowFixture fixture)
    {
        var window = fixture.Window;
        var defaults = new TextBlock();
        bool UsesDefaultRendering(FrameworkElement element) =>
            TextOptions.GetTextFormattingMode(element) == TextOptions.GetTextFormattingMode(defaults) &&
            TextOptions.GetTextRenderingMode(element) == TextOptions.GetTextRenderingMode(defaults) &&
            TextOptions.GetTextHintingMode(element) == TextOptions.GetTextHintingMode(defaults) &&
            RenderOptions.GetClearTypeHint(element) == RenderOptions.GetClearTypeHint(defaults);
        foreach (var root in new FrameworkElement[] { window, window.SearchSuggestCard, window.ActionPopupSurface,
                     (FrameworkElement)window.AddToPlaylistPopup.Child, new PlayerDialog("测试", 406) })
        {
            Check(root.GetValue(TextBlock.FontFamilyProperty) is FontFamily { Source: "Microsoft YaHei" } &&
                  UsesDefaultRendering(root),
                $"shared typography at {root.GetType().Name} {root.Name}");
        }
        Check(new FrameworkElement[] { window.HomeContent, window.SearchBox, window.SearchSourceText, window.UserNameText,
                  window.MiniTitleText, window.BigTitleText, window.BigAlbumText, window.LyricsItemsControl,
                  window.SettingsTitleText }.All(element =>
                      element.GetValue(TextBlock.FontFamilyProperty) is FontFamily { Source: "Microsoft YaHei" } &&
                      UsesDefaultRendering(element)),
            "home, search, account, both players, lyrics and settings use YaHei with WPF text defaults");
        var view = new DesktopLyricView();
        view.Configure(new AppSettings());
        Check(Get(view, "_font") is Typeface { FontFamily.Source: "Microsoft YaHei", Weight: var weight }
              && weight == FontWeights.Bold, "default desktop ink requests the bold YaHei face");
        Check(UsesDefaultRendering(view), "desktop and preview leave hinting and rasterization to WPF");

        foreach (var (mode, text) in new[] { ("Classic", "风吹过窗台"), ("Immersive", "风吹过窗台"),
                                          ("Vertical", "风吹过窗台"), ("Vertical", "Blue moon") })
        {
            var settings = new AppSettings { DesktopLyricsStyle = mode };
            settings.DesktopLyrics.Shadow = false;
            settings.DesktopLyrics.ActiveColor = "#0099FF";
            view.Configure(settings);
            view.SetLines([new(text, "", [new(0, 2, 200, 400), new(2, text.Length - 2, 600, 400)], 1000)], "", "");
            const int w = 320, h = 220;
            (int Blue, int Coverage) Sample(int time)
            {
                view.SetPosition(0, time);
                LayoutPreview(view, w, h);
                var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                bmp.Render(view);
                var pixels = new byte[w * h * 4];
                bmp.CopyPixels(pixels, w * 4, 0);
                int blue = 0, alpha = 0;
                for (int p = 0; p < pixels.Length; p += 4)
                {
                    blue += pixels[p] - pixels[p + 2];
                    alpha += pixels[p + 3];
                }
                return (blue, alpha);
            }
            var before = Sample(1000);
            var during = Sample(1600);
            var after = Sample(2050);
            Check(before.Coverage > 0 && before.Blue == 0 && during.Blue > 0 && after.Blue > during.Blue &&
                  after.Blue >= after.Coverage * .97, $"{mode} word brush follows the text direction ({before}, {during}, {after})");
            Check(Math.Abs(before.Coverage - after.Coverage) <= before.Coverage * .002 &&
                  Math.Abs(before.Coverage - during.Coverage) <= before.Coverage * .002,
                $"{mode} highlighting changes ink color without thickening glyph edges");
        }
    }

    private static void CheckDesktopRendering(DesktopLyricsWindow desktop, AppSettings settings)
    {
        desktop.SetFullscreen(false);
        var surface = desktop.Lyrics;
        var rows = LrcParser.Parse("[00:00]第一句\n[00:03]月亮落在屋顶\n[00:08]最后一句", "[00:03]Moonlight");
        var text = new LyricText("", WordLyric: "[00:03]<0,1000>月亮<1000,2000>落在<3000,1500>屋顶");
        var saved = new LocalLibrary.SavedLyric { Text = System.Text.Json.JsonSerializer.Serialize(text) };
        desktop.SetLyricsList(rows, null, saved);
        desktop.SetPlayState(true);
        desktop.UpdateLayout();
        Check(!desktop.Suppressed && !desktop.ShowInTaskbar && desktop.Topmost, "desktop resumes without a taskbar entry");
        Check(surface.Effect is System.Windows.Media.Effects.DropShadowEffect { Color: var defaultShadow, Opacity: .18 }
              && defaultShadow == Colors.Black && surface.Opacity == 1, "desktop default ink is opaque with a subtle black shadow");
        settings.DesktopLyrics.Shadow = false;
        settings.DesktopLyrics.ActiveColor = "#0099FF";
        settings.DesktopLyrics.NormalColor = "#EEEEEE";

        int AccentPixels()
        {
            desktop.UpdateLayout();
            int w = (int)surface.ActualWidth, h = (int)surface.ActualHeight;
            var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(surface);
            var pixels = new byte[w * h * 4];
            bmp.CopyPixels(pixels, w * 4, 0);
            int count = 0;
            for (int i = 0; i < pixels.Length; i += 4)
                if (pixels[i] - pixels[i + 2] > 100) count++;
            return count;
        }

        foreach (string mode in new[] { "Classic", "Vertical", "Immersive" })
        {
            settings.DesktopLyricsStyle = mode;
            desktop.ApplySettings(settings);
            desktop.SetPosition(1, TimeSpan.FromMilliseconds(3200));
            int first = AccentPixels();
            for (int ms = 3300; ms <= 7400; ms += 100) desktop.SetPosition(1, TimeSpan.FromMilliseconds(ms));
            int last = AccentPixels();
            Check(surface.HasWordTiming && last > first + 40, $"{mode} reveals the actual text over time ({first} to {last})");
            desktop.SetPosition(1, TimeSpan.FromMilliseconds(3200));
            Check(AccentPixels() < last, mode + " rewind resets the timed mask");
            desktop.SetPosition(2, TimeSpan.FromSeconds(8));
            Check(!surface.HasWordTiming && surface.ActiveIndex == 2 && AccentPixels() > 0, mode + " seek displays an ordinary line");
        }

        desktop.SetPosition(0, TimeSpan.FromMilliseconds(2900));
        desktop.SetPosition(1, TimeSpan.FromMilliseconds(3010));
        Check(surface.Scroll < 1, "delayed scroll starts on the preceding line");
        PumpUntil(() => Math.Abs(surface.Scroll - 1) < .001);
        surface.Browse(-70);
        Check(surface.Browsing, "wheel and text dragging detach from automatic scroll");
        PumpUntil(() => !surface.Browsing && Math.Abs(surface.Scroll - 1) < .001);
        Check(surface.ActiveIndex == 1, "manual browsing returns during a long line");
        surface.Browse(-70);
        desktop.SetPosition(0, TimeSpan.Zero);
        Check(!surface.Browsing && surface.ActiveIndex == 0, "seeking stops manual browsing immediately");
        desktop.SetPosition(1, TimeSpan.FromMilliseconds(3000));
        settings.DesktopLyrics.WordSync = false;
        desktop.ApplySettings(settings);
        Check(!surface.HasWordTiming && AccentPixels() > 0, "word animation can be disabled");
        desktop.SetFullscreen(true);
        Check(desktop.Suppressed && desktop.IsVisible, "fullscreen suppression preserves the enabled state");
        desktop.SetFullscreen(false);
        desktop.SetPlayState(false);
        Check(desktop.Suppressed, "paused desktop lyrics are suppressed");
        desktop.SetPlayState(true);
        Check(!desktop.Suppressed, "resume restores the overlay");
        desktop.SetLyricsList([], null);
        Check(!surface.HasWordTiming, "changing tracks clears word highlighting");
        Console.WriteLine("PASS desktop rendering: word masks, rewind, delay and return, fallback, pause and fullscreen");
    }

    private static void CheckSettingsCursor(WindowFixture fixture)
    {
        var window = fixture.Window;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        Set(window, "_idleHideTimer", timer);
        Set(window, "_isLyricsViewOpen", true);
        window.ImmersiveLyricsLayer.Visibility = Visibility.Visible;
        try
        {
            // An inactive test window never hides its cursor on its own. Recreate
            // the state of an active player that was idle before the gear click.
            Call(window, "SetImmersiveIdleState", true);
            Call(window, "SetImmersiveCursorHidden", true);
            Check(window.ImmersiveLyricsLayer.Cursor == Cursors.None && Mouse.OverrideCursor != Cursors.None,
                "idle playback hides its own pointer without overriding other windows");
            Call(window, "OpenDesktopSettings", false);
            Check(Get(window, "_isImmersiveCursorHidden") is false &&
                  !window.ImmersiveLyricsLayer.ForceCursor && Mouse.OverrideCursor != Cursors.None,
                "desktop toolbar settings release an already hidden playback cursor");
            object[] cursorMessage = [IntPtr.Zero, 0x0020, IntPtr.Zero, IntPtr.Zero, false];
            Call(window, "WndProcHook", cursorMessage);
            Check(cursorMessage[4] is false, "settings leave native cursor selection to WPF");
            Call(window, "ImmersiveLyricsLayer_MouseLeave", window.ImmersiveLyricsLayer,
                new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount));
            Call(window, "SyncImmersiveAutoHideTimer");
            Check(!timer.IsEnabled && Get(window, "_isImmersiveIdle") is false,
                "crossing the settings overlay cannot restart immersive auto-hide");
            Call(window, "CloseSettingsPanel");
            Check(timer.IsEnabled, "closing settings restarts the playback idle countdown");
            Set(window, "_isCoverFocusMode", true);
            Call(window, "ShowSettingsOverlay");
            Call(window, "OpenDesktopSettings", true);
            Check(!timer.IsEnabled, "preferences stop an active cover-focus countdown before desktop settings");
            Call(window, "SettingsBack_Click", window.SettingsBackBtn, new RoutedEventArgs());
            Check(!timer.IsEnabled, "returning to preferences keeps playback auto-hide suspended");
            ((AppSettings)Get(window, "_settings")!).AutoHideOnCoverFocusPage = false;
            Call(window, "CloseSettingsPanel");
            Check(!timer.IsEnabled, "closing preferences respects the disabled auto-hide setting");
        }
        finally
        {
            timer.Stop();
            Call(window, "SetImmersiveCursorHidden", false);
        }
    }

    private static void CheckDesktopOptions(WindowFixture fixture, DesktopLyricsWindow desktop, AppSettings settings)
    {
        var window = fixture.Window;
        Set(window, "_isSettingsOpen", true);
        window.SettingsOverlay.Visibility = Visibility.Visible;
        Call(window, "OpenDesktopSettings", true);
        LayoutPreview(window.RootGrid, 1160, 740);
        var page = (DesktopLyricsSettings)window.DesktopOptionsHost.Content;
        var selectedFont = (TextBlock)page.Faces.Template.FindName("SelectedFontName", page.Faces);
        Check(selectedFont.Text == "微软雅黑 Bold" &&
              page.Faces.SelectedValue as string == "Microsoft YaHei", "font picker names the actual default face");
        page.Faces.SelectedValue = "Segoe UI";
        Check(selectedFont.Text == "Segoe UI" && settings.DesktopLyrics.FontFamily == "Segoe UI" &&
              new[] { desktop.Lyrics, window.DesktopPreview }.All(v =>
                  Get(v, "_font") is Typeface tf && tf.FontFamily.Source.StartsWith("Segoe UI,") && tf.Weight == FontWeights.SemiBold),
              "custom desktop fonts retain their selected family and previous weight in both views");
        page.Faces.SelectedValue = "Microsoft YaHei";
        Check(new[] { desktop.Lyrics, window.DesktopPreview }.All(v =>
                  Get(v, "_font") is Typeface tf && tf.FontFamily.Source == "Microsoft YaHei" && tf.Weight == FontWeights.Bold),
              "switching back to YaHei restores bold in the desktop and preview");
        Check(window.SettingsBackBtn.Visibility == Visibility.Visible && window.SettingsTitleText.Text == "桌面歌词" &&
              window.DesktopSettingsPage.IsVisible == window.SettingsOverlay.IsVisible &&
              window.PreferencesScroll.Visibility == Visibility.Collapsed, "preferences navigate to desktop settings");
        var previous = settings.ShowLyricsTranslation;
        page.ShadowSetting.IsChecked = true;
        page.ShadowSetting.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        page.ShadowInk.Text = "#A1B2C3";
        page.ShadowAlpha.Value = 42;
        Check(new[] { desktop.Lyrics, window.DesktopPreview }.All(view =>
            view.Effect is System.Windows.Media.Effects.DropShadowEffect { Color: var c, Opacity: .42 } && c == Color.FromRgb(161, 178, 195)),
            "shadow color and opacity update in the preview and desktop window simultaneously");
        page.ShadowInk.Text = "invalid";
        Check(settings.DesktopLyrics.ShadowColor == "#A1B2C3", "invalid hex input cannot erase a valid shadow color");
        page.Flush();
        Check(AppSettingsService.Load().DesktopLyrics is { ShadowColor:"#A1B2C3", ShadowOpacity:.42 },
            "shadow preferences survive restarting");
        page.ShadowSetting.IsChecked = false;
        page.ShadowSetting.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(desktop.Lyrics.Effect == null && window.DesktopPreview.Effect == null, "turning shadow off removes both effects");
        page.ShowTranslation.IsChecked = !previous;
        page.ShowTranslation.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(settings.ShowLyricsTranslation == previous && settings.DesktopLyrics.Translation == !previous,
            "desktop translation has no effect on the playback page");
        page.Pin.IsChecked = false;
        page.Pin.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        desktop.EnsureTopmostNoActivate();
        Check(!desktop.Topmost, "restoring playback does not override the unpinned setting");
        ((Button)page.Mode.Children[1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        page.SizeSetting.Value = 30;
        Check(settings.DesktopLyricsStyle == "Vertical" && settings.DesktopLyricsImmersiveFontSize == 30 &&
              window.DesktopPreview.Height > 108, "live preview and desktop use the vertical style");
        Call(window, "SettingsBack_Click", window.SettingsBackBtn, new RoutedEventArgs());
        Check(window.DesktopSettingsPage.Visibility == Visibility.Collapsed &&
              window.PreferencesScroll.Visibility == Visibility.Visible, "back restores preferences");
        Call(window, "OpenDesktopSettings", false);
        Check(window.SettingsBackBtn.Visibility == Visibility.Collapsed, "toolbar settings open directly without unrelated navigation");
        Call(window, "LeaveDesktopSettings");
    }
}
