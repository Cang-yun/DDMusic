using System.IO;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

internal static partial class Program
{
    private static void CheckHomeSourceNavigation(WindowFixture fixture)
    {
        var directory = Directory.CreateTempSubdirectory("DDMusic-HomeSourceChecks-");
        var registry = new ScriptRegistry(directory.FullName, ScriptHost.ExecuteAsync);
        var window = fixture.Window;
        Set(window, "_scripts", registry);
        Set(window, "_bilibili", RuntimeHelpers.GetUninitializedObject(typeof(BilibiliApiClient)));
        Set(window, "_createdPlaylists", new ObservableCollection<PlaylistItem>());
        Set(window, "_artistAlbums", new ObservableCollection<AlbumItem>());
        Set(window, "_artistTopSongs9", new ObservableCollection<TrackItem>());
        Set(window, "_playbackRevisions", new PlaybackRevisions());
        try
        {
            foreach (string id in new[] { "first", "second" })
            {
                string file = Path.Combine(directory.FullName, id + ".js");
                File.WriteAllText(file, $$"""
                    module.exports = { id:'home-{{id}}', name:'{{id}}', apiVersion:1,
                      search(q) { return { tracks:[{ id:'one', title:'{{id}}:' + q }] }; },
                      getCharts() { return [{ id:'hot', name:'热歌榜' },{ id:'new', name:'新歌榜' }]; },
                      getChart(id) { return { tracks:[{ id:'one', title:'{{id}}:chart:' + id }] }; },
                      getMediaSource() { return 'https://example.org/song.mp3'; }
                    };
                    """);
                var import = registry.ImportAsync(file, CancellationToken.None);
                PumpUntil(() => import.IsCompleted);
                import.GetAwaiter().GetResult();
            }
            var settings = (AppSettings)Get(window, "_settings")!;
            settings.BrowseProvider = "home-first";
            Call(window, "InitializeHome");
            Call(window, "LoadDiscoverAsync");
            var home = fixture.Control<HomeView>("HomeContent");
            var initial = home.LoadDiscoveryAsync();
            PumpUntil(() => initial.IsCompleted);
            initial.GetAwaiter().GetResult();
            home.TopicPanel.Children.OfType<Button>().Single(button => Equals(button.Tag, "new"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => home.DiscoveryItems.Items.Count > 0);
            fixture.Control<TextBox>("SearchBox").Text = "旧搜索词";

            // Exercise the same navigation used after the sidebar saves a new source, without writing user settings.
            registry.SetEnabled(registry.Plugins.Single(p => p.Id == "home-second"), true);
            settings.BrowseProvider = "home-second";
            var switched = (Task)window.GetType().GetMethod("RefreshSelectedSourceAsync", InstanceMembers)!.Invoke(window, [true])!;
            PumpUntil(() => switched.IsCompleted);
            switched.GetAwaiter().GetResult();
            var load = home.LoadDiscoveryAsync();
            PumpUntil(() => load.IsCompleted);
            load.GetAwaiter().GetResult();
            Check((string)Get(window, "_activeViewKey")! == "discover" &&
                fixture.Control<TextBlock>("SearchSourceText").Text == "second" &&
                ((HomeView.HomeTrack)home.DiscoveryItems.Items[0]).Track.Name == "second:chart:hot",
                "sidebar source switching loads the new source board without searching stale input");
            Check(fixture.Control<TextBox>("SearchBox").Text == "旧搜索词", "home source switching preserves the user's search input");

            home.MoreButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => fixture.Control<ListBox>("TracksListBox").Items.Count > 0);
            Check((string)Get(window, "_activeViewKey")! == "chart_home-second_hot" &&
                ((TrackItem)fixture.Control<ListBox>("TracksListBox").Items[0]).Name == "second:chart:hot",
                "view all opens the actual ranked source page through MainWindow");

            Set(window, "_activeViewKey", "search_home-first_旧搜索词");
            var search = (Task)window.GetType().GetMethod("RefreshSelectedSourceAsync", InstanceMembers)!.Invoke(window, [true])!;
            PumpUntil(() => search.IsCompleted);
            search.GetAwaiter().GetResult();
            Check(((TrackItem)fixture.Control<ListBox>("TracksListBox").Items[0]).Name == "second:旧搜索词" &&
                fixture.Control<Grid>("DiscoverView").Visibility == Visibility.Collapsed,
                "switching sources on a search result still repeats that search");
        }
        finally
        {
            Call(window, "ResetSourcePage");
            Set(window, "_bilibili", null);
            Set(window, "_scripts", null);
            string path = Path.GetFullPath(directory.FullName);
            if (!path.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unexpected test directory");
            Directory.Delete(path, recursive: true);
        }
        Console.WriteLine("PASS sidebar source navigation: real discovery board loaded, stale search ignored on home, active searches repeated");
    }

    private static void CheckHome(WindowFixture fixture)
    {
        var home = fixture.Control<HomeView>("HomeContent");
        var first = Track(MusicSource.Script, 15, "上次听的歌");
        var other = Track(MusicSource.Bilibili, 15, "另一个平台的歌");
        var pending = new TaskCompletionSource<TrackPage>();
        var old = new HomeProvider("old", (_, _) => pending.Task);
        var rows = Enumerable.Range(1, 11).Select(i => Track(MusicSource.Script, i, "曲目 " + i)).ToList();
        var current = new HomeProvider("current", (_, _) => Task.FromResult(new TrackPage(rows, false)));
        home.Configure(old, "v1", null);
        var stale = home.LoadDiscoveryAsync();
        home.Configure(current, "v1", null);
        var loaded = home.LoadDiscoveryAsync();
        PumpUntil(() => loaded.IsCompleted);
        loaded.GetAwaiter().GetResult();
        pending.SetResult(new TrackPage([first], false));
        PumpUntil(() => stale.IsCompleted);
        stale.GetAwaiter().GetResult();
        Check(((HomeView.HomeTrack)home.DiscoveryItems.Items[0]).Track == rows[0], "late results from the old source cannot replace the current source");
        Check(home.DiscoveryMessagePanel.Visibility == Visibility.Collapsed, "successful discovery clears the loading state");
        var cached = home.LoadDiscoveryAsync();
        PumpUntil(() => cached.IsCompleted);
        Check(current.Calls == 1, "returning home reuses discovery results instead of repeating network requests");
        TrackItem? played = null;
        IReadOnlyList<TrackItem>? queue = null;
        home.PlayRequested += (track, tracks, _) => { played = track; queue = tracks; };
        Call(home, "Discovery_Click", new Button { Tag = rows[2] }, new RoutedEventArgs());
        Check(played == rows[2] && queue?.Count == rows.Count, "home passes the selected song and complete discovery queue to the existing player");
        MusicChart? selectedChart = null;
        IMusicProvider? selectedSource = null;
        home.ChartRequested += (source, chart) => { selectedChart = chart; selectedSource = source; };
        home.MoreButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(selectedChart == home.CurrentChart && ReferenceEquals(selectedSource, current), "view all routes the chart and source, never a keyword search");
        Check(current.SearchCalls == 0, "discovery never calls search");
        var clock = new HomeClock();
        home.Clock = clock;
        clock.Advance(TimeSpan.FromMinutes(11));
        var refresh = home.LoadDiscoveryAsync();
        PumpUntil(() => refresh.IsCompleted);
        Check(current.Calls == 2, "expired rankings are requested again instead of remaining frozen");
        home.Clock = TimeProvider.System;

        bool fail = true;
        var unstable = new HomeProvider("unstable", (_, _) => fail
            ? Task.FromException<TrackPage>(new InvalidOperationException("offline"))
            : Task.FromResult(new TrackPage([other], false)));
        home.Configure(unstable, "v1", null);
        var failed = home.LoadDiscoveryAsync();
        PumpUntil(() => failed.IsCompleted);
        Check(home.RetryButton.Visibility == Visibility.Visible && home.DiscoveryItems.Items.Count == 0,
            "network failure has a retry action and clears results from the former source");
        fail = false;
        var retried = home.LoadDiscoveryAsync(force: true);
        PumpUntil(() => retried.IsCompleted);
        Check(home.DiscoveryItems.Items.Count == 1 && home.DiscoveryMessagePanel.Visibility == Visibility.Collapsed,
            "retry recovers without reopening the page");

        var registry = new ScriptRegistry(Path.Combine(Path.GetTempPath(), "DDMusic-HomeChecks-" + Guid.NewGuid()));
        registry.Plugins.Add(new ScriptPlugin("links", "链接音源", "1", ["musicUrl"], [], Lx: true, LxSources: ["qs"]));
        home.Configure(registry.FindCatalogue("qs")!, "v1", null);
        var linksOnly = home.LoadDiscoveryAsync();
        PumpUntil(() => linksOnly.IsCompleted);
        Check(home.TopicPanel.Visibility == Visibility.Collapsed && home.DiscoveryItems.Items.Count == 0 &&
            home.DiscoveryMessage.Text.Contains("暂未提供排行榜"), "link-only platforms show the supported link action instead of fake discovery results");

        var compact = new HomeView();
        compact.Configure(current, "v1", null);
        var compactLoad = compact.LoadDiscoveryAsync();
        PumpUntil(() => compactLoad.IsCompleted);
        compact.Measure(new Size(580, double.PositiveInfinity));
        compact.Arrange(new Rect(0, 0, 580, compact.DesiredSize.Height));
        compact.UpdateLayout();
        Check(compact.DesiredSize.Width <= 580 && compact.TopicPanel.ActualWidth > 0 && compact.MoreButton.ActualWidth > 0,
            "the minimum-width discovery page retains topics and the view-all action");
        Console.WriteLine("PASS home: source cancellation, cached discovery, playback routing, retry and compact layout");
    }

    private sealed class HomeClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }

    private sealed class HomeProvider(string id, Func<string, CancellationToken, Task<TrackPage>> loadChart) : IMusicProvider
    {
        public string Id => id;
        public string Name => id;
        public int Calls { get; private set; }
        public bool CanSearch => true;
        public bool CanDiscover => true;
        public int SearchCalls { get; private set; }
        public Task<IReadOnlyList<MusicChart>> GetChartsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MusicChart>>([new("hot", "热歌榜"), new("new", "新歌榜")]);
        public Task<TrackPage> LoadChartAsync(string id, int page, CancellationToken ct) { ++Calls; return loadChart(id, ct); }
        public IReadOnlyList<QualityOption> Qualities => [];
        public Task<TrackPage> SearchAsync(string query, int page, CancellationToken ct) { ++SearchCalls; throw new InvalidOperationException("Discovery must not search"); }
        public Task<MediaStream> ResolveAsync(TrackItem track, string quality, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<QualityOption>?> GetTrackQualitiesAsync(TrackItem track, CancellationToken ct) => Task.FromResult<IReadOnlyList<QualityOption>?>(null);
    }
}
