using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private sealed record TrackDetail(string Key, string Category, string Title, string Subtitle, TrackItem Cover,
        bool IsBilibili = false);

    // Only album, collection and part views have parents. Regular sidebar navigation clears this trail.
    private sealed record DetailOrigin(string Key, long PlaylistId, TrackDetail? Detail, string Title, string Subtitle,
        List<TrackItem> Rows, Func<int, CancellationToken, Task<TrackPage>>? Loader, int Page, bool HasMore,
        string Filter, double Offset, bool Batch, SelectionMode SelectionMode, List<TrackItem> Selected, bool Lyrics);

    private List<DetailOrigin>? _detailHistory;
    private TrackDetail? _detail;
    private CancellationTokenSource? _detailRequest;

    private async Task OpenBilibiliCollectionAsync(TrackItem track, bool partsOnly = false)
    {
        _detailRequest?.Cancel();
        using var request = _detailRequest = CancellationTokenSource.CreateLinkedTokenSource(_libraryLifetime.Token);
        int loading = BeginLoading(partsOnly ? "正在读取视频分 P…" : "正在读取合集…");
        try
        {
            var collection = await _bilibili.GetCollectionAsync(track.ExternalId, partsOnly, request.Token);
            request.Token.ThrowIfCancellationRequested();
            _detailRequest = null;
            DisplayCollection(collection);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) { if (!request.IsCancellationRequested) ShowToast(error.Message); }
        finally
        {
            if (_detailRequest == request) _detailRequest = null;
            EndLoading(loading);
        }
    }

    private void DisplayCollection(BilibiliCollection collection)
    {
        string category = collection.Key.StartsWith("parts_", StringComparison.Ordinal) ? "视频分 P" : "合集";
        var cover = new TrackItem { Source = MusicSource.Bilibili, CoverUrl = collection.CoverUrl };
        EnterDetail(new TrackDetail(collection.Key, category, collection.Title, collection.Uploader, cover, true),
            collection.Tracks);
    }

    private void EnterDetail(TrackDetail detail, List<TrackItem> tracks)
    {
        bool lyrics = _isLyricsViewOpen;
        if (lyrics) CloseLyricsView_Click(this, new RoutedEventArgs());
        if (_detail?.Key == detail.Key) return;
        var viewer = FindDescendant<ScrollViewer>(TracksListBox);
        _detailHistory ??= [];
        string key = string.IsNullOrEmpty(_activeViewKey) ? "discover" : _activeViewKey;
        // A local playlist or folder is read again on return so additions and repairs are reflected.
        bool keepRows = _loadSourcePage != null || _detail != null;
        _detailHistory.Add(new(key, _localPlaylistId, _detail, ViewTitleText.Text, ViewSubtitleText.Text,
            keepRows ? _allTracksInView : [], _loadSourcePage, _sourcePage, _hasMoreTracks,
            PlaylistFilterBox.Text, viewer?.VerticalOffset ?? 0, _batchMode, TracksListBox.SelectionMode,
            PickedTracks(), lyrics));
        ClearTrackView();
        ShowDetail(detail, tracks);
    }

    private void ShowDetail(TrackDetail detail, List<TrackItem> tracks)
    {
        _localPlaylistId = 0;
        _activeViewKey = detail.Key;
        _detail = detail;
        ShowTrackView(detail.Title, detail.Subtitle, detail.Cover);
        ViewCategoryBadgeText.Text = detail.Category;
        ViewCategoryBadgeText.Visibility = Visibility.Visible;
        PlaylistFilterPlaceholder.Text = detail.Category + "内搜索";
        AddAlbumButton.Visibility = DetailBackButton.Visibility = Visibility.Visible;
        ReplaceCurrentTracks(tracks, animateReveal: true);
        UpdateNavIndicators();
    }

    private async void DetailBack_Click(object sender, RoutedEventArgs e)
    {
        if (_detailHistory is not { Count: > 0 } history) return;
        var parent = history[^1];
        history.RemoveAt(history.Count - 1);
        ClearTrackView();
        if (parent.Detail != null)
            ShowDetail(parent.Detail, parent.Rows);
        else if (parent.PlaylistId > 0)
            await DisplayLocalPlaylistAsync(parent.PlaylistId);
        else if (_musicFolders.FirstOrDefault(f => f.ViewKey == parent.Key) is { } folder)
            await OpenMusicFolderAsync(folder.Id);
        else if (parent.Key == "listening_stats")
            await OpenListeningStatsAsync();
        else if (parent.Loader != null)
        {
            _activeViewKey = parent.Key;
            _loadSourcePage = parent.Loader;
            _sourcePage = parent.Page;
            _hasMoreTracks = parent.HasMore;
            _sourceIds = parent.Rows.Select(t => (t.ProviderId, t.ItemId)).ToHashSet();
            _sourcePageCts = new CancellationTokenSource();
            ShowTrackView(parent.Title, parent.Subtitle);
            ReplaceCurrentTracks(parent.Rows);
            HeroActionRow.Visibility = parent.Rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            UpdateNavIndicators();
            if (_sourcePage == 0) await LoadSourcePageAsync();
        }
        else await LoadDiscoverAsync();

        if (parent.Key != _activeViewKey) return;
        if (parent.Key != "discover")
        {
            if (parent.Filter.Length > 0)
            {
                _suppressFilterRebuild = true;
                try { PlaylistFilterBox.Text = parent.Filter; }
                finally { _suppressFilterRebuild = false; }
                ApplyPlaylistFilter(parent.Filter);
            }
            if (parent.Batch || parent.Selected.Count != 0)
            {
                _batchMode = parent.Batch;
                TracksListBox.SelectionMode = parent.SelectionMode;
                var selected = parent.Selected.Select(t => (t.ProviderId, t.ItemId)).ToHashSet();
                foreach (var row in _allTracksInView)
                    if (selected.Contains((row.ProviderId, row.ItemId))) _picked[(row.ProviderId, row.ItemId)] = row;
                foreach (var row in _currentTracks.Where(IsPicked)) TracksListBox.SelectedItems.Add(row);
                UpdateSelectionActions();
            }
            if (parent.Offset > 0)
                FindDescendant<ScrollViewer>(TracksListBox)?.ScrollToVerticalOffset(parent.Offset);
        }
        if (parent.Lyrics) OpenLyricsView_Click(this, new RoutedEventArgs());
    }
}
