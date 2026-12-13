using System.Windows;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private static TrackItem? FindPlaylistCover(PlaylistItem playlist, IEnumerable<TrackItem> tracks) =>
        tracks.FirstOrDefault(t => t.Source == playlist.CoverSource && t.CoverUrl == playlist.CoverUrl);

    private void ChooseCover_Click(object sender, RoutedEventArgs e)
    {
        try { ChoosePlaylistCover(); }
        catch (Exception error) { ShowToast(error.Message); }
    }

    private Task ChoosePlaylistCoverAsync()
    {
        ChoosePlaylistCover();
        return Task.CompletedTask;
    }

    private void ChoosePlaylistCover()
    {
        var folder = _musicFolders.FirstOrDefault(f => f.ViewKey == _activeViewKey);
        PlaylistItem? target = folder ?? _createdPlaylists.FirstOrDefault(p => p.Id == _localPlaylistId);
        if (target == null) return;
        if (!_allTracksInView.Any(t => !string.IsNullOrWhiteSpace(t.CoverUrl)))
        {
            ShowToast(folder?.Scanning == true ? "正在扫描，请稍后再试" : "歌单里还没有带封面的歌曲");
            return;
        }
        var picker = new PlaylistCoverPicker(_allTracksInView, target.CoverUrl);
        var dialog = picker.CreateDialog();
        dialog.Owner = this;
        TrackItem? selected = null;
        picker.Accepted += track => { selected = track; dialog.DialogResult = true; };
        if (dialog.ShowDialog() == true) ApplyPlaylistCover(target, selected);
    }

    private void ApplyPlaylistCover(PlaylistItem target, TrackItem? selected)
    {
        if (target is MusicFolder folder)
        {
            // The watcher may have published a new scan while the picker was open.
            if (selected != null && !folder.Tracks.Any(t => t.ItemId == selected.ItemId && t.CoverUrl.Length > 0))
                throw new InvalidOperationException("歌曲已移除，请重新选择");
            _library.SetFolderCover(folder.Id, selected);
            folder.SelectCover(selected?.ItemId);
            if (_activeViewKey == folder.ViewKey) SetHeroCover(folder.CoverTrack);
        }
        else
        {
            _library.SetPlaylistCover(target.Id, selected);
            RefreshLocalPlaylists();
            var refreshed = _createdPlaylists.First(p => p.Id == target.Id);
            if (_localPlaylistId == target.Id) SetHeroCover(FindPlaylistCover(refreshed, _allTracksInView));
        }
    }
}
