using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

internal static partial class Program
{
    // Opt-in, real production XAML + live source data; no writes to the user's library/settings.
    private static void RenderHomePreviews(string output)
    {
        Directory.CreateDirectory(output);
        string scratch = Directory.CreateTempSubdirectory("DDMusic-HomeRender-").FullName;
        using var fixture = new WindowFixture();
        using var images = new ImageCacheService(Path.Combine(scratch, "covers"));
        using var bili = new BilibiliApiClient();
        var registry = new ScriptRegistry(Path.Combine(scratch, "plugins"), ScriptHost.ExecuteAsync);
        // Chart browsing only needs a platform declaration, never a playback script.
        registry.Plugins.Add(new ScriptPlugin("preview", "榜单预览", "1", [], [], Lx: true, LxSources: ["kw"]));
        var window = fixture.Window;
        Set(window, "_scripts", registry);
        Set(window, "_bilibili", bili);
        Set(window, "_imageCache", images);
        var playlists = new ObservableCollection<PlaylistItem> { new() { Id = 1, Name = "我喜欢", TrackCount = 0 } };
        Set(window, "_createdPlaylists", playlists);
        fixture.Control<ListBox>("UserPlaylistsList").ItemsSource = playlists;
        fixture.Control<TextBlock>("CreatedCountText").Text = "1";
        Set(window, "_artistAlbums", new ObservableCollection<AlbumItem>());
        Set(window, "_artistTopSongs9", new ObservableCollection<TrackItem>());
        Set(window, "_playbackRevisions", new PlaybackRevisions());
        Set(window, "_lastCoverPalette", new AmbientPalette());
        Set(window, "_recentTracks", new List<TrackItem>());
        var settings = (AppSettings)Get(window, "_settings")!;
        settings.BrowseProvider = registry.FindCatalogue("kw")!.Id;
        Call(window, "ApplyPaletteToVisuals", new AmbientPalette());
        Call(window, "LoadDiscoverAsync");
        var home = fixture.Control<HomeView>("HomeContent");
        var root = (FrameworkElement)window.Content;
        LayoutPreview(root, 1160, 800);
        AwaitPreview(home.LoadDiscoveryAsync());
        WaitPreviewArtwork(home);
        Check(home.DiscoveryItems.Items.Count > 0, "live catalogue returned home tracks");
        PrintHomeSongs(home, "酷我热歌榜");
        Check(home.DiscoveryItems.Items.Cast<HomeView.HomeTrack>().All(t => t.Artwork != null), "all visible chart covers decode through the production HD image loader");

        RenderPreview(root, output, "home-discover.png", 1160, 1000);
        RenderPreview(root, output, "home-default-window.png", 1160, 740);

        RenderPreview(root, output, "home-compact.png", 920, 640);

        settings.BrowseProvider = bili.Id;
        Set(window, "_recentTracks", new List<TrackItem>());
        Call(window, "ApplyPaletteToVisuals", new AmbientPalette());
        Call(window, "LoadDiscoverAsync");
        LayoutPreview(root, 1160, 800);
        AwaitPreview(home.LoadDiscoveryAsync());
        WaitPreviewArtwork(home);
        Check(home.DiscoveryItems.Items.Count > 0, "live Bilibili returned home tracks");
        PrintHomeSongs(home, "B站音乐热榜");
        RenderPreview(root, output, "home-discover-bilibili.png", 1160, 740);
        AsyncImage.CacheService = null;
        Console.WriteLine($"Saved production WPF renders: {output}");
    }

    private static void PrintHomeSongs(HomeView home, string label) =>
        Console.WriteLine(label + ": " + string.Join(" / ", home.DiscoveryItems.Items.Cast<HomeView.HomeTrack>().Select(t => t.Track.Name)));

    private static void LayoutPreview(FrameworkElement root, double width, double height)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }

    private static void WaitPreviewArtwork(HomeView home)
    {
        var limit = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < limit && home.DiscoveryItems.Items.Cast<HomeView.HomeTrack>().Any(t => t.Artwork == null)) PumpPreview();
    }

    private static void RenderPreview(FrameworkElement root, string output, string name, int width, int height)
    {
        LayoutPreview(root, width, height);
        var until = DateTime.UtcNow.AddMilliseconds(650);
        while (DateTime.UtcNow < until) PumpPreview();
        LayoutPreview(root, width, height);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(output, name));
        encoder.Save(file);
    }

    private static void AwaitPreview(Task task)
    {
        var limit = DateTime.UtcNow.AddSeconds(60);
        while (!task.IsCompleted && DateTime.UtcNow < limit) PumpPreview();
        if (!task.IsCompleted) throw new TimeoutException("Live home preview timed out");
        task.GetAwaiter().GetResult();
    }

    private static void PumpPreview()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
        Thread.Sleep(10);
    }
}
