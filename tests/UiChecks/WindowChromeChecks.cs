using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static partial class Program
{
    private sealed class PressProbe : Button
    {
        internal void Press() => IsPressed = true;
    }

    private static void CheckAccountAndPreferences(WindowFixture fixture)
    {
        var window = fixture.Window;
        var row = fixture.Control<Grid>("SidebarUserCard");
        var avatar = fixture.Control<Border>("AvatarBorder");
        var name = fixture.Control<TextBlock>("UserNameText");
        var login = fixture.Control<Button>("SettingsBiliLoginBtn");
        Set(Get(window, "_bilibili")!, "_session", "");
        var longName = new string('歌', 60);
        foreach (var (profile, expectedName) in new[]
        {
            (new UserProfile(), "登录"),
            (new UserProfile { UserId = 1, Nickname = "听众" }, "听众"),
            (new UserProfile { UserId = 2, Nickname = longName }, longName),
            (new UserProfile { UserId = 3 }, "已登录"),
            (new UserProfile(), "登录")
        })
        {
            Set(window, "_biliProfile", profile);
            Call(window, "UpdateBilibiliAccount");
            LayoutPreview(window.RootGrid, 1160, 740);
            Check(name.Text == expectedName &&
                  login.Content.Equals(profile.IsLoggedIn ? "退出登录" : "扫码登录"),
                "account shows the nickname or sign-in label with the corresponding settings action");
            Check(avatar.TranslatePoint(new Point(avatar.ActualWidth / 2, 0), row).X == 26 &&
                  name.TranslatePoint(new Point(), row).X == 54, "account retains its original sidebar insets");
            double Center(FrameworkElement item) => item.TranslatePoint(new Point(0, item.ActualHeight / 2), row).Y;
            if (!profile.IsLoggedIn)
                Check(Math.Abs(Center(name) - Center(window.AvatarPlaceholder)) < 0.5,
                    "the login text and account icon share the row center");
            Check(name.ActualHeight > 0 && name.ActualHeight <= avatar.ActualHeight &&
                  Math.Abs(Center(name) - Center(avatar)) <= 0.5 && name.TextTrimming == TextTrimming.CharacterEllipsis,
                "account label stays on one line centered with the avatar");
        }

        static IEnumerable<TextBlock> Labels(DependencyObject node)
        {
            if (node is TextBlock label) yield return label;
            foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                foreach (var text in Labels(child)) yield return text;
        }
        Check(Labels(row).Count() == 1, "the account row contains no secondary line");
        var labels = Labels(fixture.Control<ScrollViewer>("PreferencesScroll")).ToArray();
        Check(labels.Any(t => t.Text == "外观与效果") && labels.Any(t => t.Text == "账号与音源管理") &&
              labels.All(t => t.FontSize >= 12 && !t.Text.Contains("GitHub")),
            "preferences retain section headings without small captions");
        Check(labels.TakeLast(3).Select(t => t.Text).SequenceEqual(new[] { "关于", CloudLitePlayer.AppInfo.VersionLabel, "启动时自动检查更新" }) &&
              fixture.Control<Button>("CheckUpdateButton").Content as string == "检查更新" &&
              fixture.Control<CheckBox>("AutoUpdateToggle").Style == window.FindResource("MinimalToggleSwitchStyle"),
            "About ends preferences with the assembly version, check button and startup switch");

        foreach (var action in new[] { UpdateChoice.Ignore, UpdateChoice.Later })
        {
            var release = new UpdateRelease(new Version(2, 0, 0), new string('歌', 5000), 64000000, "");
            var choice = UpdateChoice.Later;
            var prompt = window.CreateUpdateDialog(release, selected => choice = selected);
            LayoutPreview((FrameworkElement)prompt.Content, prompt.Width, 420);
            var body = (StackPanel)prompt.BodyHost.Content;
            var actions = (Grid)body.Children[^1];
            var buttons = actions.Children.OfType<StackPanel>().SelectMany(p => p.Children.OfType<Button>()).ToArray();
            double X(Button b) => b.TranslatePoint(new Point(), actions).X;
            Check(prompt.Title.Contains("v2.0.0") && body.Children[0] is ScrollViewer { ActualHeight: > 0 and <= 210 } &&
                  buttons.Select(b => b.Content).SequenceEqual(new[] { "忽略本次更新", "稍后", "立即" }) &&
                  X(buttons[0]) + buttons[0].ActualWidth < X(buttons[1]) &&
                  X(buttons[1]) + buttons[1].ActualWidth < X(buttons[2]),
                "update dialog bounds long release notes and separates the three choices");
            buttons[action == UpdateChoice.Ignore ? 0 : 1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(choice == action, $"update dialog preserves {action} without starting a download");
        }
    }

    private static void CheckWindowChrome(WindowFixture fixture)
    {
        var window = fixture.Window;
        var root = (FrameworkElement)window.Content;
        var settings = (AppSettings)Get(window, "_settings")!;
        foreach (var intensity in new[] { "Standard", "High", "Off" })
        {
            settings.GlassIntensity = intensity;
            Call(window, "ApplyGlassMaterialStyling");
            var bar = fixture.Control<Border>("TopPlayerBarBorder");
            var clip = fixture.Control<RectangleGeometry>("PlayerBarGlassClip");
            Check(bar.CornerRadius == new CornerRadius(6) && bar.BorderThickness == new Thickness() &&
                  clip.RadiusX == 6 && clip.RadiusY == 6 &&
                  fixture.Control<Border>("PlayerBarGlassTint").Background == window.FindResource("PlayerTint" + intensity),
                "transport stays rectangular with the correct glass tint in " + intensity);
            foreach (bool compact in new[] { true, false })
            {
                Call(window, "SetSidebarCollapsed", compact, false);
                int height = compact ? 640 : 740;
                LayoutPreview(root, compact ? 920 : 1160, height);
                var panel = fixture.Control<Grid>(compact ? "CollapsedRailContainer" : "SidebarContainer");
                Check(panel.TranslatePoint(new Point(), root) == new Point() && panel.ActualHeight == height &&
                      panel.ActualWidth == (compact ? 64 : 248) && panel.Margin == new Thickness(),
                    "the active navigation surface meets the three window edges at its original width");
                Check(panel.Background is SolidColorBrush { Color: { R: 0, G: 0, B: 0, A: > 0 and < 30 } } &&
                      panel.Effect == null && panel.Children.Count == 2 && panel.Children[0] is Border { Width: 1 },
                    "navigation uses a light scrim and one separator at every glass intensity");
            }
        }
        static bool Transparent(Brush? brush) => brush is null or SolidColorBrush { Color.A: 0 };
        foreach (string name in new[] { "MainWindowControls", "PlaybackWindowControls" })
        {
            var group = fixture.Control<StackPanel>(name);
            Check(Transparent(group.Background) && group.Effect == null &&
                  group.Children.Cast<Button>().All(b => Transparent(b.Background) && b.Height >= 30 &&
                      b.Width >= 30 && WindowChrome.GetIsHitTestVisibleInChrome(b) && b.FocusVisualStyle != null),
                "window icons remain independently clickable and focusable without a backplate");
        }
        foreach (string name in new[] { "LocalPlaylistActionsBtn", "SettingsBackBtn", "BigAddToPlaylistBtn",
                 "DesktopLyricsToggleBtn", "LyricsActionsBtn", "LyricsTranslationBtn", "SidebarCollapseBtn", "QueueBtn" })
        {
            var control = fixture.Control<Button>(name);
            control.ApplyTemplate();
            Check(Transparent(control.Background) && control.BorderThickness == new Thickness() &&
                  control.Template.FindName("HitArea", control) is Border { CornerRadius.TopLeft: 3 },
                name + " has a transparent three-pixel-radius hit area");
        }
        foreach (var key in new[] { "GhostIconButtonStyle", "CloseIconButtonStyle" })
        {
            var control = new PressProbe { Style = (Style)window.FindResource(key) };
            var hover = control.Style.Triggers.OfType<Trigger>().Single(t => t.Property == UIElement.IsMouseOverProperty);
            Check(hover.Setters.OfType<Setter>().Any(s => s.Property == Control.BackgroundProperty &&
                  s.Value == window.FindResource(key == "CloseIconButtonStyle" ? "CloseHover" : "IconHover")),
                "hover distinguishes normal actions from the close warning");
            control.Press();
            Check(control.Background == window.FindResource(key == "CloseIconButtonStyle" ? "ClosePressed" : "IconPressed"),
                "pressed feedback resolves through the shared template");
        }
        Check(!Transparent(fixture.Control<Button>("BigQualityBadge").Background) &&
              !Transparent(fixture.Control<Button>("PlayAllBtn").Background), "preserve quality badge and primary play action");
        var chrome = WindowChrome.GetWindowChrome(window);
        Check(chrome.GlassFrameThickness == new Thickness() && chrome.CornerRadius == new CornerRadius(0) &&
              chrome.ResizeBorderThickness == new Thickness(6) &&
              fixture.Control<Border>("SettingsCardBorder").CornerRadius == new CornerRadius(6) &&
              fixture.Control<Border>("QueuePanel").CornerRadius == new CornerRadius(6),
            "square main window preserves resize grips and rounded overlays");
        Check(fixture.Control<Border>("SearchBarBorder").CornerRadius == new CornerRadius(3) &&
              fixture.Control<Border>("PlaylistFilterBorder").CornerRadius == new CornerRadius(3) &&
              fixture.Control<Border>("HeroCoverBorder").Clip is RectangleGeometry { RadiusX: 2, RadiusY: 2 } &&
              fixture.Control<Border>("MiniProgressFill") is { Height: 2, CornerRadius.TopLeft: 0 },
            "inputs, artwork and playback progress use their own geometry");
        CheckBrightArtwork();
        Console.WriteLine("PASS desktop geometry, edge-aligned navigation, glass modes, saturated covers and icon states");
    }

    private static void CheckBrightArtwork()
    {
        foreach (var color in new[] { Colors.Red, Colors.Lime, Colors.Blue, Colors.Yellow })
        {
            var pixels = new byte[] { color.B, color.G, color.R, 255 };
            var cover = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 4);
            var palette = new AmbientPalette { Primary = color, Secondary = color, Accent = color };
            var surface = LiquidGlassService.GenerateSnapshots(cover, palette, "High")!.Surface;
            surface.CopyPixels(new Int32Rect(surface.PixelWidth / 2, surface.PixelHeight / 2, 1, 1), pixels, 4, 0);
            double energy = 0.2126 * pixels[2] * pixels[2] + 0.7152 * pixels[1] * pixels[1] + 0.0722 * pixels[0] * pixels[0];
            Check(Math.Sqrt(energy) <= 81 && pixels.Take(3).Max() - pixels.Take(3).Min() > 32,
                "bright album backdrop retains color without overwhelming the text for " + color);
        }
    }
}
