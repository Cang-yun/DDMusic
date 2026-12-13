using System.Windows;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private void InitializeHome()
    {
        HomeContent.PlayRequested += async (track, queue, title) =>
        {
            _queueSourceName = title;
            _player.SetQueueAndSelect(queue.ToList(), track);
            await PlayTrackAsync(track);
        };
        HomeContent.ChartRequested += async (source, chart) =>
        {
            await OpenSourcePageAsync($"chart_{source.Id}_{chart.Id}", chart.Name,
                (page, ct) => source.LoadChartAsync(chart.Id, page, ct), source.Name);
        };
    }

    private Task LoadDiscoverAsync()
    {
        ResetSourcePage();
        _localPlaylistId = 0;
        _activeViewKey = "discover";
        RefreshSourceButton();
        TrackHeaderPanel.Visibility = TrackListView.Visibility = HeroActionRow.Visibility = Visibility.Collapsed;
        ArtistProfileView.Visibility = ListeningStatsView.Visibility = Visibility.Collapsed;
        ReleaseHiddenArtistVisuals();
        ShowTrackViewResetSkeleton();
        DiscoverView.Visibility = Visibility.Visible;
        RefreshHomeSource();
        UpdateNavIndicators();
        AnimateContentSwitch();
        return Task.CompletedTask;
    }

    private void RefreshHomeSource()
    {
        if (_activeViewKey != "discover" || HomeContent == null) return;
        if (FindSource(_settings.BrowseProvider) is { } source)
        {
            string revision = _scripts.ActiveLxResolver?.Id + "|" +
                string.Join("|", _scripts.Plugins.Select(p => $"{p.Id}:{p.Version}:{p.Enabled}"));
            HomeContent.Configure(source, revision, _imageCache);
        }
    }

}
