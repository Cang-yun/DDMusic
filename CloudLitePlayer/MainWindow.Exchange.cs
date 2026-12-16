using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;
using Microsoft.Win32;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private void PlaylistGroupMenu(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var menu = NewMenu((FrameworkElement)sender);
        MenuAction(menu, "新建歌单…", () => { CreatePlaylist_Click(sender, e); return Task.CompletedTask; });
        MenuDivider(menu);
        MenuAction(menu, "导入歌单…", ImportPlaylistsAsync);
        MenuAction(menu, "导出全部歌单…", () => ExportPlaylistsAsync(_createdPlaylists.ToList()));
        ShowMenu(menu);
    }

    private void PlaylistSidebarMenu(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject origin ||
            ItemsControl.ContainerFromElement(UserPlaylistsList, origin) is not ListBoxItem { DataContext: PlaylistItem list } item) return;
        e.Handled = true;
        var menu = NewMenu(item);
        MenuAction(menu, "更换封面…", async () =>
        {
            if (list.Id != _localPlaylistId) await OpenPlaylistAsync(list);
            ChoosePlaylistCover();
        });
        AddPlaylistTools(menu, list.Id);
        ShowMenu(menu);
    }

    private void AddPlaylistTools(Panel menu, long id)
    {
        var list = _createdPlaylists.First(p => p.Id == id);
        var tracks = PlatformMatchTargets(id, failedOnly: false);
        int failed = tracks.Count(t => t.IsUnavailable);
        MenuAction(menu, "一键切换音源…", () => MatchPlaylistAsync(id, failedOnly: false), isEnabled: tracks.Count > 0);
        if (failed != 0)
            MenuAction(menu, $"修复失效歌曲（{failed}）…", () => MatchPlaylistAsync(id, failedOnly: true));
        MenuDivider(menu);
        MenuAction(menu, "导入歌单…", ImportPlaylistsAsync);
        MenuAction(menu, "导出歌单…", () => ExportPlaylistsAsync([list]));
        MenuAction(menu, "导出全部歌单…", () => ExportPlaylistsAsync(_createdPlaylists.ToList()));
    }

    private List<TrackItem> PlatformMatchTargets(long id, bool failedOnly) =>
        _library.Tracks(id).Where(t => CanMatchPlatform(t) && (!failedOnly || t.IsUnavailable)).ToList();

    private Task MatchPlaylistAsync(long id, bool failedOnly)
    {
        // The passive check may have finished while the menu was open.
        _playlistCheck?.Cancel();
        var remaining = PlatformMatchTargets(id, failedOnly);
        if (remaining.Count == 0)
        {
            ShowToast(failedOnly ? "没有需要修复的歌曲" : "没有可切换音源的歌曲");
            return Task.CompletedTask;
        }
        var result = PickAndMatch(this, remaining, failedOnly ? "修复失效歌曲" : "一键切换音源", failedOnly);
        return result.Manual && remaining.Count > 0
            ? OpenRepairAsync(remaining, result.Source)
            : Task.CompletedTask;
    }

    private async Task ExportPlaylistsAsync(List<PlaylistItem> lists)
    {
        string name = lists.Count == 1 ? lists[0].Name : $"{AppInfo.Name}_全部歌单";
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        var dialog = new SaveFileDialog
        {
            Title = "导出歌单", Filter = $"{AppInfo.Name} 歌单 (*.json)|*.json", DefaultExt = ".json",
            FileName = $"{name}_{DateTime.Now:yyyy-MM-dd}.json"
        };
        if (dialog.ShowDialog(this) != true) return;
        var file = _library.Export(lists);
        await Task.Run(() => file.WriteAsync(dialog.FileName));
        ShowToast($"已导出 {file.Playlists.Count} 个歌单，共 {file.Playlists.Sum(p => p.Tracks.Count)} 首");
    }

    private static StackPanel DialogActions(params Button[] buttons)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var button in buttons)
        {
            button.Margin = new Thickness(8, 0, 0, 0);
            panel.Children.Add(button);
        }
        return panel;
    }

    private async Task ImportPlaylistsAsync()
    {
        var fileDialog = new OpenFileDialog { Title = "导入歌单", Filter = $"{AppInfo.Name} 歌单 (*.json)|*.json" };
        if (fileDialog.ShowDialog(this) != true) return;
        PlaylistFile file;
        try { file = await Task.Run(() => PlaylistFile.ReadAsync(fileDialog.FileName)); }
        catch (System.Text.Json.JsonException) { ShowToast($"歌单格式不正确，请选择{AppInfo.Name}导出的 JSON 文件"); return; }
        var dialog = new PlayerDialog("导入歌单", 486) { Owner = this };
        var rows = new StackPanel();
        var choices = new List<(CheckBox Check, SharedPlaylist List)>();
        var submit = PlayerDialog.Action("导入", true);
        var cancel = PlayerDialog.Action("取消");
        cancel.IsCancel = true;
        var policies = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 10, 0, 20) };
        ImportPolicy policy = ImportPolicy.Merge;
        foreach (var (value, text) in new[] { (ImportPolicy.Merge, "合并并去重"), (ImportPolicy.New, "另存为新歌单"), (ImportPolicy.Overwrite, "覆盖") })
        {
            var option = new Button { Content = text, Padding = new(12, 6, 12, 6), Margin = new(0, 0, 6, 0), Tag = value };
            option.Click += (_, _) => { policy = value; Highlight(); };
            policies.Children.Add(option);
        }
        void Highlight()
        {
            foreach (Button b in policies.Children)
            {
                bool chosen = (ImportPolicy)b.Tag == policy;
                b.FontWeight = chosen ? FontWeights.SemiBold : FontWeights.Normal;
                b.SetResourceReference(BackgroundProperty, chosen ? "ThemeAccentSoftBrush" : "ThemeSurfaceBrush");
                b.SetResourceReference(ForegroundProperty, chosen ? "ThemeTextPrimary" : "ThemeTextSecondary");
            }
        }
        Highlight();
        foreach (var list in file.Playlists)
        {
            var check = new CheckBox { Style = (Style)FindResource("MinimalToggleSwitchStyle"), IsChecked = true,
                VerticalAlignment = VerticalAlignment.Center };
            check.Click += (_, _) => submit.IsEnabled = choices.Any(c => c.Check.IsChecked == true);
            choices.Add((check, list));
            var row = new DockPanel { Margin = new(0, 6, 8, 6) };
            DockPanel.SetDock(check, Dock.Right);
            row.Children.Add(check);
            var count = new TextBlock { Text = $"{list.Tracks.Count} 首", Margin = new(10, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(count, Dock.Right);
            row.Children.Add(count);
            row.Children.Add(new TextBlock { Text = list.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            rows.Children.Add(row);
        }
        submit.Click += (_, _) =>
        {
            if (policy == ImportPolicy.Overwrite && !PlayerDialog.Confirm(dialog, "覆盖同名歌单",
                "所选同名歌单中的原有歌曲将被移除。确定继续？", "覆盖")) return;
            dialog.DialogResult = true;
        };
        dialog.SetBody(new StackPanel
        {
            Children =
            {
                new ScrollViewer { Content = rows, MaxHeight = 208, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                new TextBlock { Text = "同名歌单", FontWeight = FontWeights.SemiBold, Margin = new(0, 18, 0, 0) },
                policies, DialogActions(cancel, submit)
            }
        });
        if (dialog.ShowDialog() != true) return;
        var selection = choices.Where(c => c.Check.IsChecked == true).Select(c => c.List).ToArray();
        var localFiles = _musicFolders.SelectMany(folder => folder.Tracks).ToArray();
        var localMatches = await Task.Run(() => FindLocalImports(selection, localFiles, _libraryLifetime.Token));
        if (_libraryLifetime.IsCancellationRequested) return;
        var result = _library.Import(selection, policy, localMatches);
        RefreshLocalPlaylists();
        var pending = result.Pending.Where(t => _matchingImports.Add(t.Id)).ToList();
        await OpenPlaylistAsync(_createdPlaylists.First(p => p.Id == result.Ids[0]));
        string added = $"已导入 {result.Added} 首，跳过重复 {result.Skipped} 首";
        ShowToast(pending.Count == 0 ? added : $"{added}，正在匹配音源");
        if (pending.Count > 0) _ = MatchImportedSongsAsync(pending);
    }

    // Index once per import. Most large local libraries can then be inserted in one transaction.
    private static Dictionary<string, TrackItem> FindLocalImports(SharedPlaylist[] selection, TrackItem[] localFiles, CancellationToken ct)
    {
        Dictionary<string, TrackItem> result = [];
        if (localFiles.Length == 0) return result;
        var titles = localFiles.ToLookup(t => SongIdentity.Title(t.Name));
        foreach (var song in selection.SelectMany(list => list.Tracks).Where(song => song.Video == null))
        {
            ct.ThrowIfCancellationRequested();
            var wanted = song.ToTrack();
            var match = titles[SongIdentity.Title(song.Title)].Select(t => (Track: t, Score: SongIdentity.Match(wanted, t)))
                .Where(c => c.Score >= 95).OrderByDescending(c => c.Score)
                .FirstOrDefault(c => LocalMusic.Resolve(c.Track, default).Url != null);
            if (match.Track != null) result[wanted.ItemId] = match.Track;
        }
        return result;
    }

    private async Task MatchImportedSongsAsync(List<TrackItem> pending)
    {
        int matched = 0;
        var ct = _libraryLifetime.Token;
        try
        {
            foreach (var track in pending)
            {
                ct.ThrowIfCancellationRequested();
                try { if (await CheckSavedTrackAsync(track, ct, true)) matched++; }
                catch (Exception ex) when (!ct.IsCancellationRequested) { DiagnosticLogger.Warn("Import", ex.GetType().Name); }
                await Task.Yield();
            }
            ShowToast($"音源匹配完成，已匹配 {matched} 首，待匹配 {pending.Count - matched} 首");
        }
        catch (OperationCanceledException) { }
        finally { foreach (var track in pending) _matchingImports.Remove(track.Id); }
    }
}
