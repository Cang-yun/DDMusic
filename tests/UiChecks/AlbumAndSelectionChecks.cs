using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using System.Windows.Media;
using System.Windows.Input;

internal static partial class Program
{
    private static void CheckAlbumAndSelection(WindowFixture fixture)
    {
        var window = fixture.Window;
        Set(window, "_createdPlaylists", new ObservableCollection<PlaylistItem>());
        Set(window, "_artistAlbums", new ObservableCollection<AlbumItem>());
        Set(window, "_artistTopSongs9", new ObservableCollection<TrackItem>());
        var list = fixture.Control<ListBox>("TracksListBox");
        TrackItem Song(int i) => new() { ProviderId = "test", ItemId = i.ToString(), Name = "song" + i, Id = i };
        var requested = new List<int>();
        var secondBatch = new TaskCompletionSource<TrackPage>();
        var stale = new TaskCompletionSource<TrackPage>();
        Task<TrackPage> Page(int page, CancellationToken token)
        {
            requested.Add(page);
            return page switch
            {
                1 => Task.FromResult(new TrackPage(Enumerable.Range(1, 30).Select(Song).ToList(), true)),
                2 => secondBatch.Task,
                3 when requested.Count == 3 => Task.FromException<TrackPage>(new InvalidOperationException("test error")),
                3 => Task.FromResult(new TrackPage([Song(32), Song(33)], false)),
                _ => throw new InvalidOperationException("unexpected page")
            };
        }
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Layout() => LayoutPreview((FrameworkElement)window.Content, 920, 600);
        static T? FirstChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) return match;
                if (FirstChild<T>(child) is T nested) return nested;
            }
            return null;
        }
        void CheckText(string name, int count)
        {
            var buttons = fixture.Control<StackPanel>(name).Children.OfType<Button>()
                .Where(b => b.Visibility == Visibility.Visible).ToArray();
            var labels = buttons.Select(b => FirstChild<TextBlock>(b)).ToArray();
            Check(labels.Length == count && labels.All(t => t is { FontSize: 13 } && t.FontWeight == FontWeights.SemiBold)
                && buttons.Select(b => b.ActualHeight).Distinct().Count() == 1,
                name + " matching action fonts and heights: " + string.Join(" | ", labels.Select(t => $"{t?.Text} {t?.FontSize} {t?.FontWeight}")));
        }
        Call(window, "OpenSourcePageAsync", "search_fixture", "测试", (Func<int, CancellationToken, Task<TrackPage>>)Page, "测试曲库");
        Layout();
        CheckText("StandardActions", 3);
        var back = fixture.Control<Button>("DetailBackButton");
        var badge = fixture.Control<TextBlock>("ViewCategoryBadgeText");
        var title = fixture.Control<TextBlock>("ViewTitleText");
        var subtitle = fixture.Control<TextBlock>("ViewSubtitleText");
        var header = fixture.Control<Grid>("TrackHeaderPanel");
        (double, double) Position() => (title.TranslatePoint(new Point(), header).Y, subtitle.TranslatePoint(new Point(), header).Y);
        var hiddenPosition = Position();
        Check(badge.Visibility == Visibility.Hidden && back.Visibility == Visibility.Collapsed, "search omits caption and back button");
        badge.Visibility = Visibility.Visible;
        Layout();
        Check(Position() == hiddenPosition, "keyword and source stay at their original vertical positions");
        badge.Visibility = Visibility.Hidden;
        var scroll = FirstChild<ScrollViewer>(list)!;
        Check(scroll.ScrollableHeight > 0 && requested.SequenceEqual([1]), "initial layout does not prefetch more tracks");
        Click(fixture.Control<Button>("BatchModeButton"));
        list.SelectedItems.Add(list.Items[1]);
        list.SelectedItems.Add(list.Items[0]);
        Layout();
        CheckText("BatchActions", 4);
        var source = list.ItemsSource;
        void Scroll(double position)
        {
            scroll.ScrollToVerticalOffset(position);
            Layout();
        }
        Scroll(scroll.ScrollableHeight / 2);
        Check(requested.Count == 1, "the middle of the list does not trigger a request");
        Scroll(scroll.ScrollableHeight);
        Scroll(0);
        Scroll(scroll.ScrollableHeight);
        Check(requested.SequenceEqual([1, 2]), "only one request is active after multiple end scrolls");
        double beforeAppend = scroll.VerticalOffset;
        secondBatch.SetResult(new TrackPage([Song(30), Song(31), Song(32)], true));
        PumpUntil(() => list.Items.Count == 32);
        Layout();
        Check(ReferenceEquals(source, list.ItemsSource) && Math.Abs(scroll.VerticalOffset - beforeAppend) < 1 &&
            ((TrackItem)list.Items[31]).Index == 32 && requested.Count == 2,
            $"append preserves scroll {beforeAppend} → {scroll.VerticalOffset} / {scroll.ScrollableHeight}, requests {string.Join(',', requested)}, same {ReferenceEquals(source, list.ItemsSource)}, last {((TrackItem)list.Items[31]).Index}");
        list.SelectedItems.Add(list.Items[31]);
        var selected = (List<TrackItem>)window.GetType().GetMethod("PickedTracks", InstanceMembers)!.Invoke(window, null)!;
        Check(list.SelectedItems.Count == 3 && selected.Select(t => t.Id).SequenceEqual([1L,2L,32L]),
            "selection survives automatic loading in track order");
        Scroll(scroll.ScrollableHeight);
        Check(list.Items.Count == 32 && requested.SequenceEqual([1, 2, 3]), "failed request preserves the current results");
        void WheelDown()
        {
            list.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                { RoutedEvent = Mouse.PreviewMouseWheelEvent, Handled = true });
            Layout();
        }
        WheelDown();
        Scroll(scroll.ScrollableHeight);
        WheelDown();
        Check(list.Items.Count == 33 && requested.SequenceEqual([1, 2, 3, 3]), "retry repeats failed batch, stops at the end");
        Click(fixture.Control<Button>("SelectAllTracksButton"));
        Check(list.SelectedItems.Count == 33, "select all includes appended songs");
        fixture.Control<TextBox>("PlaylistFilterBox").Text = "song";
        Call(window, "ApplyPlaylistFilter", "song");
        Layout();
        Scroll(460);
        double savedOffset = scroll.VerticalOffset;
        var collection = new BilibiliCollection("season_17", "测试合集", "UP主", "", [Song(99)]);
        Call(window, "DisplayCollection", collection);
        Layout();
        Check(badge.Visibility == Visibility.Visible && badge.Text == "合集" && title.Text == "测试合集" &&
              back.Visibility == Visibility.Visible && fixture.Control<Button>("AddAlbumButton").Visibility == Visibility.Visible &&
              fixture.Control<TextBlock>("TrackListHeaderAlbum").Visibility == Visibility.Collapsed,
              "collection detail displays category, action and back button");
        var host = fixture.Control<Grid>("MainViewportLayer");
        Check(back.TranslatePoint(new Point(16, 16), host) == new Point(272, 28), "detail back aligns with the window controls next to the sidebar");
        Call(window, "DisplayCollection", new BilibiliCollection("parts_BV1GJ411x7h7", "单集", "UP主", "", [Song(100)]));
        Layout();
        Click(back);
        Layout();
        Check(title.Text == "测试合集" && badge.Text == "合集" && back.Visibility == Visibility.Visible,
            "video parts return to the parent collection");
        Click(back);
        Layout();
        Check(title.Text == "测试" && list.Items.Count == 33 && back.Visibility == Visibility.Collapsed &&
            badge.Visibility == Visibility.Hidden && requested.Count == 4 && list.SelectedItems.Count == 33 &&
            fixture.Control<TextBox>("PlaylistFilterBox").Text == "song" && Math.Abs(scroll.VerticalOffset - savedOffset) < 1,
            $"return preserves loaded rows, selection, filter and scroll without re-query ({scroll.VerticalOffset} of {savedOffset})");
        Func<int, CancellationToken, Task<TrackPage>> load = (page, _) => page == 1
            ? Task.FromResult(new TrackPage(Enumerable.Range(1, 30).Select(Song).ToList(), true)) : stale.Task;
        Call(window, "OpenSourcePageAsync", "search_other", "换搜索", load, "曲库");
        Layout();
        Check(list.SelectedItems.Count == 0 && list.SelectionMode == SelectionMode.Extended, "new search clears selection");
        Scroll(scroll.ScrollableHeight);
        Check((bool)Get(window, "_loadingPage")!, "replacement search can load its next batch");
        Call(window, "ResetSourcePage");
        stale.SetResult(new TrackPage([Song(100)], false));
        Check(list.Items.Count == 30, "late response cannot append after view change");
        Func<int, CancellationToken, Task<TrackPage>> shortPage = (page, _) =>
            Task.FromResult(new TrackPage([Song(page), Song(10 + page)], page < 2));
        Call(window, "OpenSourcePageAsync", "search_short", "短结果", shortPage, "曲库");
        Layout();
        fixture.Control<TextBox>("PlaylistFilterBox").Text = "song1";
        Call(window, "ApplyPlaylistFilter", "song1");
        Layout();
        WheelDown();
        Check(list.Items.Count == 3 && ((TrackItem)list.Items[2]).Id == 12 &&
            ((List<TrackItem>)Get(window, "_allTracksInView")!).Count == 4,
            "short filtered lists can request more by wheel without clearing the filter");
        Call(window, "ResetSourcePage");
        fixture.SetRows(Enumerable.Range(1, 61).Select(Song));
        fixture.Control<TextBox>("PlaylistFilterBox").Text = "song";
        Call(window, "ApplyPlaylistFilter", "song");
        Check(list.Items.Count == 61 && ((TrackItem)list.Items[60]).Index == 61,
            "in-list matching keeps every local result in one list");
        var songs = new List<TrackItem> { Song(11), Song(12) };
        foreach (var t in songs) { t.Album = "专辑测试"; t.Artists = "歌手"; }
        Set(window, "_recentTracks", new List<TrackItem>());
        Set(window, "_checkedSongs", new Dictionary<long, DateTime>());
        using var library = new LocalLibrary(":memory:");
        Set(window, "_library", library);
        var registry = new ScriptRegistry(System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString()));
        Set(window, "_scripts", registry);
        try
        {
            registry.Plugins.Add(new("test-lx", "音源", "1", ["musicUrl"], [], Lx: true, LxSources: ["tx","kg"])
                { DisabledLxPlatforms = ["tx"] });
            Call(window, "OpenSourcePageAsync", "search_album", "原搜索词", shortPage, "来自 酷我");
            Call(window, "DisplayAlbum", new AlbumResult(new AlbumChoice("mid", "专辑测试", "歌手"), songs));
            Check(badge.Text == "专辑" && badge.Visibility == Visibility.Visible && back.Visibility == Visibility.Visible,
                "album caption is kept and a back button is provided");
            Check(fixture.Control<Button>("AddAlbumButton").Visibility == Visibility.Visible &&
                fixture.Control<TextBlock>("ViewTitleText").Text == "专辑测试" &&
                list.Items.Cast<TrackItem>().All(t => t.ProviderId == SongIdentity.Pending),
                "album action available without enabling QQ playback");
            var cover = fixture.Control<Border>("HeroCoverBorder");
            cover.Visibility = Visibility.Visible;
            void CheckWidth()
            {
                LayoutPreview((FrameworkElement)window.Content, 920, 600);
                var width = fixture.Control<Border>("PlaylistFilterBorder").ActualWidth;
                Check(width >= 68, $"filter retains space at minimum width ({width})");
            }
            CheckWidth();
            Click(fixture.Control<Button>("BatchModeButton"));
            Click(fixture.Control<Button>("SelectAllTracksButton"));
            CheckWidth();
            var before = (TrackItem)list.Items[0];
            library.Add(LocalLibrary.FavoritesId, before);
            var matched = Song(31);
            fixture.Select(matched, [matched]);
            Call(window, "ApplyRepair", before, matched, true);
            Check(matched.IsPlaying && matched.IsLiked && list.SelectedItems.Count == 2 &&
                library.Contains(LocalLibrary.FavoritesId, matched),
                "album resolution updates selection, playing state and likes together");
            Click(back);
            Layout();
            Check(title.Text == "原搜索词" && subtitle.Text == "来自 酷我" && list.Items.Count == 2 && back.Visibility == Visibility.Collapsed,
                "album back restores the original search and source");
            WheelDown();
            Check(list.Items.Count == 4, "the restored search still loads its next batch");
            registry.Plugins[0] = registry.Plugins[0] with { DisabledLxPlatforms = [] };
            ((AppSettings)Get(window, "_settings")!).BrowseProvider = registry.AlbumCatalogue.Id;
            Call(window, "DisplayAlbum", new AlbumResult(new AlbumChoice("mid", "专辑测试", "歌手"), songs));
            Check(ReferenceEquals(list.Items[0], songs[0]), "an enabled QQ resolver can use exact album track ids");
        }
        finally { Set(window, "_scripts", null); Set(window, "_library", null); }
    }
}
