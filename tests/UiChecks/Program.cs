using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudLitePlayer;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static partial class Program
{
    private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static int _checks;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--source-workers", var path])
            {
                CheckSourceWorkersAsync(Path.GetFullPath(path)).GetAwaiter().GetResult();
                return 0;
            }
            // 调度器仍可处理生产资源和绑定，且不会启动真实播放器。
            var hooks = Dispatcher.CurrentDispatcher.Hooks;
            DispatcherHookEventHandler skipStartup = (_, e) =>
            {
                if (e.Operation.Priority == DispatcherPriority.Send) e.Operation.Abort();
            };
            hooks.OperationPosted += skipStartup;
            var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            hooks.OperationPosted -= skipStartup;
            app.InitializeComponent();
            Check(app.Resources.Contains("IconHeartOutlineGeometry"), "production application resources loaded");
            if (args is ["--source-bench", var executable])
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                using var fixture = new WindowFixture();
                RunSourceBenchmark(fixture.Window, executable);
                return 0;
            }
            if (args is ["--desktop-lyrics-check"])
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                using var fixture = new WindowFixture();
                CheckDesktopLyricsWindow(fixture);
                return 0;
            }
            if (args.Length == 2 && args[0] == "--folder-preview")
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                using var fixture = new WindowFixture();
                CheckMusicFolders(fixture, args[1]);
                return 0;
            }
            if (args.Length == 2 && args[0] == "--lyric-preview")
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                RenderLyricPicker(args[1]);
                return 0;
            }
            if (args.Length == 2 && args[0] == "--home-preview")
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                RenderHomePreviews(args[1]);
                return 0;
            }

            int failures = 0;
            void Run(string name, Action<WindowFixture> check)
            {
                try
                {
                    using var fixture = new WindowFixture();
                    check(fixture);
                    fixture.CheckIsolation();
                }
                catch (Exception error)
                {
                    ++failures;
                    Console.Error.WriteLine($"FAIL {name}: {error}");
                }
            }

            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            Run(nameof(CheckReconnectTransport), CheckReconnectTransport);
            Run(nameof(CheckPlayingFlags), CheckPlayingFlags);
            Run(nameof(CheckTrackChanges), CheckTrackChanges);
            Run(nameof(CheckZeroTrackChanges), CheckZeroTrackChanges);
            Run(nameof(CheckPlaybackOrderChanged), CheckPlaybackOrderChanged);
            Run(nameof(CheckArtworkStyle), CheckArtworkStyle);
            Run(nameof(CheckBilibiliSearchLayout), CheckBilibiliSearchLayout);
            Run(nameof(CheckSourceSearchEntry), CheckSourceSearchEntry);
            Run(nameof(CheckAlbumAndSelection), CheckAlbumAndSelection);
            Run(nameof(CheckHome), CheckHome);
            Run(nameof(CheckHomeSourceNavigation), CheckHomeSourceNavigation);
            Run(nameof(CheckLyricPicker), CheckLyricPicker);
            Run(nameof(CheckPlaybackSurface), CheckPlaybackSurface);
            Run(nameof(CheckSettingsCursor), CheckSettingsCursor);
            Run(nameof(CheckLyricInk), CheckLyricInk);
            Run(nameof(CheckNeutralPalette), CheckNeutralPalette);
            Run(nameof(CheckWindowChrome), CheckWindowChrome);
            Run(nameof(CheckPanelGlass), CheckPanelGlass);
            Run(nameof(CheckMusicFolders), fixture => CheckMusicFolders(fixture));
            if (failures != 0)
            {
                Console.Error.WriteLine($"UI checks failed ({failures} groups, {_checks} assertions passed).");
                return 1;
            }
            Console.WriteLine($"UI checks passed ({_checks} assertions). Real MainWindow XAML, headless local decode, no Loaded/Closing or audible playback.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void CheckSourceSearchEntry(WindowFixture fixture)
    {
        var window = fixture.Window;
        var directory = Directory.CreateTempSubdirectory("DDMusic-UiSources-");
        var registry = new ScriptRegistry(directory.FullName, ScriptHost.ExecuteAsync);
        Set(window, "_scripts", registry);
        Set(window, "_bilibili", RuntimeHelpers.GetUninitializedObject(typeof(BilibiliApiClient)));
        Set(window, "_playbackRevisions", new PlaybackRevisions());
        Set(window, "_createdPlaylists", new ObservableCollection<PlaylistItem>());
        Set(window, "_artistAlbums", new ObservableCollection<AlbumItem>());
        Set(window, "_artistTopSongs9", new ObservableCollection<TrackItem>());
        try
        {
            CheckAccountAndPreferences(fixture);
            string sourceFile = Path.Combine(directory.FullName, "test.js");
            File.WriteAllText(sourceFile, """
                module.exports = { id:'ui-fixture', name:'测试曲库', apiVersion:1, qualities:['aac','flac'],
                  async search(q) { return { tracks: [{ id:'one', title:q }], hasMore:false }; },
                  getMediaSource() { return 'https://example.org/song.m4a'; }
                };
                """);
            var imported = registry.ImportAsync(sourceFile, CancellationToken.None);
            PumpUntil(() => imported.IsCompleted);
            var plugin = imported.GetAwaiter().GetResult();
            registry.Plugins.Add(new("lx-resolver-test", "测试取链脚本", "1.0", ["musicUrl"], [], Lx: true, Enabled: false, LxSources: ["local"]));
            ((AppSettings)Get(window, "_settings")!).BrowseProvider = plugin.Id;
            Call(window, "LoadDiscoverAsync");
            Check(fixture.Control<Grid>("HeroActionRow").Visibility == Visibility.Collapsed &&
                  fixture.Control<Grid>("TrackListView").Visibility == Visibility.Collapsed,
                "the search landing page suppresses empty result controls");
            Call(window, "ManageSources_Click", window, new RoutedEventArgs());
            Check(fixture.Control<ScrollViewer>("SourceSettingsScroll").Visibility == Visibility.Visible &&
                  fixture.Control<ScrollViewer>("PreferencesScroll").Visibility == Visibility.Collapsed &&
                  fixture.Control<Button>("SettingsBackBtn").Visibility == Visibility.Visible &&
                  fixture.Control<TextBlock>("SettingsTitleText").Text == "JS 音源", "source manager is a settings subpage");

            var rows = fixture.Control<ItemsControl>("InstalledSourcesList").Items.Cast<object>().ToArray();
            Check(rows.Length == 2 && (bool)rows[0].GetType().GetProperty("HasAction")!.GetValue(rows[0])! &&
                  !(bool)rows[1].GetType().GetProperty("HasAction")!.GetValue(rows[1])! &&
                  ((string)rows[1].GetType().GetProperty("Detail")!.GetValue(rows[1])!).StartsWith("已停用"),
                "the enabled catalogue offers a search shortcut and the disabled source has no separate active state");
            Call(window, "SettingsBack_Click", window, new RoutedEventArgs());
            Check(fixture.Control<ScrollViewer>("PreferencesScroll").Visibility == Visibility.Visible, "source settings return to preferences");

            fixture.Control<Button>("SourcePickerBtn").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var sourceMenu = fixture.Control<StackPanel>("ActionPopupItems");
            var buttons = sourceMenu.Children.OfType<Button>().ToArray();
            var choices = buttons.Select(System.Windows.Automation.AutomationProperties.GetName).ToArray();
            Check(choices.Contains("B 站") && choices.Contains(plugin.Name) && !choices.Contains("测试取链脚本"),
                "the search-box menu lists Bilibili and the imported searchable JS plugin");
            Check(!sourceMenu.Children.OfType<TextBlock>().Any(heading => heading.Text == "测试取链脚本"),
                "a disabled source does not appear in the search menu");
            Check(fixture.Control<TextBlock>("SearchSourceText").Text == plugin.Name, "the search box names the active source");
            buttons.Single(button => System.Windows.Automation.AutomationProperties.GetName(button) == "管理 JS 音源…")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var overlay = fixture.Control<Grid>("SettingsOverlay");
            Check(overlay.Visibility == Visibility.Visible &&
                  fixture.Control<ScrollViewer>("PreferencesScroll").Visibility == Visibility.Collapsed &&
                  fixture.Control<Button>("SettingsBackBtn").Visibility == Visibility.Collapsed &&
                  fixture.Control<TextBlock>("SettingsTitleText").Margin.Left == 0,
                "the search menu opens source management directly, with its title aligned to the content and no back button");

            void LayoutSettings()
            {
                overlay.Measure(new Size(920, 600));
                overlay.Arrange(new Rect(0, 0, 920, 600));
                overlay.UpdateLayout();
            }
            LayoutSettings();
            var glass = fixture.Control<Grid>("SettingsGlassClipHost");
            double initialHeight = glass.ActualHeight;
            Call(window, "SetSourceImportStatus", "已导入「测试取链脚本」。可在搜索框左侧切换平台。");
            LayoutSettings();
            Check(initialHeight > 0 && glass.ActualHeight > initialHeight &&
                  glass.Clip is RectangleGeometry clip && clip.Rect.Size == glass.RenderSize,
                "the glass clip grows with the real WPF settings layout when import status appears");
            var list = fixture.Control<ItemsControl>("InstalledSourcesList");
            var listBottom = list.TranslatePoint(new Point(0, list.ActualHeight), glass);
            Check(list.ActualHeight > 0 && listBottom.Y < glass.ActualHeight - 8,
                "installed source actions remain inside the padded dialog after import");
            using var matcher = new LyricsMatcher();
            Set(window, "_lyricsMatcher", matcher);
            Set(window, "_checkedSongs", new Dictionary<long, DateTime>());
            Set(window, "_streamCache", new Dictionary<PlaybackCacheKey, (MediaStream Stream, DateTimeOffset Until)>());
            Set(window, "_bufferedAudio", new Dictionary<PlaybackCacheKey, BufferedPlayback>());
            CheckBox Switch(int index)
            {
                LayoutSettings();
                var row = list.ItemContainerGenerator.ContainerFromIndex(index);
                var find = typeof(MainWindow).GetMethod("FindDescendant", BindingFlags.NonPublic | BindingFlags.Static)!;
                return (CheckBox)find.MakeGenericMethod(typeof(CheckBox)).Invoke(null, [row])!;
            }
            // Keep the browse provider stable so this fixture never writes the user's preferences.
            Set(window, "_activeViewKey", "playlist");
            ((AppSettings)Get(window, "_settings")!).BrowseProvider = MediaIdentity.Bilibili;
            Check(Switch(0).IsChecked == true && Switch(1).IsChecked == false, "switches reflect persisted enablement");
            var turnOn = Switch(1);
            turnOn.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            turnOn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Switch(0).IsChecked == false && Switch(1).IsChecked == true &&
                registry.EnabledSource?.Id == "lx-resolver-test" && registry.Find(plugin.Id) == null,
                "enabling a source in the manager immediately turns off its predecessor");
            Set(window, "_activeViewKey", "discover");
            Call(window, "CloseSettings_Click", window, new RoutedEventArgs());
            Check(Get(window, "_isSettingsOpen") is false &&
                  fixture.Control<ScrollViewer>("PreferencesScroll").Visibility == Visibility.Collapsed &&
                  Get(window, "_activeViewKey") is "discover",
                "closing the direct source manager returns to the original page without opening preferences");

            fixture.Control<Button>("SourcePickerBtn").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(sourceMenu.Children.OfType<TextBlock>().Any(heading => heading.Text == "测试取链脚本") &&
                !sourceMenu.Children.OfType<Button>().Any(button => System.Windows.Automation.AutomationProperties.GetName(button) == plugin.Name) &&
                fixture.Control<StackPanel>("ActionPopupItems").Children.OfType<Button>()
                .Any(button => !button.IsEnabled && System.Windows.Automation.AutomationProperties.GetName(button) == "local（仅取链）"),
                "a declared platform without a catalogue appears with a resolution-only label");
            fixture.Control<Popup>("ActionPopup").IsOpen = false;
            registry.SetEnabled(plugin, true);
            ((AppSettings)Get(window, "_settings")!).BrowseProvider = plugin.Id;

            fixture.Control<TextBox>("SearchBox").Text = "试搜歌曲";
            fixture.Control<Button>("SearchSubmitBtn").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => fixture.Control<ListBox>("TracksListBox").Items.Count == 1);
            var result = (TrackItem)fixture.Control<ListBox>("TracksListBox").Items[0]!;
            Check(result.Name == "试搜歌曲" && result.ProviderId == plugin.Id &&
                  fixture.Control<Grid>("HeroActionRow").Visibility == Visibility.Visible &&
                  fixture.Control<TextBlock>("ViewTitleText").Text == "试搜歌曲" &&
                  fixture.Control<TextBlock>("ViewSubtitleText").Text == $"来自 {plugin.Name}",
                "search displays the exact keyword and names the imported JS provider");
            var category = fixture.Control<TextBlock>("ViewCategoryBadgeText");
            var subtitle = fixture.Control<TextBlock>("ViewSubtitleText");
            Check(category.Visibility == Visibility.Hidden && subtitle.Visibility == Visibility.Visible,
                "only the search caption is hidden and its layout space is reserved");

            registry.SetEnabled(registry.Plugins[1], true);
            registry.Plugins[1] = registry.Plugins[1] with
            {
                LxSources = ["wy", "tx", "kg", "kw", "mg", "qs"],
                LxQualities = new() { ["kg"] = ["128k", "320k", "flac24bit"] }
            };
            fixture.Control<Button>("SourcePickerBtn").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var allPlatforms = fixture.Control<StackPanel>("ActionPopupItems").Children.OfType<Button>()
                .Where(button => button.IsEnabled).Select(System.Windows.Automation.AutomationProperties.GetName).ToArray();
            Check(new[] { "网易云", "QQ 音乐", "酷狗", "酷我", "咪咕", "汽水（链接）" }
                .All(allPlatforms.Contains), "the search picker exposes all six declared test platforms");
            fixture.Control<Popup>("ActionPopup").IsOpen = false;
            CheckPlatformPicker(fixture, registry);
            var catalogue = registry.FindCatalogue("kg")!;
            ((AppSettings)Get(window, "_settings")!).BrowseProvider = catalogue.Id;
            Call(window, "RefreshSourceButton");
            Check(catalogue.Name == "酷狗" && fixture.Control<TextBlock>("SearchSourceText").Text == "酷狗",
                "the selected search source displays the platform name alone");
            registry.Plugins.Add(registry.Plugins[1] with { Id = "lx-alternate-test", Name = "另一个脚本", Enabled = false });
            registry.SetEnabled(registry.Plugins[2], true);
            fixture.Control<Button>("SourcePickerBtn").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(sourceMenu.Children.OfType<TextBlock>().Any(heading => heading.Text == "另一个脚本") &&
                  sourceMenu.Children.OfType<Button>().Any(button => System.Windows.Automation.AutomationProperties.GetName(button) == "酷狗") &&
                  catalogue.Name == "酷狗",
                "changing the active script changes the group heading and preserves the plain platform name");
            fixture.Control<Popup>("ActionPopup").IsOpen = false;
            registry.SetEnabled(registry.Plugins[1], true);

            using var library = new LocalLibrary(Path.Combine(directory.FullName, "ui-library.db"));
            long playlistId = library.Create("沉浸页来曲");
            Set(window, "_library", library);
            fixture.Select(result, [result]);
            Call(window, "RefreshLocalPlaylists");
            Call(window, "UpdateQualityBadgeTexts");
            var add = fixture.Control<Button>("BigAddToPlaylistBtn");
            var quality = fixture.Control<Button>("BigQualityBadge");
            var lyrics = fixture.Control<Button>("LyricsActionsBtn");
            Check(add.Visibility == Visibility.Visible && add.Height == quality.Height && add.Height == lyrics.Height,
                "immersive quality, lyrics, and playlist actions have matching button heights");

            string[] QualityChoices(TrackItem track)
            {
                fixture.Select(track, [track]);
                quality.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var choices = fixture.Control<StackPanel>("ActionPopupItems").Children.OfType<Button>()
                    .Select(System.Windows.Automation.AutomationProperties.GetName).ToArray();
                fixture.Control<Popup>("ActionPopup").IsOpen = false;
                return choices;
            }
            var lxTrack = new TrackItem
            {
                Id = 98, ProviderId = catalogue.Id, Source = MusicSource.Script,
                ProviderData = System.Text.Json.JsonSerializer.SerializeToElement(new
                {
                    lxSource = "kg", lxMusicInfo = new
                    {
                        songmid = "98", types = new[] { new { type = "128k" }, new { type = "flac" }, new { type = "flac24bit" } }
                    }
                })
            };
            Check(QualityChoices(lxTrack).SequenceEqual(new[] { "最高可用", "MP3 128 kbps", "FLAC 24-bit" }),
                "the playback popup shows the intersection of LX script and current recording qualities");
            registry.Plugins[1] = registry.Plugins[1] with
            {
                LxQualityOptions = new() { ["kg"] = [new("128k", "标准"), new("master+", "母带增强"), new("fx", "环绕", ManualOnly: true)] }
            };
            Check(QualityChoices(lxTrack).SequenceEqual(new[] { "最高可用", "标准", "母带增强", "环绕" }),
                "the playback popup includes custom named and manual tiers missing from catalogue types");
            registry.SetEnabled(plugin, true);
            Check(QualityChoices(result).SequenceEqual(new[] { "最高可用", "aac", "flac" }),
                "ordinary JS falls back to the script declaration when the track has no quality list");
            result.ProviderData = System.Text.Json.JsonSerializer.SerializeToElement(new { qualities = new[] { "aac" } });
            Check(QualityChoices(result).SequenceEqual(new[] { "最高可用", "aac" }),
                "ordinary JS can publish specific quality options for a track");
            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var picker = fixture.Control<Popup>("AddToPlaylistPopup");
            Check(picker.ReadLocalValue(Popup.IsOpenProperty) is true && ReferenceEquals(picker.PlacementTarget, add) &&
                  picker.Placement == PlacementMode.Top &&
                  fixture.Control<TextBlock>("AddToPlaylistSongText").Text == result.Name,
                "immersive add opens the original playlist picker for the current track");
            var target = new Button { Tag = library.Playlists().Single(p => p.Id == playlistId) };
            Call(window, "AddToPlaylistTarget_Click", target, new RoutedEventArgs());
            Check(!picker.IsOpen && library.Tracks(playlistId).Single().ItemId == result.ItemId,
                "the immersive add operation persists the song to the chosen local playlist");
        }
        finally
        {
            Call(window, "ResetSourcePage");
            Set(window, "_bilibili", null);
            Set(window, "_scripts", null);
            Set(window, "_library", null);
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
        Console.WriteLine("PASS installed source capability, settings navigation, search picker, and actual JS search entry");
    }

    private static void CheckArtworkStyle(WindowFixture fixture)
    {
        var image = new Image { Style = (Style)fixture.Window.FindResource("TrackArtworkStyle") };
        image.DataContext = Track(MusicSource.Bilibili, 1, "Landscape artwork");
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Check(image.Stretch == Stretch.Uniform, "Bilibili list and queue artwork fits without clipping");
        image.DataContext = Track(MusicSource.Script, 1, "Square artwork");
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Check(image.Stretch == Stretch.UniformToFill, "recycled artwork still fills the cell for a JS source");
        var playlist = new Image
        {
            Style = (Style)fixture.Window.FindResource("PlaylistArtworkStyle"),
            DataContext = new PlaylistItem { CoverSource = MusicSource.Bilibili }
        };
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Check(playlist.Stretch == Stretch.Uniform, "mixed playlist artwork preserves the full Bilibili landscape cover");
        var wide = new WriteableBitmap(640, 360, 96, 96, PixelFormats.Bgra32, null);
        var tall = new WriteableBitmap(360, 640, 96, 96, PixelFormats.Bgra32, null);
        var frame = fixture.Control<Border>("BigCoverContainer");
        var clip = fixture.Control<RectangleGeometry>("BigCoverClip");
        var cover = fixture.Control<Image>("BigCoverImage");
        Call(fixture.Window, "SetImmersiveArtwork", wide, TaskbarPreviewService.ArtworkStretch(MusicSource.Bilibili));
        Call(fixture.Window, "UpdateFullscreenProportions");
        Check(ReferenceEquals(cover.Source, wide) && cover.Stretch == Stretch.Uniform &&
              Math.Abs(frame.Width / frame.Height - 16d / 9) < 0.0001 &&
              clip.Rect.Size == new Size(frame.Width, frame.Height) && clip.RadiusX == 2 && clip.RadiusY == 2,
            "Bilibili immersive cover and clip match the full 16:9 image after resizing");
        Call(fixture.Window, "SetImmersiveArtwork", tall, TaskbarPreviewService.ArtworkStretch(MusicSource.Bilibili));
        Check(Math.Abs(frame.Width / frame.Height - 9d / 16) < 0.0001 &&
              clip.Rect.Size == new Size(frame.Width, frame.Height),
            "Bilibili immersive frame uses the original proportions of portrait artwork");
        Call(fixture.Window, "SetImmersiveArtwork", wide, TaskbarPreviewService.ArtworkStretch(MusicSource.Script));
        Check(frame.Width == frame.Height && cover.Stretch == Stretch.UniformToFill && frame.CornerRadius == new CornerRadius(2),
            "changing from Bilibili to JS restores the square immersive cover layout");
        Console.WriteLine("PASS track artwork uses the source-specific stretch in the production XAML");
    }

    private static void CheckBilibiliSearchLayout(WindowFixture fixture)
    {
        var window = fixture.Window;
        var table = fixture.Control<Grid>("TrackListView");
        var list = fixture.Control<ListBox>("TracksListBox");
        table.Visibility = Visibility.Visible;

        void Layout()
        {
            table.Measure(new Size(920, 400));
            table.Arrange(new Rect(0, 0, 920, 400));
            table.UpdateLayout();
        }

        ContentPresenter Row(DependencyObject parent)
        {
            var pending = new Queue<DependencyObject>();
            pending.Enqueue(parent);
            while (pending.TryDequeue(out var element))
            {
                if (element is ContentPresenter presenter && ReferenceEquals(presenter.ContentTemplate, list.ItemTemplate))
                    return presenter;
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
                    pending.Enqueue(VisualTreeHelper.GetChild(element, i));
            }
            throw new InvalidOperationException("Could not find the production search result row");
        }

        var bili = Track(MusicSource.Bilibili, 1, "Bilibili search result");
        bili.Album = "";
        Set(window, "_activeViewKey", "search_bilibili_fixture");
        Call(window, "ReplaceCurrentTracks", new List<TrackItem> { bili }, false);
        Layout();
        var row = Row((ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0));
        var image = (Image)list.ItemTemplate.FindName("TrackRowArtwork", row);
        var frame = (Border)list.ItemTemplate.FindName("TrackRowCoverFrame", row);
        Check(frame.ActualWidth == 36 && frame.ActualHeight == 36,
            "Bilibili rows reserve the original square thumbnail while loading");
        bili.CoverUrl = "https://i0.hdslb.com/bfs/archive/cover.jpg";
        image.Source = new WriteableBitmap(640, 384, 96, 96, PixelFormats.Bgra32, null);
        Layout();
        Check(frame.ActualWidth == 36 && frame.ActualHeight == 36 &&
              image.Stretch == Stretch.Uniform && frame.Clip is RectangleGeometry clip && clip.Rect.Size == frame.RenderSize,
            "the Bilibili search frame stays square with rectangular artwork");
        Check(CloudLitePlayer.Helpers.AsyncImage.GetUrl(image) == "https://i0.hdslb.com/bfs/archive/cover.jpg@96w.jpg",
            "the Bilibili result image is bound to the CDN thumbnail URL");
        var titleColumn = (ColumnDefinition)list.ItemTemplate.FindName("TrackRowTitleColumn", row);
        var albumColumn = (ColumnDefinition)list.ItemTemplate.FindName("TrackRowAlbumColumn", row);
        Check(titleColumn.Width == fixture.Control<ColumnDefinition>("TrackListHeaderTitleColumn").Width &&
              albumColumn.ActualWidth == 0 && fixture.Control<TextBlock>("TrackListHeaderAlbum").Visibility == Visibility.Collapsed &&
              fixture.Control<TextBlock>("TrackListHeaderArtist").Text == "UP 主",
            "Bilibili results use the empty album column for the title while keeping the row aligned to the header");

        bili.CoverUrl = "";
        bili.Album = "Original video";
        Call(window, "ReplaceCurrentTracks", new List<TrackItem> { bili }, false);
        Layout();
        row = Row((ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0));
        Check(((ColumnDefinition)list.ItemTemplate.FindName("TrackRowAlbumColumn", row)).ActualWidth > 0 &&
              fixture.Control<TextBlock>("TrackListHeaderAlbum").Visibility == Visibility.Visible,
            "search results with album metadata keep the album column");

        Set(window, "_activeViewKey", "search_script_fixture");
        Call(window, "ReplaceCurrentTracks", new List<TrackItem> { Track(MusicSource.Script, 2, "Script result") }, false);
        Layout();
        row = Row((ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0));
        frame = (Border)list.ItemTemplate.FindName("TrackRowCoverFrame", row);
        Check(frame.ActualWidth == 36 && frame.ActualHeight == 36 &&
              fixture.Control<TextBlock>("TrackListHeaderArtist").Text == "歌手",
            "ordinary search rows use square artwork and regular music columns");
    }

    private static void CheckPlayingFlags(WindowFixture fixture)
    {
        var ne = Track(MusicSource.Bilibili, 42, "NetEase 42");
        var neCopy = Track(MusicSource.Bilibili, 42, "NetEase duplicate row");
        var qq = Track(MusicSource.Script, 42, "QQ 42");
        var other = Track(MusicSource.Bilibili, 43, "Other");
        var zeroNe = Track(MusicSource.Bilibili, 0, "NetEase zero");
        var zeroQq = Track(MusicSource.Script, 0, "QQ zero");
        TrackItem[] rows = [ne, neCopy, qq, other, zeroNe, zeroQq];
        fixture.SetRows(rows);

        foreach (var row in rows) row.IsPlaying = true;
        fixture.Sync(rows);
        Check(rows.All(row => !row.IsPlaying), "no current track clears stale row highlights");

        fixture.Select(ne, rows);
        fixture.Sync(rows);
        Check(ne.IsPlaying && neCopy.IsPlaying && !qq.IsPlaying && !other.IsPlaying && !zeroNe.IsPlaying && !zeroQq.IsPlaying,
            "NetEase 42 highlights both matching rows, not QQ 42 or another ID");

        fixture.Select(qq, rows);
        fixture.Sync(rows);
        Check(qq.IsPlaying && rows.Where(row => !ReferenceEquals(row, qq)).All(row => !row.IsPlaying),
            "QQ 42 highlights only its own source");

        fixture.Select(zeroNe, rows);
        fixture.Sync(rows);
        Check(zeroNe.IsPlaying && !zeroQq.IsPlaying && !ne.IsPlaying && !qq.IsPlaying,
            "ID zero is a valid current identity, still scoped by source");
        fixture.Select(ne, []);
        foreach (var row in rows) row.IsPlaying = true;
        fixture.Sync(rows);
        Check(rows.All(row => !row.IsPlaying), "clearing the queue clears every row highlight");
        Console.WriteLine("PASS SyncPlayingFlags: no current track, cross-source ID 42, duplicate matching rows, ID zero, cleared queue");
    }

    private static void CheckTrackChanges(WindowFixture fixture)
    {
        var ne = Track(MusicSource.Bilibili, 42, "NetEase first");
        var qq = Track(MusicSource.Script, 42, "QQ second");
        var other = Track(MusicSource.Script, 43, "QQ third");
        TrackItem[] rows = [ne, qq, other];
        fixture.SetRows(rows);

        fixture.Select(ne, rows);
        fixture.ChangeTrack(ne);
        CheckMetadata(fixture, ne);
        Check(ne.IsPlaying, "NetEase callback highlights its current row");

        fixture.Select(qq, rows);
        fixture.ChangeTrack(qq);
        CheckMetadata(fixture, qq);
        Check(qq.IsPlaying && !ne.IsPlaying && !other.IsPlaying, "same-ID QQ callback synchronizes highlights");
        Console.WriteLine("PASS OnTrackChanged: source transition at ID 42 updates mini title, big title, window title, artists, album and rows");

        // 用另一个对象携带相同身份与不同元数据，证明去重按值且完整 UI 路径保持幂等。
        var sameIdentity = Track(MusicSource.Script, 42, "Duplicate callback metadata");
        var miniArtists = fixture.Control<ItemsControl>("MiniArtistsControl").ItemsSource;
        var bigArtists = fixture.Control<ItemsControl>("BigArtistsControl").ItemsSource;
        Set(fixture.Window, "_desktopLyricIndex", 17);
        fixture.ChangeTrack(sameIdentity);
        CheckMetadata(fixture, qq);
        Check(ReferenceEquals(miniArtists, fixture.Control<ItemsControl>("MiniArtistsControl").ItemsSource) &&
              ReferenceEquals(bigArtists, fixture.Control<ItemsControl>("BigArtistsControl").ItemsSource),
            "same source + ID preserves artist item sources");
        Check((int)Get(fixture.Window, "_desktopLyricIndex")! == 17,
            "same source + ID skips the UI reset path");
        Check(fixture.Window.TaskbarItemInfo.Description == $"{sameIdentity.Name} — {sameIdentity.Artists} | 咚咚音乐",
            "duplicate callback still reaches the real preview service before UI deduplication");

        fixture.Select(other, rows);
        fixture.ChangeTrack(other);
        CheckMetadata(fixture, other);
        Check((int)Get(fixture.Window, "_desktopLyricIndex")! == -1,
            "different ID in the same source executes the complete UI reset path");
        Console.WriteLine("PASS OnTrackChanged: equal source + ID avoids refresh; a different ID refreshes and resets lyrics");
    }

    private static void CheckZeroTrackChanges(WindowFixture fixture)
    {
        var ne = Track(MusicSource.Bilibili, 0, "NetEase zero first");
        var qq = Track(MusicSource.Script, 0, "QQ zero second");
        TrackItem[] rows = [ne, qq];
        fixture.SetRows(rows);
        // 第一次回调就是 Id=0，揭露 long 字段默认值造成的错误早退。
        fixture.Select(ne, rows);
        fixture.ChangeTrack(ne);
        CheckMetadata(fixture, ne);
        Check(ne.IsPlaying && !qq.IsPlaying, "first zero-ID callback synchronizes visible rows");
        fixture.Select(qq, rows);
        fixture.ChangeTrack(qq);
        CheckMetadata(fixture, qq);
        Check(qq.IsPlaying && !ne.IsPlaying, "zero-ID source transition updates highlights");
        Console.WriteLine("PASS OnTrackChanged: first callback with ID zero and cross-source zero-ID transition update the real UI");
    }

    private static void CheckPlaybackOrderChanged(WindowFixture fixture)
    {
        using var pending = new CancellationTokenSource();
        var window = fixture.Window;
        var keyType = Nullable.GetUnderlyingType(Field(window, "_audioPrefetchKey").FieldType)!;
        var key = Activator.CreateInstance(keyType, MusicSource.Script, 42L, "exhigh", 0, "script", -1L)!;
        var prefetchedType = Field(window, "_prefetchedUrl").FieldType;
        var resolutionType = prefetchedType.GetConstructors().Single().GetParameters()[0].ParameterType;
        var resolution = Activator.CreateInstance(resolutionType, [key, "https://fixture.invalid/audio", "exhigh", null, null])!;
        var prefetched = Activator.CreateInstance(prefetchedType, resolution, DateTime.UtcNow)!;
        Set(window, "_prefetchRevision", 7);
        Set(window, "_prefetchedUrl", prefetched);
        Set(window, "_audioPrefetchKey", key);
        Set(window, "_audioPrefetchCts", pending);
        try
        {
            Call(window, "OnPlaybackOrderChanged");
            Check((int)Get(window, "_prefetchRevision")! == 8, "playback order handler advances the prefetch revision");
            Check(pending.IsCancellationRequested, "playback order handler cancels pending audio preparation");
            Check(Get(window, "_prefetchedUrl") == null && Get(window, "_audioPrefetchKey") == null,
                "playback order handler clears the URL and pending audio key");
            Call(window, "OnPlaybackOrderChanged");
            Check((int)Get(window, "_prefetchRevision")! == 9, "repeated order changes with empty caches remain valid");
        }
        finally { Set(window, "_audioPrefetchCts", null); }
        Console.WriteLine("PASS OnPlaybackOrderChanged: revision advances, pending audio is cancelled and cached URL/key are cleared");
    }

    private static void CheckReconnectTransport(WindowFixture fixture)
    {
        var window = fixture.Window;
        var player = (AudioPlayerService)Get(window, "_player")!;
        var track = Track(MusicSource.Bilibili, 51, "Interrupted track");
        track.DurationMs = 100000;
        fixture.Select(track, [track]);
        using var parent = new CancellationTokenSource();
        Set(window, "_playTrackCts", parent);
        // 模拟原生重连尚未提交：实际 Playing=false，用户意图仍为播放。
        Set(player, "_playWhenReady", true);
        Set(player, "_pendingGeneration", 1L);
        try
        {
            var reconnect = (Task)typeof(MainWindow).GetMethod("ReconnectCurrentTrackAsync", InstanceMembers)!
                .Invoke(window, [track, TimeSpan.FromSeconds(30)])!;
            Check(Get(window, "_reconnectCts") != null && !player.IsPlaying && player.PlayWhenReady,
                "real reconnect accepts pending play intent without a playing native stream");
            Call(window, "PlayPauseBtn_Click", window, new RoutedEventArgs());
            PumpUntil(() => reconnect.IsCompleted);
            reconnect.GetAwaiter().GetResult();
            Check(!player.PlayWhenReady && Get(window, "_reconnectCts") == null && Get(window, "_pendingResumeTrack") == null,
                "pause during real reconnect backoff exits without opening HTTP or treating pause as resume");

            Set(player, "_playWhenReady", true);
            var beforeSeek = (Task)typeof(MainWindow).GetMethod("ReconnectCurrentTrackAsync", InstanceMembers)!
                .Invoke(window, [track, TimeSpan.FromSeconds(30)])!;
            var oldCts = (CancellationTokenSource)Get(window, "_reconnectCts")!;
            var oldToken = oldCts.Token;
            Call(window, "SeekCurrentTrack", TimeSpan.FromSeconds(45));
            Check(oldToken.IsCancellationRequested && Get(window, "_reconnectCts") is CancellationTokenSource afterSeek &&
                  !ReferenceEquals(oldCts, afterSeek) && (int)Get(window, "_transportRevision")! == 2,
                "real seek cancels old reconnect and advances transport before restarting");
            Check(player.GetResumePosition(track) == TimeSpan.FromSeconds(45) &&
                  fixture.Control<TextBlock>("ToastText").Text.Contains("0:45"),
                "restarted reconnect receives the new seek position instead of the stale EOF position");
            parent.Cancel();
            PumpUntil(() => beforeSeek.IsCompleted && Get(window, "_reconnectCts") == null);
            beforeSeek.GetAwaiter().GetResult();
        }
        finally
        {
            parent.Cancel();
            ((CancellationTokenSource?)Get(window, "_toastCts"))?.Cancel();
            Set(window, "_playTrackCts", null);
            Set(player, "_pendingGeneration", 0L);
            Set(player, "_playWhenReady", false);
        }
        Console.WriteLine("PASS real MainWindow reconnect: pending intent, backoff pause, seek cancellation and new position; no music HTTP");
    }

    private static void PumpUntil(Func<bool> completed)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!completed() && DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }
        if (!completed()) throw new TimeoutException("MainWindow test operation did not settle");
    }

    private static TrackItem Track(MusicSource source, long id, string name) => new()
    {
        Source = source,
        ProviderId = source == MusicSource.Bilibili ? "bilibili" : "script",
        ItemId = id.ToString(),
        Id = id,
        Name = name,
        Artists = name + " artist",
        Album = name + " album"
    };

    private static void CheckMetadata(WindowFixture fixture, TrackItem track)
    {
        Check(fixture.Control<TextBlock>("MiniTitleText").Text == track.Name, $"mini title displays {track.Name}");
        Check(fixture.Control<TextBlock>("BigTitleText").Text == track.Name, $"big title displays {track.Name}");
        Check(fixture.Window.Title == $"{track.Name} - {track.Artists} | 咚咚音乐", $"window title displays {track.Name}");
        Check(ReferenceEquals(fixture.Control<ItemsControl>("MiniArtistsControl").ItemsSource, track.ArtistList) &&
              ReferenceEquals(fixture.Control<ItemsControl>("BigArtistsControl").ItemsSource, track.ArtistList),
            $"both artist controls display {track.Name}");
        var album = fixture.Control<TextBlock>("BigAlbumText");
        Check(album.Text == track.Album && album.Visibility == Visibility.Visible, $"album displays {track.Name}");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        ++_checks;
    }

    private static FieldInfo Field(object target, string name) =>
        target.GetType().GetField(name, InstanceMembers) ?? throw new MissingFieldException(target.GetType().FullName, name);

    private static object? Get(object target, string name) => Field(target, name).GetValue(target);
    private static void Set(object target, string name, object? value) => Field(target, name).SetValue(target, value);

    private static void Call(object target, string name, params object[] arguments)
    {
        var method = target.GetType().GetMethod(name, InstanceMembers) ?? throw new MissingMethodException(target.GetType().FullName, name);
        try { method.Invoke(target, arguments); }
        catch (TargetInvocationException error) when (error.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private sealed class WindowFixture : IDisposable
    {
        public MainWindow Window { get; }
        private readonly AudioPlayerService _player;
        private IDisposable? _preview;
        private int _loaded;
        private int _closing;

        public WindowFixture()
        {
            _player = new AudioPlayerService();
            Window = (MainWindow)RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
            try
            {
                // 旧审计仅分配对象，没初始化 DependencyObject，且只走 OnTrackChanged 的 early return。
                // 此处确实调用 Window 基类构造，再加载完整生产 BAML；保留真实 WPF 对象和命名控件。
                // 跳过 MainWindow 构造，避免 ImageCacheService 启动时创建/修剪用户封面缓存。
                typeof(Window).GetConstructor(Type.EmptyTypes)!.Invoke(Window, BindingFlags.Default, null, [], null);
                Set(Window, "_player", _player);
                Set(Window, "_settings", new AppSettings());
                Set(Window, "_favorites", new HashSet<(string Provider, string Item)>());
                Set(Window, "_libraryLifetime", new CancellationTokenSource());
                Set(Window, "_matchingImports", new HashSet<long>());
                Set(Window, "_picked", new Dictionary<(string, string), TrackItem>());
                Set(Window, "_musicFolders", new ObservableCollection<MusicFolder>());
                Set(Window, "_allTracksInView", new List<TrackItem>());
                Set(Window, "_initializingSettings", true);
                Set(Window, "_syncingVolume", true);
                Set(Window, "_suppressFilterRebuild", true);
                Window.InitializeComponent();
                Call(Window, "BindSourceScrolling");

                var previewType = typeof(MainWindow).Assembly.GetType("CloudLitePlayer.Services.TaskbarPreviewService", throwOnError: true)!;
                _preview = (IDisposable)Activator.CreateInstance(previewType, Window, (Action)(() => { }), (Action)(() => { }), (Action)(() => { }))!;
                Set(Window, "_taskbarPreview", _preview);
                Window.Loaded += (_, _) => ++_loaded;
                Window.Closing += (_, _) => ++_closing;

                Check(Window.IsInitialized && Window.Content is FrameworkElement,
                    "real Window base and complete production XAML initialize successfully");
                Check(ReferenceEquals(Window.FindName("MiniTitleText"), Control<TextBlock>("MiniTitleText")) &&
                      ReferenceEquals(Window.FindName("BigTitleText"), Control<TextBlock>("BigTitleText")),
                    "assertions use the actual named controls from the production XAML tree");
                CheckIsolation();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public T Control<T>(string name) where T : class =>
            Get(Window, name) as T ?? throw new InvalidOperationException($"Missing production XAML control: {name}");

        public void SetRows(IEnumerable<TrackItem> rows)
        {
            var list = rows.ToList();
            Set(Window, "_allTracksInView", list);
            Control<ListBox>("TracksListBox").ItemsSource = list;
        }

        public void Select(TrackItem selected, IEnumerable<TrackItem> queue) => _player.SetQueueAndSelect(queue, selected);
        public void Sync(IEnumerable<TrackItem> rows) => Call(Window, "SyncPlayingFlags", rows);
        public void ChangeTrack(TrackItem track) => Call(Window, "OnTrackChanged", track);

        public void CheckIsolation()
        {
            Check(!Window.IsLoaded && !Window.IsVisible && new WindowInteropHelper(Window).Handle == IntPtr.Zero && _loaded == 0 && _closing == 0,
                "fixture never shows a window, creates an HWND, or runs Loaded/Closing");
            Check(Get(Window, "_bilibili") == null && Get(Window, "_scripts") == null && Get(Window, "_imageCache") == null,
                "fixture never constructs music HTTP clients or the disk image cache");
            Check(!((DispatcherTimer)Get(_player, "_timer")!).IsEnabled && !_player.IsPlaying,
                "fixture never starts playback or its position timer");
        }

        public void Dispose()
        {
            // 不 Close/Shutdown，不触发产品的会话、最近播放、设置持久化退出路径。
            foreach (var field in typeof(MainWindow).GetFields(InstanceMembers))
                if (field.GetValue(Window) is DispatcherTimer timer) timer.Stop();
            (Get(Window, "_libraryLifetime") as CancellationTokenSource)?.Dispose();
            _preview?.Dispose();
            _preview = null;
            _player.Dispose();
        }
    }
}
