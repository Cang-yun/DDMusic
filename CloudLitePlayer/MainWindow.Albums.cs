using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private void AlbumPressed(object sender, MouseButtonEventArgs e)
    {
        if (!_batchMode && Keyboard.Modifiers == ModifierKeys.None && sender is TextBlock { Text.Length: > 0 })
            e.Handled = true;
    }

    private async void Album_Click(object sender, MouseButtonEventArgs e)
    {
        if ((_batchMode && !ReferenceEquals(sender, BigAlbumText)) || Keyboard.Modifiers != ModifierKeys.None) return;
        var track = ReferenceEquals(sender, BigAlbumText) ? _player.CurrentTrack ?? _pendingResumeTrack :
            (sender as FrameworkElement)?.Tag as TrackItem;
        if (track == null) return;
        if (track.Source == MusicSource.Bilibili)
        {
            e.Handled = true;
            await OpenBilibiliCollectionAsync(track);
            return;
        }
        if (string.IsNullOrWhiteSpace(track.Album)) return;
        e.Handled = true;
        if (_detail?.Key == "album_" + AlbumCatalogue.Mid(track) && !ReferenceEquals(sender, BigAlbumText)) return;
        await OpenAlbumAsync(track);
    }

    private async Task OpenAlbumAsync(TrackItem? song)
    {
        _detailRequest?.Cancel();
        using var request = _detailRequest = CancellationTokenSource.CreateLinkedTokenSource(_libraryLifetime.Token);
        var ct = request.Token;
        var catalogue = new AlbumCatalogue(_scripts.AlbumCatalogue);
        int loading = -1;
        try
        {
            AlbumChoice? choice = song == null ? null : AlbumCatalogue.Direct(song);
            if (choice == null && song != null)
            {
                loading = BeginLoading("正在匹配专辑…");
                var hits = await catalogue.SearchAsync($"{song.Name} {song.Artists}".Trim(), 1, ct);
                ct.ThrowIfCancellationRequested();
                choice = AlbumCatalogue.Exact(song, hits.Page.Tracks);
                EndLoading(loading);
                loading = -1;
            }
            choice ??= ChooseAlbum(catalogue, song == null ? SearchBox.Text.Trim() : $"{song.Album} {song.Artists}".Trim(), ct);
            if (choice == null) return;
            ct.ThrowIfCancellationRequested();
            loading = BeginLoading("正在读取专辑…");
            var album = await catalogue.LoadAsync(choice, ct);
            ct.ThrowIfCancellationRequested();
            _detailRequest = null;
            DisplayAlbum(album);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) { if (!ct.IsCancellationRequested) ShowToast(error.Message); }
        finally
        {
            if (_detailRequest == request) _detailRequest = null;
            if (loading >= 0) EndLoading(loading);
        }
    }

    private AlbumChoice? ChooseAlbum(AlbumCatalogue catalogue, string initial, CancellationToken ct)
    {
        var dialog = new PlayerDialog("搜索专辑", 568) { Owner = this };
        var query = new TextBox { Text = initial, MaxLength = 256, Margin = new(0, 0, 8, 0) };
        var search = PlayerDialog.Action("搜索");
        DockPanel.SetDock(search, Dock.Right);
        var open = PlayerDialog.Action("查看专辑", true);
        var results = dialog.DetailList();
        results.Height = 250;
        results.Margin = new(0, 10, 0, 8);
        var choices = new ObservableCollection<AlbumChoice>();
        var seen = new HashSet<string>();
        results.ItemsSource = choices;
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        dialog.SetBody(new StackPanel { Children =
        {
            new DockPanel { Children = { search, query } }, results,
            status, DialogActions(open)
        }});
        CancellationTokenSource? pending = null;
        int nextPage = 0;
        async Task Find(bool append = false)
        {
            string keyword = query.Text.Trim();
            if (keyword.Length == 0 || append && (pending != null || nextPage == 0)) return;
            pending?.Cancel();
            using var lookup = pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
            int page = append ? nextPage : 1;
            if (!append)
            {
                nextPage = 0;
                choices.Clear();
                seen.Clear();
                open.IsEnabled = false;
            }
            status.Text = "正在查找专辑…";
            try
            {
                var hits = await catalogue.SearchAsync(keyword, page, lookup.Token);
                lookup.Token.ThrowIfCancellationRequested();
                foreach (var album in hits.Albums)
                    if (seen.Add(album.Mid)) choices.Add(album);
                if (!append && choices.Count > 0)
                {
                    results.SelectedIndex = 0;
                    results.ScrollIntoView(choices[0]);
                }
                nextPage = hits.Page.HasMore ? page + 1 : 0;
                status.Text = choices.Count == 0 ? "未找到专辑，请尝试专辑名或歌曲名" : "";
            }
            catch (Exception error)
            {
                if (!lookup.IsCancellationRequested) status.Text = append ? "加载失败，向下滚动重试" : error.Message;
            }
            finally
            {
                if (pending == lookup)
                {
                    pending = null;
                    open.IsEnabled = results.SelectedItem != null;
                }
            }
        }
        void Apply() { if (open.IsEnabled && results.SelectedItem != null) dialog.DialogResult = true; }
        open.IsEnabled = false;
        open.Click += (_, _) => Apply();
        results.MouseDoubleClick += (_, _) => Apply();
        search.Click += async (_, _) => await Find();
        LoadOnScroll(results, () => Find(append: true));
        query.TextChanged += (_, _) => { nextPage = 0; pending?.Cancel(); status.Text = ""; };
        query.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await Find(); } };
        dialog.Loaded += async (_, _) => { query.Focus(); query.SelectAll(); await Find(); };
        dialog.Closed += (_, _) => pending?.Cancel();
        return dialog.ShowDialog() == true ? results.SelectedItem as AlbumChoice : null;
    }

    private void DisplayAlbum(AlbumResult album)
    {
        var qq = _scripts.FindCatalogue("tx");
        bool useQQ = qq != null && (_settings.BrowseProvider == qq.Id ||
            !_scripts.MatchSources().Any(s => s.Provider.Id == _settings.BrowseProvider));
        var tracks = useQQ ? album.Tracks.ToList() : album.Tracks.Select(AlbumCatalogue.ForMatching).ToList();
        EnterDetail(new TrackDetail("album_" + album.Album.Mid, "专辑", album.Album.Name, album.Album.Detail, tracks[0]), tracks);
    }
}
