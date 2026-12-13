using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

internal static partial class Program
{
    private static void CheckPanelGlass(WindowFixture fixture)
    {
        var window = fixture.Window;
        var settings = (AppSettings)Get(window, "_settings")!;
        var dialog = new PlayerDialog("退出 B 站账号", 406);
        var panels = new[]
        {
            fixture.Control<PanelGlass>("SettingsGlassClipHost"), fixture.Control<PanelGlass>("LoginGlass"),
            fixture.Control<PanelGlass>("ActionMenuGlass"), fixture.Control<PanelGlass>("AddToPlaylistGlass"),
            fixture.Control<PanelGlass>("SearchSuggestGlass"), dialog.DialogGlass
        };
        LayoutPreview(window.RootGrid, 1160, 740);
        LayoutPreview((FrameworkElement)dialog.Content, dialog.Width, 230);
        foreach (var panel in panels) panel.Connect(window);
        Check(dialog.DialogGlass.Clip is RectangleGeometry clip && clip.Rect.Size == dialog.DialogGlass.RenderSize &&
              dialog.DialogGlass.PreviousBrush.Viewbox.Width is > 0.3 and < 0.4,
            "the standalone dialog clips its glass and samples a panel-sized area of the window");
        Check(panels.All(p => !p.IsHitTestVisible && p.PreviousBrush.ImageSource == null &&
              p.Tint.Background == window.FindResource("SettingsTintOff")), "no image before the first snapshot");

        Set(window, "_lastCoverPalette", new AmbientPalette());
        foreach (var (mode, color) in new[] { ("Standard", Colors.MidnightBlue), ("High", Colors.White), ("High", Colors.Gold) })
        {
            settings.GlassIntensity = mode;
            var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null,
                new byte[] { color.B, color.G, color.R, 255 }, 4);
            image.Freeze();
            Set(window, "_lastCoverSourceForGlass", image);
            Call(window, "ApplyGlassMaterialStyling");
            var old = Get(window, "_currentGlassSnapshots");
            Call(window, "RefreshLiquidGlassSnapshotsAsync", CancellationToken.None);
            PumpUntil(() => Get(window, "_currentGlassSnapshots") != old);
            var snapshot = (LiquidGlassSnapshots)Get(window, "_currentGlassSnapshots")!;
            Check(panels.All(p => p.PreviousBrush.ImageSource == snapshot.Panel &&
                  p.Tint.Background == window.FindResource("SettingsTint" + mode)),
                "settings, login, dialogs and menus share the actual panel bitmap and tint for " + color);
            var surface = new RenderTargetBitmap(100, 100, 96, 96, PixelFormats.Pbgra32);
            surface.Render(dialog.DialogGlass);
            var pixel = new byte[4];
            surface.CopyPixels(new Int32Rect(50, 50, 1, 1), pixel, 4, 0);
            Check(pixel[3] == 255 && pixel.Take(3).Average(x => (double)x) < 72,
                "panel tint keeps a readable background for " + color);
        }
        dialog.DialogGlass.Disconnect();
        Check(dialog.DialogGlass.PreviousBrush.ImageSource == null && panels[0].PreviousBrush.ImageSource != null,
            "closing a dialog releases only its own references");
        settings.GlassIntensity = "Off";
        Call(window, "ApplyGlassMaterialStyling");
        Check(panels.All(p => p.Tint.Background == window.FindResource("SettingsTintOff") &&
              p.PreviousBrush.ImageSource == null && p.CurrentBrush.ImageSource == null),
            "off mode immediately removes both images and restores the neutral settings background");
        settings.GlassIntensity = "Standard";
        Call(window, "ApplyGlassMaterialStyling");
        Check(panels[0].PreviousBrush.ImageSource != null && dialog.DialogGlass.PreviousBrush.ImageSource == null,
            "closed dialogs stay detached across intensity changes");
        Call(window, "ReleaseLiquidGlassSnapshots");
        Check(panels.All(p => p.PreviousBrush.ImageSource == null && p.CurrentBrush.ImageSource == null),
            "sleep clears both glass layers");
        foreach (var panel in panels) panel.Disconnect();
        Console.WriteLine("PASS glass: dialogs, settings, login and popups reuse snapshots, tint and release on sleep");
    }
}
