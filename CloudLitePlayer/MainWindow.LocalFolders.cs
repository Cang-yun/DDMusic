using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;
using Microsoft.Win32;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly ObservableCollection<MusicFolder> _musicFolders = [];
    private bool _folderGroupOpen = true;

    private void BindLibraryLists()
    {
        UserPlaylistsList.ItemsSource = _createdPlaylists;
        FolderPlaylistsList.ItemsSource = _musicFolders;
        CompactPlaylistsList.ItemsSource = new CompositeCollection
        {
            new CollectionContainer { Collection = _createdPlaylists },
            new CollectionContainer { Collection = _musicFolders }
        };
        FolderCountText.Text = _musicFolders.Count.ToString();
    }

    private void LoadMusicFolders()
    {
        foreach (var row in _library.Folders()) _ = RefreshFolderAsync(RegisterFolder(row));
    }

    private MusicFolder RegisterFolder(LocalLibrary.FolderRow row)
    {
        if (_musicFolders.FirstOrDefault(f => f.Id == row.Id) is { } existing) return existing;
        var folder = new MusicFolder(row, changed =>
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.InvokeAsync(() => RefreshFolderAsync(changed));
        });
        _musicFolders.Add(folder);
        FolderCountText.Text = _musicFolders.Count.ToString();
        return folder;
    }

    private void ToggleFolderHeader_Click(object sender, RoutedEventArgs e) =>
        ToggleSidebarGroup(FolderPlaylistsHost, FolderPlaylistsTranslate, FolderChevronRotate, ref _folderGroupOpen);

    private async void AddMusicFolder_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "添加本地音乐文件夹", Multiselect = true };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            var folders = picker.FolderNames.Select(path => RegisterFolder(_library.AddFolder(path))).Distinct().ToList();
            if (folders.Count == 0) return;
            if (!_folderGroupOpen) ToggleFolderHeader_Click(sender, e);
            var scanning = folders.Select(folder => RefreshFolderAsync(folder, fullScan: true)).ToList();
            await OpenMusicFolderAsync(folders[0].Id);
            FolderPlaylistsList.ScrollIntoView(folders[0]);
            await Task.WhenAll(scanning);
        }
        catch (Exception error) { ShowToast($"添加文件夹失败：{error.Message}"); }
    }

    private async void FolderPlaylistsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FolderPlaylistsList.SelectedItem is MusicFolder folder && _activeViewKey != folder.ViewKey)
            await OpenMusicFolderAsync(folder.Id);
    }

    private Task OpenMusicFolderAsync(long id)
    {
        var folder = _musicFolders.FirstOrDefault(f => f.Id == id);
        if (folder == null) return LoadDiscoverAsync();
        ResetSourcePage();
        SetSidebarDrawerOpen(false);
        _localPlaylistId = 0;
        _activeViewKey = folder.ViewKey;
        ShowTrackView(folder.Name, folder.Summary, folder.CoverTrack);
        LocalPlaylistActionsBtn.Visibility = Visibility.Visible;
        ReplaceCurrentTracks(folder.Tracks);
        UpdateNavIndicators();
        return Task.CompletedTask;
    }

    private async Task RefreshFolderAsync(MusicFolder folder, bool fullScan = false)
    {
        if (!_musicFolders.Contains(folder)) return;
        try
        {
            if (fullScan && _activeViewKey == folder.ViewKey) ViewSubtitleText.Text = "正在扫描…";
            string cover = folder.CoverUrl;
            var previous = folder.Tracks;
            await folder.RefreshAsync(fullScan);
            if (folder.Scanning || !_musicFolders.Contains(folder) || _activeViewKey != folder.ViewKey) return;

            // A watcher refresh keeps the current search term and does not navigate away from another view.
            ViewSubtitleText.Text = folder.Summary;
            if (ReferenceEquals(previous, folder.Tracks)) return;
            if (cover != folder.CoverUrl) SetHeroCover(folder.CoverTrack);
            var scroll = FindDescendant<ScrollViewer>(TracksListBox);
            double offset = scroll?.VerticalOffset ?? 0;
            ReplaceCurrentTracks(folder.Tracks);
            if (offset > 0) scroll?.ScrollToVerticalOffset(offset);
        }
        catch (Exception error) { ShowToast($"扫描「{folder.Name}」失败：{error.Message}"); }
    }

    private void ShowFolderActions(FrameworkElement anchor, MusicFolder folder)
    {
        var menu = NewMenu(anchor);
        MenuAction(menu, "更换封面…", ChoosePlaylistCoverAsync);
        MenuDivider(menu);
        MenuAction(menu, "导出歌单…", () => ExportPlaylistsAsync([folder]), isEnabled: !folder.Scanning);
        MenuAction(menu, "重新扫描", () => RefreshFolderAsync(folder, fullScan: true));
        MenuAction(menu, "移除文件夹…", async () =>
        {
            if (!PlayerDialog.Confirm(this, "移除文件夹",
                $"从本地歌单移除「{folder.Name}」？\n原文件和已加入「我的歌单」的歌曲都会保留。", "移除")) return;
            _library.RemoveFolder(folder.Id);
            folder.Dispose();
            _musicFolders.Remove(folder);
            FolderCountText.Text = _musicFolders.Count.ToString();
            if (_musicFolders.Count > 0) await OpenMusicFolderAsync(_musicFolders[0].Id);
            else await OpenPlaylistAsync(_createdPlaylists.First(p => p.Id == LocalLibrary.FavoritesId));
        });
        ShowMenu(menu);
    }
}
