using System.Collections.ObjectModel;
using System.Net.Http;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;
using ManagedBass;

internal static partial class Program
{
    private sealed class AudioProbeStub : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            if (request.Headers.Range?.Ranges.Single() is not { From: 0, To: 4095 })
                throw new InvalidOperationException("Expected a short range request");
            var content = new ByteArrayContent("fLaC0000000000000"u8.ToArray());
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent) { Content = content });
        }
    }

    private static void CheckMusicFolders(WindowFixture fixture, string? preview = null)
    {
        var root = Directory.CreateTempSubdirectory("DDMusic-FolderTest-");
        var window = fixture.Window;
        var folders = (ObservableCollection<MusicFolder>)Get(window, "_musicFolders")!;
        try
        {
            var music = root.CreateSubdirectory("无损音乐");
            var nested = music.CreateSubdirectory("岛屿来信");
            string db = Path.Combine(root.FullName, "library.db");
            string path = Path.Combine(nested.FullName, "01.WAV");
            WriteSong(path, 6, "潮汐", "林间", "岛屿来信");
            WriteSong(Path.Combine(nested.FullName, "02.wav"), 7, "风的方向", "林间", "岛屿来信");
            WriteSong(Path.Combine(music.FullName, "青禾 - 夏末.wav"), 8);
            File.WriteAllText(Path.ChangeExtension(path, ".lrc"), "[00:00.00]第一行\n[00:02.35]第二行");
            File.WriteAllText(Path.Combine(music.FullName, "ignore.txt"), "ignore");
            WriteTestCover(nested.FullName);
            WriteTestCover(music.FullName, sunset: true);
            long folderId;
            using (var setup = new LocalLibrary(db))
            {
                setup.Create("通勤路上");
                folderId = setup.AddFolder(music.FullName).Id;
                Check(setup.AddFolder(music.FullName + "\\").Id == folderId && setup.Folders().Count == 1,
                    "a duplicate selection does not register the same path twice");
            }
            using var library = new LocalLibrary(db);
            using var images = new ImageCacheService(Path.Combine(root.FullName, "covers"));
            AsyncImage.CacheService = images;
            Set(window, "_imageCache", images);
            Set(window, "_library", library);
            Set(window, "_createdPlaylists", new ObservableCollection<PlaylistItem>());
            Set(window, "_artistAlbums", new ObservableCollection<AlbumItem>());
            Set(window, "_artistTopSongs9", new ObservableCollection<TrackItem>());
            Set(window, "_activeViewKey", "discover");
            Set(window, "_lastCoverPalette", new AmbientPalette());
            Set(window, "_playbackRevisions", new PlaybackRevisions());
            Call(window, "BindLibraryLists");
            Call(window, "RefreshLocalPlaylists");
            Call(window, "LoadMusicFolders");
            var folder = folders.Single();
            fixture.Control<ListBox>("FolderPlaylistsList").SelectedItem = folder;
            PumpUntil(() => !folder.Scanning);
            Check(folder.Tracks.Count == 3 && folder.TrackCount == 3 && folder.IsActive &&
                  fixture.Control<ListBox>("TracksListBox").Items.Count == 3 &&
                  fixture.Control<TextBlock>("ViewCategoryBadgeText").Text == "本地歌单",
                "the saved folder opens during scanning and receives all audio in subdirectories");
            Check(fixture.Control<ListBox>("UserPlaylistsList").Items.Count == 2 &&
                  fixture.Control<ItemsControl>("CompactPlaylistsList").Items.Count == 3,
                "separate groups and a shared compact rail");
            var track = folder.Tracks.Single(t => t.ExternalId == path);
            var list = fixture.Control<ListBox>("TracksListBox");
            var order = fixture.Control<Button>("PlaylistOrderButton");
            Check(order.Visibility == Visibility.Collapsed, "folder playlists keep their own order");
            track.IsPlaying = true;
            LayoutPreview((FrameworkElement)window.Content, 1160, 740);
            var container = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(track);
            var row = (Border)container.Template.FindName("RowBd", container);
            Check(row.Background is SolidColorBrush { Color: { A: 19, R: 255, G: 255, B: 255 } } &&
                  row.BorderThickness == new Thickness() && row.CornerRadius == new CornerRadius(1),
                "playing row has a 7.45% white fill with no outline");
            CheckPlaylistClearance(fixture, list, folder.Tracks);
            track.IsPlaying = false;
            Check(track is { Name: "潮汐", Artists: "林间", Album: "岛屿来信", DurationMs: >= 5900 and <= 6100 } &&
                  folder.Tracks.Any(t => t.Name == "夏末" && t.Artists == "青禾"),
                $"track tags, duration and filename fallback: {track.Name}/{track.Artists}/{track.Album}/{track.DurationMs}");
            var artwork = images.GetPlaybackArtworkAsync(track);
            AwaitPreview(artwork);
            Check(artwork.Result is { PixelWidth: >= 400 } && folder.CoverUrl == track.CoverUrl, "album cover and full-size artwork");
            var alternative = folder.Tracks.Single(t => t.Name == "夏末");
            Check(fixture.Control<Button>("ChooseCoverButton").Visibility == Visibility.Visible &&
                  alternative.CoverUrl.Length > 0 && track.CoverUrl != alternative.CoverUrl, "folder has two selectable covers");
            Call(window, "ApplyPlaylistCover", folder, alternative);
            Check(folder.CoverUrl == alternative.CoverUrl && library.Folders().Single().CoverItem == alternative.ItemId,
                "folder cover changes immediately and is stored by file identity");
            using (var restored = new MusicFolder(library.Folders().Single(), _ => { }))
            {
                AwaitPreview(restored.RefreshAsync(true));
                Check(restored.CoverUrl == alternative.CoverUrl, "folder cover restored after a full scan");
            }
            Call(window, "ApplyPlaylistCover", folder, null!);
            Check(folder.CoverUrl == track.CoverUrl && library.Folders().Single().CoverItem == null,
                "folder cover resets to automatic");
            string embeddedPath = Path.Combine(root.CreateSubdirectory("embedded").FullName, "内嵌封面.wav");
            WriteSong(embeddedPath, 2);
            using (var file = TagLib.File.Create(embeddedPath))
            {
                file.Tag.Pictures = [new TagLib.Picture(Path.Combine(nested.FullName, "cover.png"))
                    { Type = TagLib.PictureType.FrontCover }];
                file.Save();
            }
            var embedded = LocalMusic.Scan(Path.GetDirectoryName(embeddedPath)!, null, CancellationToken.None).Single().Value.Track;
            var embeddedOriginal = images.GetPlaybackArtworkAsync(embedded);
            AwaitPreview(embeddedOriginal);
            var embeddedThumb = images.GetImageAsync(embedded.ThumbCoverUrl, 72);
            AwaitPreview(embeddedThumb);
            Check(embeddedOriginal.Result?.PixelWidth == 480 && embeddedThumb.Result?.PixelWidth == 240,
                "embedded WAV artwork is read at original size for playback and thumbnail size for lists");
            Call(window, "RefreshLiveDiskCacheLabel");
            PumpUntil(() => fixture.Control<TextBlock>("LiveDiskCacheText").Text.Contains("已用"));
            Check(fixture.Control<TextBlock>("CoverLimitText").Text == "500 MB" &&
                  fixture.Control<Button>("ClearCoverButton").IsEnabled, "settings expose a 500 MB limit and clear button");
            var lyric = LocalMusic.ReadLyricsAsync(track, CancellationToken.None);
            AwaitPreview(lyric);
            Check(lyric.Result?.Source == "本地 LRC", "same-name lyric file");
            Call(window, "ToggleLocalLikeAsync", track);
            var mine = ((ObservableCollection<PlaylistItem>)Get(window, "_createdPlaylists")!).Last();
            Set(window, "_pendingAddTracks", new List<TrackItem> { track });
            Call(window, "AddToPlaylistTarget_Click", new Button { Tag = mine }, new RoutedEventArgs());
            Check(library.Contains(LocalLibrary.FavoritesId, track) && library.Contains(mine.Id, track) &&
                  !library.Add(mine.Id, track) && library.Folders().Single().Id == folderId,
                "like and add from the folder reuse existing personal playlist actions without duplicates");
            var saved = SavedTrackSnapshot.FromTrack(library.Tracks(mine.Id).Single()).ToTrackItem();
            var key = new PlaybackCacheKey(saved.Source, saved.Id, "auto", 0, saved.ProviderId);
            var resolve = (Task<PlaybackResolution>)window.GetType().GetMethod("ResolvePlayUrlAsync", InstanceMembers)!
                .Invoke(window, [saved, key, CancellationToken.None, false])!;
            AwaitPreview(resolve);
            Check(resolve.Result.Url == path && resolve.Result.Stream == null && saved.Id == track.Id,
                "queue restoration resolves the original path without a network stream");
            CheckLocalDecode(saved, resolve.Result.Url!);
            if (preview != null)
            {
                Directory.CreateDirectory(preview);
                // This fixture never raises Loaded, so prime the same cache used by virtualized rows.
                AwaitPreview(images.GetImageAsync(folder.CoverUrl, 72));
                AwaitPreview(images.GetImageAsync(folder.CoverUrl, 64));
                PumpUntil(() => fixture.Control<Border>("ToastBanner").Visibility == Visibility.Collapsed);
                fixture.Control<TextBlock>("SearchSourceText").Text = "B 站";
                void SelectForPreview(TrackItem song)
                {
                    fixture.Select(song, folder.Tracks);
                    fixture.ChangeTrack(song);
                    var oldGlass = Get(window, "_currentGlassSnapshots");
                    AwaitPreview((Task)window.GetType().GetMethod("LoadArtworkAndAmbientAsync", InstanceMembers)!
                        .Invoke(window, [song, CancellationToken.None])!);
                    PumpUntil(() => !ReferenceEquals(oldGlass, Get(window, "_currentGlassSnapshots")));
                    fixture.Control<TextBlock>("TotalTimeText").Text = song.DurationText;
                    fixture.Control<TextBlock>("CurrentTimeText").Text = "00:02";
                    Set(window, "_currentProgressRatio", 2000d / song.DurationMs);
                    Call(window, "UpdateProgressBarVisuals", 2000d / song.DurationMs);
                }
                void Render(string name, int width, int height)
                {
                    var rootView = (FrameworkElement)window.Content;
                    LayoutPreview(rootView, width, height);
                    // The invisible fixture skips the visible-window glass sizing callback.
                    var host = fixture.Control<Grid>("PlayerBarGlassClipHost");
                    fixture.Control<RectangleGeometry>("PlayerBarGlassClip").Rect = new Rect(host.RenderSize);
                    RenderPreview(rootView, preview, name, width, height);
                    var filter = fixture.Control<Border>("PlaylistFilterBorder");
                    Check(filter.ActualWidth >= 90 && filter.ActualWidth <= fixture.Control<Grid>("PlaylistFilterSlot").ActualWidth,
                        "playlist search fits next to the folder actions");
                }
                SelectForPreview(alternative);
                Render("playlist-warm.png", 1160, 740);
                SelectForPreview(track);
                Render("local-folders.png", 1160, 740);
                CheckPlaylistClearance(fixture, list, folder.Tracks, () => Render("playlist-end.png", 920, 600));
                Render("local-folders-compact.png", 920, 640);
                Call(window, "SetSidebarCollapsed", true, false);
                Render("playlist-rail.png", 920, 640);
                Call(window, "SetSidebarCollapsed", false, false);
                // Render the production discovery surface with the local test tracks, without calling an online catalogue.
                var home = fixture.Control<HomeView>("HomeContent");
                home.Configure(new HomeProvider("fixture", (_, _) => Task.FromResult(new TrackPage(folder.Tracks, false))),
                    "preview", images);
                Set(window, "_activeViewKey", "discover");
                fixture.Control<Grid>("TrackHeaderPanel").Visibility = Visibility.Collapsed;
                fixture.Control<Grid>("TrackListView").Visibility = Visibility.Collapsed;
                fixture.Control<Grid>("DiscoverView").Visibility = Visibility.Visible;
                Call(window, "UpdateNavIndicators");
                LayoutPreview((FrameworkElement)window.Content, 1160, 740);
                AwaitPreview(home.LoadDiscoveryAsync());
                WaitPreviewArtwork(home);
                RenderPreview((FrameworkElement)window.Content, preview, "home-navigation.png", 1160, 740);
                Call(window, "OpenMusicFolderAsync", folder.Id);
                RenderPlaybackSurface(fixture, preview, folder, images, artwork.Result!);
                Call(window, "ShowSettingsOverlay");
                fixture.Control<PanelGlass>("SettingsGlassClipHost").Connect(window);
                Call(window, "UpdateFpsPresetVisuals");
                Call(window, "RefreshLiveMemoryLabel");
                LayoutPreview((FrameworkElement)window.Content, 1160, 740);
                Render("preferences.png", 1160, 740);
                fixture.Control<ScrollViewer>("PreferencesScroll").ScrollToEnd();
                Render("cover-cache-settings.png", 1160, 740);
                fixture.Control<PanelGlass>("SettingsGlassClipHost").Disconnect();
            }
            string added = Path.Combine(nested.FullName, "03.wav");
            File.Copy(path, added);
            PumpUntil(() => folder.TrackCount == 4);
            Check(folder.Tracks.Select(t => t.Id).Distinct().Count() == 4, "a watched copy has a separate path identity");
            fixture.Control<ListBox>("UserPlaylistsList").SelectedIndex = 1;
            File.Delete(added);
            PumpUntil(() => folder.TrackCount == 3);
            Check(fixture.Control<TextBlock>("ViewCategoryBadgeText").Text == "我的歌单" &&
                  fixture.Control<ListBox>("TracksListBox").Items.Count == 1 && !folder.IsActive,
                "background rescans never replace the user's current playlist");
            library.Add(mine.Id, alternative);
            Call(window, "DisplayLocalPlaylistAsync", mine.Id);
            Check(order.Visibility == Visibility.Visible && list.Items.Cast<TrackItem>().First().Id == track.Id,
                "personal playlists initially show earlier additions first");
            var filter = fixture.Control<TextBox>("PlaylistFilterBox");
            filter.Text = track.Name;
            order.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(list.Items.Cast<TrackItem>().Single() is { Index: 2 } filtered && filtered.Id == track.Id &&
                  filter.Text == track.Name && fixture.Control<ScaleTransform>("PlaylistOrderDirection").ScaleY == -1,
                "sorting preserves the filter and assigns full-playlist row numbers");
            var persisted = AppSettingsService.DeserializeSettings(System.Text.Json.JsonSerializer.Serialize(Get(window, "_settings")));
            Check(persisted.PlaylistNewestFirst && library.Tracks(mine.Id).First().Id == track.Id,
                "the shared order survives settings serialization without rewriting saved tracks");
            Set(window, "_settings", persisted);
            library.Add(LocalLibrary.FavoritesId, alternative);
            Call(window, "RefreshLocalPlaylists");
            Call(window, "DisplayLocalPlaylistAsync", LocalLibrary.FavoritesId);
            Check(list.Items.Cast<TrackItem>().First() is { Index: 1 } first && first.Id == alternative.Id &&
                  order.Visibility == Visibility.Visible, "favorites use the same preference for newly liked songs");
            order.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Call(window, "DisplayLocalPlaylistAsync", mine.Id);
            Check(list.Items.Cast<TrackItem>().First().Id == track.Id &&
                  fixture.Control<ScaleTransform>("PlaylistOrderDirection").ScaleY == 1,
                "changing order in favorites also restores the original custom playlist order");
            Call(window, "ApplyPlaylistCover", mine, alternative);
            var updated = ((ObservableCollection<PlaylistItem>)Get(window, "_createdPlaylists")!).Single(p => p.Id == mine.Id);
            Check(updated.CoverUrl == alternative.CoverUrl && updated.IsActive && folder.CoverUrl == track.CoverUrl &&
                  fixture.Control<Button>("ChooseCoverButton").Visibility == Visibility.Visible,
                "choosing a personal playlist cover refreshes the active sidebar item independently of its folder");
            // A portable import has no path or source ID. Exercise the real matching pipeline with
            // a folder on this device and no network providers. This also covers the inactive queue path.
            Set(window, "_recentTracks", new List<TrackItem>());
            Set(window, "_checkedSongs", new Dictionary<long, DateTime>());
            Set(window, "_backgroundProbe", new SemaphoreSlim(1));
            Set(window, "_scripts", new ScriptRegistry(Path.Combine(root.FullName, "scripts")));
            var entry = new SharedSong(track.Name, track.Artists, track.Album, track.DurationMs,
                Lyrics: new SharedLyrics("[00:00.00]bound", "translated", 333));
            var imported = library.Import([new SharedPlaylist("新设备", [entry], 0)], ImportPolicy.New);
            Call(window, "RefreshLocalPlaylists");
            Call(window, "DisplayLocalPlaylistAsync", imported.Ids.Single());
            var checker = window.GetType().GetMethod("CheckSavedTrackAsync", InstanceMembers)!;
            var repair = (Task<bool>)checker.Invoke(window, [imported.Pending.Single(), CancellationToken.None, true])!;
            PumpUntil(() => repair.IsCompleted);
            Check(repair.GetAwaiter().GetResult() && library.Tracks(imported.Ids.Single()).Single().ExternalId == path &&
                library.GetLyric(track) is { OffsetMs: 333, Bound: 1 } &&
                fixture.Control<ListBox>("TracksListBox").Items.OfType<TrackItem>().Single().Source == MusicSource.Local,
                "portable import auto-matches a local file and refreshes the real playlist");
            Check(fixture.Control<TextBlock>("ViewSubtitleText").Visibility == Visibility.Collapsed,
                "the playlist heading stays free of count and duration summaries after repair");
            var missing = new SharedSong("没有这首", "某人", "", 200000);
            var second = library.Import([new SharedPlaylist("未匹配", [missing])], ImportPolicy.New);
            var checkMissing = (Task<bool>)checker.Invoke(window, [second.Pending.Single(), CancellationToken.None, true])!;
            PumpUntil(() => checkMissing.IsCompleted);
            Check(!checkMissing.GetAwaiter().GetResult() && library.Tracks(second.Ids.Single()).Single().IsUnavailable,
                "no available source leaves the unplayable song in its playlist");
            if (System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable())
            {
                var stub = new AudioProbeStub();
                using var transport = new AudioTransport();
                ((HttpClient)Get(transport, "_client")!).Dispose();
                Set(transport, "_client", new HttpClient(stub));
                Set(window, "_audioTransport", transport);
                Set(window, "_streamCache", new Dictionary<PlaybackCacheKey, (MediaStream Stream, DateTimeOffset Until)>());
                var registry = new ScriptRegistry(Path.Combine(root.FullName, "scripts"), ScriptHost.ExecuteAsync);
                Set(window, "_scripts", registry);
                var scriptPath = Path.Combine(root.FullName, "fixture.js");
                File.WriteAllText(scriptPath, """
                    module.exports = { id:'portable',name:'新音源',apiVersion:1,
                      search(q) { return [{id:'wrong',title:'没有这首 (Live)',artist:'某人',duration:200},
                                         {id:'correct',title:'没有这首',artist:'某人',duration:199}]; },
                      getMediaSource() { return 'https://example.org/sample.flac'; }
                    };
                    """);
                var addSource = registry.ImportAsync(scriptPath, CancellationToken.None);
                PumpUntil(() => addSource.IsCompleted);
                addSource.GetAwaiter().GetResult();
                var replace = (Task<bool>)checker.Invoke(window, [second.Pending.Single(), CancellationToken.None, false])!;
                PumpUntil(() => replace.IsCompleted);
                Check(replace.GetAwaiter().GetResult() && stub.Requests == 1 &&
                      library.Tracks(second.Ids.Single()).Single() is { ProviderId: "portable", ItemId: "correct", IsUnavailable: false },
                    "passive repair runs the JS catalogue, rejects Live, probes a short range and persists the new source");
                var albumSongs = new List<TrackItem> { track, missing.ToTrack() };
                Call(window, "DisplayAlbum", new AlbumResult(new AlbumChoice("mid", "混合专辑", "林间"), albumSongs));
                fixture.Control<Button>("AddAlbumButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var mixedId = library.Create("整张专辑");
                var destination = library.Playlists().Single(p => p.Id == mixedId);
                Call(window, "AddToPlaylistTarget_Click", new Button { Tag = destination }, new RoutedEventArgs());
                PumpUntil(() => ((HashSet<long>)Get(window, "_matchingImports")!).Count == 0);
                var mixed = library.Tracks(mixedId);
                Check(mixed.Count == 2 && mixed[0].ExternalId == path &&
                      mixed[1] is { ProviderId: "portable", ItemId: "correct", IsUnavailable: false } &&
                      registry.FindCatalogue("tx") == null, "adding a whole QQ album matches local and enabled JS tracks in order without a QQ resolver");
                Call(window, "ResetSourcePage");
                CheckBatchRepairs(window, library, registry, stub, root.FullName);
                Set(window, "_audioTransport", null);
            }
            Set(window, "_scripts", null);
            folder.Dispose();
            library.RemoveFolder(folderId);
            Check(library.Folders().Count == 0 && File.Exists(path) && library.Contains(mine.Id, saved) &&
                  LocalMusic.Resolve(saved, key).Url == path, "unregister keeps both the audio and the saved playlist playable");
            File.Delete(path);
            Check(LocalMusic.Resolve(saved, key) is { Url: null, Error: not null }, "missing local files fail without a network fallback");
            Console.WriteLine("PASS local folders: recursive scan, metadata, artwork, LRC, native decode/seek, add, like, restore, watch and unregister");
        }
        finally
        {
            foreach (var folder in folders) folder.Dispose();
            AsyncImage.CacheService = null;
            Set(window, "_imageCache", null!);
            root.Delete(recursive: true);
        }
    }

    private static void CheckPlaylistClearance(WindowFixture fixture, ListBox list, IReadOnlyList<TrackItem> songs, Action? preview = null)
    {
        var original = list.ItemsSource;
        var root = (FrameworkElement)fixture.Window.Content;
        var bar = fixture.Control<Grid>("TopPlayerBarHost");
        var tracks = Enumerable.Range(1, 80).Select(index =>
        {
            var song = songs[(index - 1) % songs.Count];
            return new TrackItem
            {
                Id = index, Index = index, Name = song.Name, Artists = song.Artists, Album = song.Album,
                CoverUrl = song.CoverUrl, Source = song.Source, DurationMs = song.DurationMs, IsPlaying = index == 79
            };
        }).ToArray();
        try
        {
            // Measure the settled viewport, after the standard page and list entrance animations.
            var pageOffset = fixture.Control<TranslateTransform>("ContentSwitchTranslate");
            var listOffset = fixture.Control<TranslateTransform>("TracksListTranslate");
            list.ItemsSource = tracks;
            foreach (var (width, height) in new[] { (1160, 740), (920, 600) })
            {
                LayoutPreview(root, width, height);
                list.ScrollIntoView(tracks[^1]);
                PumpPreview();
                PumpUntil(() => Math.Abs(pageOffset.Y) + Math.Abs(listOffset.Y) < 0.05);
                LayoutPreview(root, width, height);
                var end = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(tracks.Length - 1);
                var bottom = end.TranslatePoint(new Point(0, end.ActualHeight), root).Y;
                double gap = bar.TranslatePoint(new Point(), root).Y - bottom;
                Check(end.ActualHeight > 0 && gap is >= 10 and < 20 &&
                      bottom <= list.TranslatePoint(new Point(0, list.ActualHeight), root).Y + 1,
                    $"last track clears the floating player in {width}x{height} (gap {gap})");
            }
            preview?.Invoke();
        }
        finally
        {
            list.ItemsSource = original;
            LayoutPreview(root, 1160, 740);
        }
    }

    private static void CheckLocalDecode(TrackItem track, string path)
    {
        Check(Bass.Init(0), "initialize BASS without an output device");
        try
        {
            var decoder = typeof(BassGaplessEngine).GetMethod("CreateDecodeStream",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            int handle = (int)decoder.Invoke(null, [track, path, true, 0d, Errors.OK, CancellationToken.None, null])!;
            Check(handle != 0, $"open native local audio: {Bass.LastError}");
            try
            {
                var pcm = new float[256];
                Check(Bass.ChannelSetPosition(handle, Bass.ChannelSeconds2Bytes(handle, 3)) &&
                      Bass.ChannelGetData(handle, pcm, pcm.Length * sizeof(float)) > 0 && pcm.Any(v => v != 0),
                    "native playback decodes samples after seeking");
            }
            finally { Bass.StreamFree(handle); }
        }
        finally { Bass.Free(); }
    }

    private static void WriteSong(string path, int seconds, string? title = null, string? artist = null, string? album = null)
    {
        const int hz = 8000;
        int samples = seconds * hz;
        using (var wav = new BinaryWriter(File.Create(path)))
        {
            wav.Write("RIFF"u8); wav.Write(36 + samples * 2); wav.Write("WAVEfmt "u8); wav.Write(16);
            wav.Write((short)1); wav.Write((short)1); wav.Write(hz); wav.Write(hz * 2);
            wav.Write((short)2); wav.Write((short)16); wav.Write("data"u8); wav.Write(samples * 2);
            for (int i = 0; i < samples; ++i) wav.Write((short)(300 * Math.Sin(i * 0.2)));
        }
        if (title == null) return;
        using var audio = TagLib.File.Create(path);
        audio.Tag.Title = title;
        audio.Tag.Performers = [artist!];
        audio.Tag.Album = album;
        audio.Save();
    }

    private static void WriteTestCover(string directory, bool sunset = false)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(sunset ? Color.FromRgb(144, 70, 104) : Color.FromRgb(44, 100, 132),
                Color.FromRgb(253, 220, 163), 90), null, new Rect(0, 0, 480, 480));
            dc.DrawEllipse(Brushes.BlanchedAlmond, null, sunset ? new Point(134, 255) : new Point(300, 190), 76, 76);
            dc.DrawGeometry(sunset ? Brushes.IndianRed : Brushes.CadetBlue, null, Geometry.Parse("M0,248 Q95,206 255,273 T480,272 V480 H0 Z"));
            dc.DrawGeometry(sunset ? Brushes.DarkSlateBlue : Brushes.DarkSlateGray, null, Geometry.Parse("M0,358 Q124,397 270,317 T480,287 V480 H0 Z"));
        }
        var bitmap = new RenderTargetBitmap(480, 480, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(directory, "cover.png"));
        png.Save(file);
    }
}
