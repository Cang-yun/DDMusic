using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;
using Microsoft.Win32;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly BilibiliApiClient _bilibili = new();
    private readonly ScriptRegistry _scripts = new();
    private readonly LocalLibrary _library = new();
    private readonly LyricsMatcher _lyricsMatcher = new();
    private readonly AudioTransport _audioTransport = new();
    private readonly HashSet<(string Provider, string Item)> _favorites = [];
    private readonly Dictionary<PlaybackCacheKey, (MediaStream Stream, DateTimeOffset Until)> _streamCache = [];
    private UserProfile _biliProfile = new();
    private CancellationTokenSource? _sourcePageCts;
    private Func<int, CancellationToken, Task<TrackPage>>? _loadSourcePage;
    private int _sourcePage;
    private long _localPlaylistId;
    private bool _loadingPage, _hasMoreTracks;
    private HashSet<(string, string)>? _sourceIds;

    private IMusicProvider? FindSource(string providerId) =>
        providerId == MediaIdentity.Local ? null : providerId == MediaIdentity.Bilibili ? _bilibili : _scripts?.Find(providerId);

    private void RefreshSourceButton()
    {
        if (FindSource(_settings.BrowseProvider) is not { CanSearch: true } source)
        {
            source = _bilibili;
            if (ScriptRegistry.CatalogueIds().Contains(_settings.BrowseProvider) &&
                _scripts.Providers().FirstOrDefault(p => p.CataloguePlatform is not null and not "qs") is { } alternative)
                source = alternative;
            _settings.BrowseProvider = source.Id;
        }
        SearchSourceText.Text = source.Name;
        SourcePickerBtn.ToolTip = $"搜索音源 · {source.Name}";
        SearchPlaceholder.Text = source switch
        {
            { Id: MediaIdentity.Bilibili } => "搜索视频或 BV 号",
            ScriptMusicProvider { CataloguePlatform: "qs" } => "歌曲链接或 ID",
            _ => "搜索歌曲"
        };
        RefreshHomeSource();
    }

    private void SourcePicker_Click(object sender, RoutedEventArgs e)
    {
        SearchSuggestPopup.IsOpen = false;
        var menu = NewMenu(SearchBarBorder, Math.Max(212, SearchBarBorder.ActualWidth));
        MenuHeading(menu, "搜索音源");
        var providers = _scripts.Providers().ToArray();
        foreach (var source in new IMusicProvider[] { _bilibili }.Concat(providers.Where(p => p.CanSearch && p.CataloguePlatform == null)))
        {
            MenuAction(menu, source.Name, () => SelectSearchSourceAsync(source, repeatSearch: true),
                isSelected: _settings.BrowseProvider == source.Id);
        }

        var platforms = _scripts.EnabledLxPlatforms().ToArray();
        if (platforms.Length > 0 && _scripts.ActiveLxResolver is { } resolver)
        {
            MenuDivider(menu);
            MenuHeading(menu, resolver.Name);
            AddLxPlatformChoices(menu, platforms);
        }

        var playlistSources = providers.Where(p => p.CanLoadPlaylist).ToArray();
        if (playlistSources.Length != 0)
        {
            MenuDivider(menu);
            MenuHeading(menu, "插件歌单");
            foreach (var provider in playlistSources)
                MenuAction(menu, $"打开 {provider.Name} 歌单…", () => OpenPluginPlaylistAsync(provider));
        }
        MenuDivider(menu);
        MenuAction(menu, "搜索专辑…", () => OpenAlbumAsync(null));
        MenuDivider(menu);
        MenuAction(menu, "管理 JS 音源…", () => { OpenSourceSettings(fromPreferences: false); return Task.CompletedTask; });
        ShowMenu(menu);
    }

    private void AddLxPlatformChoices(Panel menu, IEnumerable<string> platforms, bool fromSettings = false)
    {
        foreach (string platform in platforms)
        {
            string name = ScriptRegistry.PlatformName(platform);
            if (_scripts.FindCatalogue(platform) is not { } source)
            {
                MenuAction(menu, name + "（仅取链）", () => Task.CompletedTask, isEnabled: false);
                continue;
            }
            MenuAction(menu, platform == "qs" ? name + "（链接）" : name, async () =>
            {
                if (fromSettings) CloseSettingsPanel();
                await SelectSearchSourceAsync(source, repeatSearch: !fromSettings && platform != "qs");
            }, isSelected: source.Id == _settings.BrowseProvider);
        }
    }

    private async Task SelectSearchSourceAsync(IMusicProvider source, bool repeatSearch)
    {
        bool changed = _settings.BrowseProvider != source.Id;
        if (changed)
        {
            _settings.BrowseProvider = source.Id;
            AppSettingsService.Save(_settings);
            await RefreshSelectedSourceAsync(repeatSearch);
        }
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private Task RefreshSelectedSourceAsync(bool repeatSearch)
    {
        RefreshSourceButton();
        // Switching sources on Discover keeps the selected topic, even with an old search in the box.
        return repeatSearch && _activeViewKey != "discover" && !string.IsNullOrWhiteSpace(SearchBox.Text)
            ? ExecuteSearchAsync()
            : LoadDiscoverAsync();
    }

    private async Task OpenPluginPlaylistAsync(IMusicProvider provider, bool closeSettings = false)
    {
        if (Prompt($"打开 {provider.Name} 歌单", "歌单链接或编号") is { } id)
        {
            if (closeSettings) CloseSettingsPanel();
            await OpenSourcePageAsync($"playlist_{provider.Id}_{id}", "插件歌单",
                (page, ct) => provider.LoadPlaylistAsync(id, page, ct), provider.Name);
        }
    }

    private async Task ExecuteSearchKeywordAsync(string query)
    {
        if (FindSource(_settings.BrowseProvider) is not { CanSearch: true } provider)
        {
            ShowToast("当前音源没有提供搜索");
            return;
        }
        await OpenSourcePageAsync($"search_{provider.Id}_{query}", query,
            (page, ct) => provider.SearchAsync(query, page, ct), $"来自 {provider.Name}");
    }

    private async Task OpenSourcePageAsync(string key, string title, Func<int, CancellationToken, Task<TrackPage>> load,
        string? sourceLabel = null)
    {
        ResetSourcePage();
        _localPlaylistId = 0;
        _activeViewKey = key;
        _loadSourcePage = load;
        _sourcePageCts = new CancellationTokenSource();
        ShowTrackView(title, sourceLabel ?? "");
        ReplaceCurrentTracks([]);
        HeroActionRow.Visibility = Visibility.Collapsed;
        UpdateNavIndicators();
        _sourceIds = [];
        await LoadSourcePageAsync();
    }

    private void ResetSourcePage()
    {
        _detailHistory?.Clear();
        ClearTrackView();
    }

    private void ClearTrackView()
    {
        if (_globalSmoothScrolls is { Count: > 0 } && FindDescendant<ScrollViewer>(TracksListBox) is { } scroll)
            _globalSmoothScrolls.Remove(scroll);
        _playlistCheck?.Cancel();
        _filterCts?.Cancel();
        _sourcePageCts?.Cancel();
        _sourcePageCts?.Dispose();
        _sourcePageCts = null;
        _loadSourcePage = null;
        _sourcePage = 0;
        _loadingPage = _hasMoreTracks = false;
        _sourceIds = null;
        _detailRequest?.Cancel();
        _detailRequest = null;
        _detail = null;
        if (DetailBackButton != null) DetailBackButton.Visibility = Visibility.Collapsed;
        if (AddAlbumButton != null) AddAlbumButton.Visibility = Visibility.Collapsed;
        EndSelection();
        if (LocalPlaylistActionsBtn != null) LocalPlaylistActionsBtn.Visibility = Visibility.Collapsed;
    }

    private void BindSourceScrolling() =>
        LoadOnScroll(TracksListBox, () => _hasMoreTracks ? LoadSourcePageAsync() : Task.CompletedTask);

    // Only downward movement can trigger a request. An extent change from appending rows cannot.
    private static void LoadOnScroll(ListBox list, Func<Task> more)
    {
        static bool AtEnd(ScrollViewer viewer) =>
            viewer.ViewportHeight > 0 && viewer.ScrollableHeight - viewer.VerticalOffset < 0.5;
        list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(async (_, e) =>
        {
            if (e.VerticalChange <= 0 || e.OriginalSource is not ScrollViewer viewer || !AtEnd(viewer)) return;
            // WPF can pin the viewport to the new end when the virtualized list grows.
            if (e.ExtentHeightChange > 0)
            {
                if (Math.Abs(e.VerticalChange - e.ExtentHeightChange) < 0.5)
                    viewer.ScrollToVerticalOffset(e.VerticalOffset - e.VerticalChange);
                return;
            }
            if (e.ViewportHeightChange == 0) await more();
        }));
        // At the end there is no ScrollChanged event on retry or when the first batch fits.
        // The main window's smooth scrolling handler may already have handled the wheel.
        list.AddHandler(Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler(async (_, e) =>
        {
            if (e.Delta < 0 && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) &&
                FindDescendant<ScrollViewer>(list) is { } viewer && AtEnd(viewer))
                await more();
        }), handledEventsToo: true);
    }

    private async Task LoadSourcePageAsync()
    {
        if (_loadingPage || _loadSourcePage == null || _sourcePageCts == null || _sourceIds == null) return;
        var ct = _sourcePageCts.Token;
        int page = _sourcePage + 1;
        _loadingPage = true;
        int loading = page == 1 ? BeginLoading("正在加载曲目…") : -1;
        try
        {
            var result = await _loadSourcePage(page, ct);
            ct.ThrowIfCancellationRequested();
            var tracks = result.Tracks.Where(t => _sourceIds.Add((t.ProviderId, t.ItemId))).ToList();
            _sourcePage = page;
            _hasMoreTracks = tracks.Count > 0 && result.HasMore &&
                (result.TotalPages == null || page < result.TotalPages);
            if (page == 1)
            {
                bool isSearch = _activeViewKey.StartsWith("search_", StringComparison.Ordinal);
                if (!isSearch && !string.IsNullOrWhiteSpace(result.Title)) ViewTitleText.Text = result.Title;
                if (tracks.Count == 0)
                    ViewSubtitleText.Text = isSearch ? $"{ViewSubtitleText.Text} · 暂无结果" : "暂无结果";
                ReplaceCurrentTracks(tracks, animateReveal: true);
                HeroActionRow.Visibility = tracks.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
            else if (tracks.Count > 0) AppendSourceTracks(tracks);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!ct.IsCancellationRequested) ShowToast(page == 1 ? error.Message : "加载失败，向下滚动重试");
        }
        finally
        {
            if (loading >= 0) EndLoading(loading);
            if (!ct.IsCancellationRequested) _loadingPage = false;
        }
    }

    private void AppendSourceTracks(List<TrackItem> tracks)
    {
        // Keep the bound collection alive so WPF retains the scroll offset, selection and containers.
        var rows = (ObservableCollection<TrackItem>)TracksListBox.ItemsSource;
        bool filtered = !ReferenceEquals(_currentTracks, _allTracksInView);
        string keyword = PlaylistFilterBox.Text.Trim();
        SyncLikedFlags(tracks);
        SyncPlayingFlags(tracks);
        foreach (var song in tracks)
        {
            song.Index = _allTracksInView.Count + 1;
            _allTracksInView.Add(song);
            if (filtered)
            {
                if (!MatchesFilter(song, keyword)) continue;
                _currentTracks.Add(song);
            }
            rows.Add(song);
        }
        UpdateSelectionActions();
    }

    private void RefreshLocalPlaylists()
    {
        var playlists = _library.Playlists();
        _createdPlaylists.Clear();
        foreach (var playlist in playlists)
        {
            playlist.IsActive = playlist.Id == _localPlaylistId;
            _createdPlaylists.Add(playlist);
        }
        CreatedCountText.Text = playlists.Count.ToString();
        _favorites.Clear();
        _favorites.UnionWith(_library.FavoriteKeys());
    }

    private Task OpenPlaylistAsync(PlaylistItem playlist)
    {
        if (playlist is MusicFolder folder) return OpenMusicFolderAsync(folder.Id);
        ResetSourcePage();
        return DisplayLocalPlaylistAsync(playlist.Id);
    }

    private Task DisplayLocalPlaylistAsync(long id)
    {
        var playlist = _createdPlaylists.FirstOrDefault(entry => entry.Id == id);
        if (playlist == null) return LoadDiscoverAsync();
        SetSidebarDrawerOpen(false);
        _localPlaylistId = id;
        _activeViewKey = $"local_{id}";
        var tracks = _library.Tracks(id);
        ShowTrackView(playlist.Name, "", FindPlaylistCover(playlist, tracks));
        LocalPlaylistActionsBtn.Visibility = Visibility.Visible;
        ReplaceCurrentTracks(tracks);
        UpdateNavIndicators();
        if (IsLoaded && _libraryLifetime != null) _ = CheckOpenedPlaylistAsync(id, tracks);
        return Task.CompletedTask;
    }

    private async void CreatePlaylist_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool importRequested = false;
            bool fromPopup = ReferenceEquals(sender, NewPlaylistInPopupBtn);
            var selection = fromPopup ? _pendingAddTracks : null;
            var name = PlayerDialog.Prompt(this, "新建歌单", "歌单名称",
                fromPopup ? _detail?.Title ?? "" : "",
                alternate: ("导入", () => importRequested = true));
            if (importRequested)
            {
                if (ReferenceEquals(sender, NewPlaylistInPopupBtn))
                {
                    AddToPlaylistPopup.IsOpen = false;
                    _pendingAddTracks = null;
                }
                await ImportPlaylistsAsync();
                return;
            }
            if (name == null) return;
            if (selection != null)
            {
                AddToPlaylistPopup.IsOpen = false;
                _pendingAddTracks = null;
                await AddTracksAsync(null, name, selection);
                return;
            }
            long id = _library.Create(name);
            RefreshLocalPlaylists();
            await OpenPlaylistAsync(_createdPlaylists.First(p => p.Id == id));
        }
        catch (Exception error) { ShowToast(error.Message); }
    }

    private void LocalPlaylistActions_Click(object sender, RoutedEventArgs e)
    {
        if (_musicFolders.FirstOrDefault(folder => folder.ViewKey == _activeViewKey) is { } folder)
        {
            ShowFolderActions((FrameworkElement)sender, folder);
            return;
        }
        long id = _localPlaylistId;
        if (id < LocalLibrary.FavoritesId) return;
        var menu = NewMenu((FrameworkElement)sender);
        MenuAction(menu, "更换封面…", ChoosePlaylistCoverAsync);
        AddPlaylistTools(menu, id);
        if (id == LocalLibrary.FavoritesId)
        {
            ShowMenu(menu);
            return;
        }
        MenuDivider(menu);
        MenuAction(menu, "重命名…", async () =>
        {
            if (Prompt("重命名歌单", "歌单名称", ViewTitleText.Text) is not { } name) return;
            _library.Rename(id, name);
            RefreshLocalPlaylists();
            await DisplayLocalPlaylistAsync(id);
        });
        MenuAction(menu, "删除歌单…", async () =>
        {
            if (!PlayerDialog.Confirm(this, "删除歌单", $"删除歌单「{ViewTitleText.Text}」？", "删除")) return;
            _library.Delete(id);
            RefreshLocalPlaylists();
            await LoadDiscoverAsync();
        });
        ShowMenu(menu);
    }

    private void RowAddToPlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: TrackItem track } anchor)
            OpenAddToPlaylist(anchor, _batchMode && IsPicked(track) ? PickedTracks() : [track]);
    }

    private void BigAddToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement anchor && (_player.CurrentTrack ?? _pendingResumeTrack) is { } track)
            OpenAddToPlaylist(anchor, [track]);
    }

    private void OpenAddToPlaylist(FrameworkElement anchor, List<TrackItem> tracks)
    {
        if (tracks.Count == 0) return;
        ActionPopup.IsOpen = false;
        _pendingAddTracks = tracks;
        AddToPlaylistSongText.Text = tracks.Count == 1 ? tracks[0].Name : $"已选 {tracks.Count} 首";
        AddToPlaylistList.ItemsSource = _createdPlaylists;
        AddToPlaylistEmptyText.Visibility = Visibility.Collapsed;
        AddToPlaylistPopup.PlacementTarget = anchor;
        AddToPlaylistPopup.Placement = ReferenceEquals(anchor, BigAddToPlaylistBtn) ? PlacementMode.Top : PlacementMode.Bottom;
        AddToPlaylistPopup.IsOpen = true;
    }

    private async void AddToPlaylistTarget_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: PlaylistItem playlist } || _pendingAddTracks is not { } tracks) return;
        _pendingAddTracks = null;
        AddToPlaylistPopup.IsOpen = false;
        try { await AddTracksAsync(playlist.Id, playlist.Name, tracks); }
        catch (Exception error) { ShowToast(error.Message); }
    }

    private async Task<TrackItem?> CanonicalTrackAsync(TrackItem track, CancellationToken ct = default)
    {
        if (track.Source != MusicSource.Bilibili || track.BilibiliCid > 0) return track;
        // The queue can resolve the saved BV and page later, even when details are temporarily unavailable.
        try
        {
            var parts = await _bilibili.GetPartsAsync(track.ExternalId, ct);
            return parts.FirstOrDefault(part => part.BilibiliPage == track.BilibiliPage) ?? track;
        }
        catch (Exception error) when (error is System.Net.Http.HttpRequestException or InvalidOperationException or OperationCanceledException)
        {
            return track;
        }
    }

    private async Task LibraryChangedAsync(long affected)
    {
        RefreshLocalPlaylists();
        SyncLikedFlags(_allTracksInView);
        if (_player.CurrentTrack is { } current) SyncLikedFlags([current]);
        UpdateBigLikeVisual(_player.CurrentTrack);
        if (_localPlaylistId == affected) await DisplayLocalPlaylistAsync(affected);
    }

    private async void RowLikeBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: TrackItem track }) await ToggleLocalLikeAsync(track);
    }

    private async void BigLikeBtn_Click(object sender, RoutedEventArgs e)
    {
        if ((_player.CurrentTrack ?? _pendingResumeTrack) is { } track) await ToggleLocalLikeAsync(track);
    }

    private async Task ToggleLocalLikeAsync(TrackItem track)
    {
        try
        {
            bool liked = _favorites.Contains((track.ProviderId, track.ItemId));
            if (liked) _library.Remove(LocalLibrary.FavoritesId, track);
            else if (track.ProviderId == SongIdentity.Pending)
            {
                await AddTracksAsync(LocalLibrary.FavoritesId, "我喜欢", [track]);
                return;
            }
            else _library.Add(LocalLibrary.FavoritesId, track);
            track.IsLiked = !liked;
            await LibraryChangedAsync(LocalLibrary.FavoritesId);
        }
        catch (Exception error) { ShowToast(error.Message); }
    }

    private void TrackSourcesMenu_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { Tag: TrackItem track } anchor) return;
        var menu = NewMenu(anchor);
        if (track.Source == MusicSource.Bilibili)
        {
            MenuAction(menu, "查看合集", () => OpenBilibiliCollectionAsync(track));
            MenuAction(menu, "查看视频分 P", () => OpenBilibiliCollectionAsync(track, partsOnly: true));
        }
        else if (!string.IsNullOrWhiteSpace(track.Album))
            MenuAction(menu, "查看专辑…", () => OpenAlbumAsync(track));
        if (_localPlaylistId > LocalLibrary.FavoritesId)
        {
            long id = _localPlaylistId;
            MenuAction(menu, "上移一位", async () =>
            {
                if (_library.Move(id, track, -1)) await LibraryChangedAsync(id);
            });
            MenuAction(menu, "下移一位", async () =>
            {
                if (_library.Move(id, track, 1)) await LibraryChangedAsync(id);
            });
            MenuAction(menu, "从本歌单移除", async () =>
            {
                _library.Remove(id, track);
                await LibraryChangedAsync(id);
            });
        }
        if (_localPlaylistId > 0 || _detail is { IsBilibili: false })
            MenuAction(menu, "重新匹配音源…", () => OpenRepairAsync([track]));
        MenuAction(menu, "切换歌词源…", () => SelectLyricsAsync(track));
        MenuAction(menu, "导入此曲歌词…", () => ImportLyricsAsync(track));
        ShowMenu(menu);
    }

    private async void BilibiliLogin_Click(object sender, RoutedEventArgs e) => await OpenAccountActionAsync();


    private async Task OpenAccountActionAsync()
    {
        try
        {
            if (_biliProfile.IsLoggedIn)
            {
                if (!PlayerDialog.Confirm(this, "退出 B 站账号", "退出当前账号？", "退出")) return;
                _bilibili.Logout();
                SourceChanged(_bilibili.Id);
                await RefreshBilibiliProfileAsync();
                return;
            }
            if (_loginTcs != null) return;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _loginTcs = tcs;
            _loginCts = new CancellationTokenSource();
            LoginTitleText.Text = "扫码登录 B 站";
            LoginHintText.Text = "打开哔哩哔哩 App 扫一扫";
            LoginOverlay.Visibility = Visibility.Visible;
            AnimateModal(LoginOverlay, LoginCard, LoginCardTranslate, opening: true);
            LoginOverlay.Focus();
            _ = RunLoginLoopAsync(_loginCts.Token);
            try
            {
                if (await tcs.Task)
                {
                    SourceChanged(_bilibili.Id);
                    await RefreshBilibiliProfileAsync();
                    ShowToast(_biliProfile.IsLoggedIn ? "B 站登录成功" : "已保存会话，请确认 B 站账号状态");
                }
            }
            finally
            {
                _loginCts?.Cancel();
                _loginCts?.Dispose();
                _loginCts = null;
                _loginTcs = null;
                AnimateModal(LoginOverlay, LoginCard, LoginCardTranslate, opening: false, () =>
                {
                    if (_loginTcs == null) LoginOverlay.Visibility = Visibility.Collapsed;
                });
            }
        }
        catch (Exception error) { ShowToast(error.Message); }
    }

    private async Task RunLoginLoopAsync(CancellationToken ct)
    {
        try
        {
            LoginQrImage.Source = null;
            LoginStatusText.Text = "正在获取二维码…";
            var (key, url) = await _bilibili.CreateQrAsync(ct);
            ct.ThrowIfCancellationRequested();
            LoginQrImage.Source = QrCodeRenderer.FromText(url);
            LoginStatusText.Text = "等待扫码";
            while (true)
            {
                await Task.Delay(1600, ct);
                int code = await _bilibili.PollQrAsync(key, ct);
                ct.ThrowIfCancellationRequested();
                if (code == 0) { FinishLogin(true); return; }
                if (code == 86038) { LoginStatusText.Text = "二维码已过期，请刷新"; return; }
                LoginStatusText.Text = code == 86090 ? "已扫码，请在手机上确认" : "等待扫码";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!ct.IsCancellationRequested) LoginStatusText.Text = error.Message;
        }
    }

    private async Task RefreshBilibiliProfileAsync()
    {
        _biliProfile = await _bilibili.GetProfileAsync(CancellationToken.None);
        UpdateBilibiliAccount();
        if (_biliProfile.IsLoggedIn && _biliProfile.AvatarUrl.Length > 0)
            await LoadUserAvatarAsync(_biliProfile.AvatarUrl);
        else UserAvatarBrush.ImageSource = null;
    }

    private void UpdateBilibiliAccount()
    {
        bool loggedIn = _biliProfile.IsLoggedIn;
        UserNameText.Text = !loggedIn ? "登录"
            : string.IsNullOrWhiteSpace(_biliProfile.Nickname) ? "已登录" : _biliProfile.Nickname;
        SettingsBiliLoginBtn.Content = loggedIn ? "退出登录" : "扫码登录";
        SettingsBiliLoginBtn.ToolTip = loggedIn ? UserNameText.Text : _bilibili.HasSession ? "会话已失效，请扫码" : null;
    }

    private async Task<List<LyricLine>> FindLyricsAsync(TrackItem track, CancellationToken ct)
    {
        if (track.ProviderId.Length == 0 || track.ItemId.Length == 0) return [];
        try
        {
            var saved = _library.GetLyric(track);
            var lyric = saved?.Value;
            if (track.Source == MusicSource.Local && saved?.Bound != 1 &&
                (lyric == null || lyric.Source == "本地 LRC") && await LocalMusic.SidecarAsync(track, ct) is { } sidecar)
            {
                ct.ThrowIfCancellationRequested();
                if (sidecar != lyric) _library.SaveLyric(track, sidecar, 0, false);
                saved = _library.GetLyric(track);
                lyric = saved?.Value ?? sidecar;
            }
            if (lyric == null || (saved?.Bound == 0 && !LyricsMatcher.IsUsable(lyric)))
            {
                lyric = await _lyricsMatcher.FindAsync(track, PlaybackProvider(track),
                    _lyricsMatcher.Sources(_scripts), ct);
                ct.ThrowIfCancellationRequested();
                if (lyric != null)
                {
                    _library.SaveLyric(track, lyric, 0, false);
                    saved = _library.GetLyric(track);
                    lyric = saved?.Value ?? lyric;
                }
            }
            return ParseLyric(lyric, saved?.OffsetMs ?? 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return []; }
        catch (Exception error)
        {
            DiagnosticLogger.Warn("Lyrics", error.GetType().Name);
            return [];
        }
    }

    private static List<LyricLine> ParseLyric(LyricText? lyric, int offset)
    {
        var lines = LrcParser.Parse(lyric?.Lyric, lyric?.Translation);
        foreach (var line in lines) line.Time = TimeSpan.FromMilliseconds(Math.Max(0, line.Time.TotalMilliseconds + offset));
        return lines;
    }

    private async Task SelectLyricsAsync(TrackItem track)
    {
        var picker = new LyricPicker(_lyricsMatcher, _lyricsMatcher.Sources(_scripts),
            LyricsMatcher.Query(track), _library.GetLyric(track)?.Value?.Source);
        var dialog = new PlayerDialog("切换歌词源", 674, 516) { Owner = this };
        dialog.SetBody(picker);
        LyricText? selected = null;
        picker.Accepted += lyric => { selected = lyric; dialog.DialogResult = true; };
        dialog.Closed += (_, _) => picker.Cancel();
        if (dialog.ShowDialog() != true || selected == null) return;
        _library.SaveLyric(track, selected, 0, true);
        await RefreshLyricsIfCurrentAsync(track);
        ShowToast($"已使用{selected.Source}歌词");
    }

    private async Task RematchLyricsAsync(TrackItem track)
    {
        var previous = _library.GetLyric(track);
        ShowToast("正在重新匹配歌词…");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var lyric = await _lyricsMatcher.FindAsync(track, PlaybackProvider(track),
            _lyricsMatcher.Sources(_scripts), timeout.Token, force: true);
        if (lyric == null) { ShowToast("未找到更合适的同步歌词"); return; }
        // A manual selection made during a network request always wins.
        var saved = _library.GetLyric(track);
        if (saved?.Bound == 1 && (previous?.Bound != 1 || saved.Text != previous.Text || saved.OffsetMs != previous.OffsetMs)) return;
        _library.SaveLyric(track, lyric, 0, false, replaceBinding: true);
        await RefreshLyricsIfCurrentAsync(track);
        ShowToast($"已自动匹配 · {lyric.Source}");
    }

    private Task RefreshLyricsIfCurrentAsync(TrackItem track)
    {
        var current = _pendingResumeTrack ?? _player.CurrentTrack;
        return current?.ProviderId == track.ProviderId && current.ItemId == track.ItemId
            ? LoadLyricsAsync(track, _playTrackCts?.Token ?? CancellationToken.None) : Task.CompletedTask;
    }

    private async void ChooseLyrics_Click(object sender, RoutedEventArgs e)
    {
        if ((_pendingResumeTrack ?? _player.CurrentTrack) is not { } track) return;
        try { await SelectLyricsAsync(track); }
        catch (Exception error) { ShowToast(error.Message); }
    }

    private async Task ImportLyricsAsync(TrackItem track)
    {
        var dialog = new OpenFileDialog { Filter = "LRC 歌词 (*.lrc)|*.lrc" };
        if (dialog.ShowDialog(this) != true) return;
        if (new FileInfo(dialog.FileName).Length > 1024 * 1024) throw new InvalidDataException("歌词文件超过 1 MB");
        var lyric = new LyricText(await File.ReadAllTextAsync(dialog.FileName), Source: "本地 LRC");
        if (LrcParser.Parse(lyric.Lyric).Count == 0) throw new InvalidDataException("未找到有效的歌词时间戳");
        _library.SaveLyric(track, lyric, 0, true);
        await RefreshLyricsIfCurrentAsync(track);
        ShowToast("歌词已绑定");
    }

    private void LyricsActions_Click(object sender, RoutedEventArgs e)
    {
        if ((_player.CurrentTrack ?? _pendingResumeTrack) is not { } track) return;
        var menu = NewMenu((FrameworkElement)sender);
        var current = _library.GetLyric(track);
        if (current?.Value?.Source is { Length: > 0 } source)
            MenuHeading(menu, $"当前歌词 · {source}");
        MenuAction(menu, "切换歌词源…", () => SelectLyricsAsync(track));
        MenuAction(menu, "重新自动匹配", () => RematchLyricsAsync(track));
        MenuDivider(menu);
        MenuAction(menu, "导入 LRC…", () => ImportLyricsAsync(track));
        MenuAction(menu, "调整歌词偏移…", async () =>
        {
            if (_library.GetLyric(track) is not { Value: { } lyric } saved) return;
            string? input = Prompt("调整歌词偏移", "毫秒，正数延后显示", saved.OffsetMs.ToString());
            if (input == null) return;
            if (!int.TryParse(input, out int offset) || offset is < -120000 or > 120000)
                throw new InvalidDataException("请输入 -120000 至 120000 之间的毫秒数");
            _library.SaveLyric(track, lyric, offset, true);
            await RefreshLyricsIfCurrentAsync(track);
        }, isEnabled: current != null);
        ShowMenu(menu);
    }

    private Panel NewMenu(FrameworkElement anchor, double width = 228)
    {
        ActionPopup.IsOpen = false;
        ActionPopup.PlacementTarget = anchor;
        ActionPopupSurface.Width = width;
        ActionPopupItems.Children.Clear();
        return ActionPopupItems;
    }

    private void ShowMenu(Panel menu)
    {
        ActionPopup.IsOpen = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (ActionPopup.IsOpen)
                menu.Children.OfType<Button>().FirstOrDefault(button => button.IsEnabled)?.Focus();
        });
    }

    private void ActionPopup_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ActionPopup.IsOpen = false;
            ActionPopup.PlacementTarget?.Focus();
        }
        else if (e.Key is Key.Up or Key.Down && Keyboard.FocusedElement is UIElement item)
        {
            e.Handled = item.MoveFocus(new TraversalRequest(e.Key == Key.Up ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next));
        }
    }

    private static TextBlock MenuHeading(Panel menu, string text)
    {
        var heading = new TextBlock
        {
            Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(9, 5, 9, 4),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextSecondary");
        menu.Children.Add(heading);
        return heading;
    }

    private static void MenuDivider(Panel menu)
    {
        var divider = new Border { Height = 1, Margin = new Thickness(5, 4, 5, 4) };
        divider.SetResourceReference(Border.BackgroundProperty, "ThemeBorderBrush");
        menu.Children.Add(divider);
    }

    private void MenuAction(Panel menu, string text, Func<Task> action, bool isSelected = false, bool isEnabled = true)
    {
        var label = new TextBlock { Text = text, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        label.SetResourceReference(TextBlock.ForegroundProperty, isSelected ? "ThemeAccentBrush" : "ThemeTextPrimary");
        var content = new DockPanel { Children = { label } };
        if (isSelected)
        {
            var check = new TextBlock { Text = "✓", FontSize = 12, Margin = new Thickness(8, 0, 0, 0) };
            check.SetResourceReference(TextBlock.ForegroundProperty, "ThemeAccentBrush");
            DockPanel.SetDock(check, Dock.Right);
            content.Children.Insert(0, check);
        }
        var item = new Button
        {
            Content = content, Padding = new Thickness(9, 7, 9, 7), IsEnabled = isEnabled,
            Opacity = isEnabled ? 1 : 0.45, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Style = (Style)FindResource("NavButtonStyle")
        };
        System.Windows.Automation.AutomationProperties.SetName(item, text);
        if (isSelected) item.SetResourceReference(BackgroundProperty, "ThemeAccentSoftBrush");
        item.Click += async (_, _) =>
        {
            ActionPopup.IsOpen = false;
            try { await action(); }
            catch (Exception error) { ShowToast(error.Message); }
        };
        menu.Children.Add(item);
    }

    private string? Prompt(string title, string label, string initial = "") =>
        PlayerDialog.Prompt(this, title, label, initial);

}
