using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly Dictionary<(string, string), TrackItem> _picked = [];
    private bool _batchMode, _bindingTracks;
    private bool IsPicked(TrackItem song) => _picked.ContainsKey((song.ProviderId, song.ItemId));
    private List<TrackItem> PickedTracks() => _picked.Values.OrderBy(t => t.Index).ToList();

    private void SetVisibleRows(List<TrackItem> rows)
    {
        // Keep selected identities across filters, never across different searches.
        _bindingTracks = true;
        try
        {
            if (!_batchMode) _picked.Clear();
            TracksListBox.ItemsSource = _loadSourcePage == null ? rows : new ObservableCollection<TrackItem>(rows);
            if (_batchMode)
                foreach (var row in rows.Where(IsPicked))
                    if (!TracksListBox.SelectedItems.Contains(row)) TracksListBox.SelectedItems.Add(row);
        }
        finally { _bindingTracks = false; }
        UpdateSelectionActions();
    }

    private void TrackSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_bindingTracks || e.OriginalSource != TracksListBox) return;
        foreach (TrackItem song in e.RemovedItems) _picked.Remove((song.ProviderId, song.ItemId));
        foreach (TrackItem song in e.AddedItems)
            _picked[(song.ProviderId, song.ItemId)] = song;
        if (_picked.Count > 1) _batchMode = true;
        UpdateSelectionActions();
    }

    private void UpdateSelectionActions()
    {
        StandardActions.Visibility = _batchMode ? Visibility.Collapsed : Visibility.Visible;
        BatchActions.Visibility = _batchMode ? Visibility.Visible : Visibility.Collapsed;
        if (_detail != null) AddAlbumButton.Visibility = _batchMode ? Visibility.Collapsed : Visibility.Visible;
        if (!_batchMode) return;
        PlayBatchButton.IsEnabled = AddBatchButton.IsEnabled = _picked.Count > 0;
        AddBatchButton.Content = $"添加到歌单 ({_picked.Count})";
        SelectAllTracksButton.Content = TracksListBox.Items.Count > 0 && TracksListBox.SelectedItems.Count == TracksListBox.Items.Count
            ? "取消全选" : "全选";
    }

    private void SelectTracks_Click(object sender, RoutedEventArgs e)
    {
        _batchMode = true;
        // Extended handles Ctrl/Shift normally. Multiple allows toggling rows without holding Ctrl.
        TracksListBox.SelectionMode = SelectionMode.Multiple;
        UpdateSelectionActions();
    }

    private void SelectAllTracks_Click(object sender, RoutedEventArgs e)
    {
        if (TracksListBox.SelectedItems.Count == TracksListBox.Items.Count) TracksListBox.UnselectAll();
        else TracksListBox.SelectAll();
    }

    private void EndSelection_Click(object sender, RoutedEventArgs e) => EndSelection();

    private void EndSelection()
    {
        if (TracksListBox == null) return;
        _batchMode = false;
        _picked.Clear();
        TracksListBox.UnselectAll();
        TracksListBox.SelectionMode = SelectionMode.Extended;
        UpdateSelectionActions();
    }

    private void AddBatch_Click(object sender, RoutedEventArgs e) => OpenAddToPlaylist(AddBatchButton, PickedTracks());
    private void AddAlbum_Click(object sender, RoutedEventArgs e) => OpenAddToPlaylist(AddAlbumButton, _allTracksInView.ToList());

    private async void PlayBatch_Click(object sender, RoutedEventArgs e)
    {
        var songs = PickedTracks();
        if (songs.Count == 0) return;
        _queueSourceName = ViewTitleText.Text;
        EndSelection();
        _player.SetQueueAndSelect(songs, songs[0]);
        await PlayTrackAsync(songs[0], automatic: true);
    }

    private async Task AddTracksAsync(long? destination, string name, List<TrackItem> tracks)
    {
        var key = _activeViewKey;
        var ct = _libraryLifetime.Token;
        // Resolve missing Bilibili part ids with bounded concurrency, retaining list order.
        using var slots = new SemaphoreSlim(3);
        async Task<TrackItem> Prepare(TrackItem track)
        {
            if (track.Source != MusicSource.Bilibili || track.BilibiliCid > 0) return track;
            await slots.WaitAsync(ct);
            try { return await CanonicalTrackAsync(track, ct) ?? track; }
            finally { slots.Release(); }
        }
        int loading = tracks.Count > 1 ? BeginLoading($"正在添加到「{name}」…") : -1;
        try
        {
            var songs = await Task.WhenAll(tracks.Select(Prepare));
            ct.ThrowIfCancellationRequested();
            var (id, added) = _library.AddTracks(destination, name, songs);
            var pending = added.Where(t => t.ProviderId == SongIdentity.Pending && _matchingImports.Add(t.Id)).ToList();
            if (key == _activeViewKey && _batchMode) EndSelection();
            await LibraryChangedAsync(id);
            if (destination == null && key == _activeViewKey)
                await OpenPlaylistAsync(_createdPlaylists.First(p => p.Id == id));
            string message = songs.Length == 1 ? added.Count == 1 ? $"已加入「{name}」" : "歌单中已有这首" :
                $"已加入「{name}」{added.Count} 首，跳过重复 {songs.Length - added.Count} 首";
            ShowToast(pending.Count == 0 ? message : message + "，正在匹配音源");
            if (pending.Count > 0) _ = MatchImportedSongsAsync(pending);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { if (loading >= 0) EndLoading(loading); }
    }
}
