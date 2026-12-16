using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;
using ManagedBass;
using ManagedBass.Mix;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private sealed record RepairChoice(TrackItem Track, string Name, string Detail, string State);

    private async void RepairRow_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { Tag: TrackItem track }) return;
        try { await OpenRepairAsync([track]); }
        catch (Exception ex) { ShowToast(ex.Message); }
    }

    private Task OpenRepairAsync(List<TrackItem> failed, MatchSource? only = null)
    {
        _playlistCheck?.Cancel();
        var dialog = new PlayerDialog("重新匹配音源", 568) { Owner = this };
        var remaining = failed.ToList();
        var target = PlayerDialog.Action("");
        target.HorizontalContentAlignment = HorizontalAlignment.Left;
        target.Margin = new(0, 0, 8, 0);
        var replaceAll = PlayerDialog.Action("一键匹配");
        if (!remaining.Any(CanMatchPlatform))
        {
            replaceAll.Visibility = Visibility.Collapsed;
            target.Margin = new(0);
        }
        replaceAll.Width = 72;
        replaceAll.Padding = new(6, 0, 6, 0);
        DockPanel.SetDock(replaceAll, Dock.Right);
        var search = PlayerDialog.Action("搜索");
        DockPanel.SetDock(search, Dock.Right);
        var query = new TextBox { Margin = new(0, 0, 8, 0), MaxLength = 256 };
        var results = dialog.DetailList();
        results.Height = 222;
        results.Margin = new(0, 10, 0, 10);
        var choices = new ObservableCollection<RepairChoice>();
        results.ItemsSource = choices;
        var info = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 0, 0, 14) };
        var seen = new HashSet<(string Provider, string Item, string? Resolver)>();
        int nextPage = 0;
        var preview = PlayerDialog.Action("试听");
        var next = PlayerDialog.Action("下一首");
        var confirm = PlayerDialog.Action("确认替换", true);
        preview.IsEnabled = confirm.IsEnabled = false;
        dialog.SetBody(new StackPanel
        {
            Children =
            {
                new DockPanel { Margin = new(0, 0, 0, 10), Children = { replaceAll, target } },
                new DockPanel { Children = { search, query } }, results,
                info, DialogActions(next, preview, confirm)
            }
        });
        CancellationTokenSource? searchRequest = null, audition = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_libraryLifetime.Token);
        var ct = lifetime.Token;
        int index = 0, manualCount = 0;
        bool saving = false;
        void SetSaving(bool busy)
        {
            saving = busy;
            if (busy)
            {
                StopPreview();
                searchRequest?.Cancel();
            }
            replaceAll.IsEnabled = search.IsEnabled = query.IsEnabled = next.IsEnabled = results.IsEnabled = !busy;
            target.IsEnabled = !busy && remaining.Count > 1;
            preview.IsEnabled = confirm.IsEnabled = !busy && results.SelectedItem != null;
        }
        void StopPreview()
        {
            audition?.Cancel();
            preview.Content = "试听";
        }
        void LoadTarget()
        {
            var track = remaining[index];
            dialog.Title = only == null ? "重新匹配音源" : $"手动匹配 · {only.Provider.Name}";
            target.Content = new TextBlock
            {
                Text = $"{index + 1} / {remaining.Count}    {track.Name}   ·   {track.Artists}    {track.DurationText}",
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            target.ToolTip = remaining.Count > 1 ? "点击切换下一首待修复歌曲" : null;
            next.Visibility = remaining.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            target.IsEnabled = remaining.Count > 1;
            query.Text = $"{track.Name} {track.Artists}".Trim();
            _ = SearchAsync();
        }
        async Task SearchAsync(bool append = false)
        {
            if (saving || string.IsNullOrWhiteSpace(query.Text) ||
                append && (searchRequest != null || nextPage == 0)) return;
            int page = append ? nextPage : 1;
            if (!append)
            {
                StopPreview();
                nextPage = 0;
                seen.Clear();
                choices.Clear();
            }
            searchRequest?.Cancel();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            searchRequest = request;
            var ct = request.Token;
            var song = remaining[index];
            string term = query.Text.Trim();
            if (audition == null) info.Text = "正在查找可用版本…";
            void Add(TrackItem item)
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add((item.ProviderId, item.ItemId, item.ResolverId))) return;
                string album = string.IsNullOrWhiteSpace(item.Album) ? "" : $" · {item.Album}";
                string script = item.ResolverId == null ? "" : " · " + _scripts.Plugins.FirstOrDefault(p => p.Id == item.ResolverId)?.Name;
                choices.Add(new(item, item.Name, item.Artists + album, $"{SourceLabel(item)}{script}   {item.DurationText}"));
                if (!append && results.SelectedIndex < 0 && SongIdentity.Match(song, item) >= 95)
                {
                    results.SelectedIndex = choices.Count - 1;
                    results.ScrollIntoView(results.SelectedItem);
                }
            }
            try
            {
                if (!CanMatchPlatform(song))
                {
                    var data = await _bilibili.SearchAsync(term, page, ct);
                    ct.ThrowIfCancellationRequested();
                    foreach (var candidate in data.Tracks) Add(candidate);
                    nextPage = data.HasMore ? page + 1 : 0;
                }
                else
                {
                    var state = new MatchSearch { Page = page };
                    await foreach (var candidate in CandidatesAsync(song, state, ct, term, only)) Add(candidate);
                    ct.ThrowIfCancellationRequested();
                    nextPage = state.HasMore ? page + 1 : 0;
                }
                ct.ThrowIfCancellationRequested();
                if (!saving && audition == null) info.Text = choices.Count == 0 ? "没有找到歌曲，请更换关键词或检查音源" : "确认后将永久替换歌单中的歌曲";
            }
            catch (Exception ex) { if (!ct.IsCancellationRequested) info.Text = ex.Message; }
            finally { if (searchRequest == request) searchRequest = null; }
        }

        results.SelectionChanged += (_, _) =>
        {
            StopPreview();
            preview.IsEnabled = confirm.IsEnabled = results.SelectedItem != null && !saving;
        };
        LoadOnScroll(results, () => SearchAsync(append: true));
        query.TextChanged += (_, _) => { searchRequest?.Cancel(); nextPage = 0; };
        search.Click += async (_, _) => await SearchAsync();
        query.KeyDown += async (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; await SearchAsync(); }
        };
        target.Click += (_, _) => { index = (index + 1) % remaining.Count; LoadTarget(); };
        next.Click += (_, _) => { index = (index + 1) % remaining.Count; LoadTarget(); };
        preview.Click += async (_, _) =>
        {
            if (audition != null) { StopPreview(); return; }
            if (results.SelectedItem is not RepairChoice choice) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            audition = request;
            preview.Content = "停止";
            info.Text = "试听 20 秒";
            try { await AuditionAsync(choice.Track, request.Token); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { info.Text = ex.Message; }
            finally
            {
                if (audition == request)
                {
                    audition = null;
                    preview.Content = "试听";
                    if (info.Text == "试听 20 秒") info.Text = "确认后将永久替换歌单中的歌曲";
                }
            }
        };
        confirm.Click += async (_, _) =>
        {
            if (results.SelectedItem is not RepairChoice choice || saving) return;
            var old = remaining[index];
            SetSaving(true);
            info.Text = "正在验证音源…";
            try
            {
                bool? available = await ProbeTrackAsync(choice.Track, ct, true);
                ct.ThrowIfCancellationRequested();
                if (available != true) { info.Text = "此音源暂时无法播放，请选择其他版本"; return; }
                if (BusyWith(old)) { info.Text = "请先切换正在播放的歌曲"; return; }
                if (!ApplyRepair(old, choice.Track)) { info.Text = "歌曲已被移除或已修复"; return; }
                manualCount++;
                remaining.RemoveAt(index);
                if (remaining.Count == 0) { dialog.DialogResult = true; return; }
                index %= remaining.Count;
                SetSaving(false);
                LoadTarget();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { info.Text = ex.Message; }
            finally { if (saving && !ct.IsCancellationRequested) SetSaving(false); }
        };
        replaceAll.Click += (_, _) =>
        {
            if (saving || ct.IsCancellationRequested) return;
            if (!_scripts.MatchSources(pinResolver: true).Any())
            {
                searchRequest?.Cancel();
                info.Text = "请先在 JS 音源中启用可搜索的平台";
                return;
            }
            var current = remaining[index];
            SetSaving(true);
            try
            {
                var result = PickAndMatch(dialog, remaining, "一键匹配", allowManual: false);
                if (ct.IsCancellationRequested) return;
                if (remaining.Count == 0 || result.Source != null && !result.Manual)
                {
                    dialog.DialogResult = true;
                    return;
                }
                if (result.Source != null) only = result.Source;
            }
            catch (Exception ex) { ShowToast(ex.Message); }
            finally
            {
                if (!ct.IsCancellationRequested && remaining.Count != 0)
                {
                    index = Math.Max(0, remaining.IndexOf(current));
                    SetSaving(false);
                    LoadTarget();
                }
            }
        };
        dialog.Loaded += (_, _) => LoadTarget();
        dialog.Closing += (_, _) => lifetime.Cancel();
        dialog.ShowDialog();
        if (manualCount > 0) ShowToast($"已修复 {manualCount} 首歌曲");
        return Task.CompletedTask;
    }

    private (bool Manual, MatchSource? Source) PickAndMatch(Window owner, List<TrackItem> remaining,
        string title, bool allowManual)
    {
        var sources = _scripts.MatchSources(pinResolver: true).ToList();
        if (sources.Count == 0)
        {
            if (!allowManual) ShowToast("请先在 JS 音源中启用可搜索的平台");
            return (allowManual, null);
        }
        var picker = new PlayerDialog(title, 444) { Owner = owner };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_libraryLifetime.Token);
        var ct = lifetime.Token;
        picker.Closing += (_, _) => lifetime.Cancel();
        MatchSource? chosen = null;
        int total = remaining.Count;
        var manual = PlayerDialog.Action("手动匹配");
        manual.Click += (_, _) => picker.DialogResult = true;
        var options = new StackPanel();
        options.Children.Add(new TextBlock
        {
            Text = $"选择平台，一键匹配 {total} 首歌曲", Margin = new(0, 0, 0, 14)
        });
        options.Children.Add(PlatformChoices(sources, Start));
        if (allowManual)
        {
            var footer = DialogActions(manual);
            footer.Margin = new(0, 18, 0, 0);
            options.Children.Add(footer);
        }
        picker.SetBody(options);
        bool review = picker.ShowDialog() == true;
        return (review, chosen);

        async void Start(MatchSource source)
        {
            if (chosen != null || ct.IsCancellationRequested) return;
            chosen = source;
            var status = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 0, 0, 16) };
            var stop = PlayerDialog.Action("停止");
            stop.Click += (_, _) => picker.Close();
            picker.Title = $"正在匹配 · {source.Provider.Name}";
            var actions = DialogActions(stop);
            picker.SetBody(new StackPanel { Children = { status, actions } });
            try
            {
                int skipped = await ReplaceMatchesAsync(remaining, source, (index, song) =>
                    status.Text = $"{index} / {total}    {song.Name}   ·   {song.Artists}", ct);
                if (ct.IsCancellationRequested) return;
                picker.Title = "匹配完成";
                int changed = total - remaining.Count - skipped;
                status.Text = $"已替换 {changed} 首" + (skipped == 0 ? "" : $"，已在该平台 {skipped} 首") +
                    (remaining.Count == 0 ? "。" : $"，剩余 {remaining.Count} 首需要手动选择。");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                picker.Title = "匹配中断";
                status.Text = ex.Message;
            }
            status.TextWrapping = TextWrapping.Wrap;
            var done = PlayerDialog.Action("完成", true);
            done.IsDefault = true;
            done.Click += (_, _) => picker.Close();
            actions.Children.Clear();
            if (remaining.Count > 0)
            {
                var reviewButton = PlayerDialog.Action("手动选择");
                reviewButton.Click += (_, _) => picker.DialogResult = true;
                actions.Children.Add(reviewButton);
            }
            done.Margin = new(8, 0, 0, 0);
            actions.Children.Add(done);
        }
    }

    private ScrollViewer PlatformChoices(List<MatchSource> sources, Action<MatchSource> select)
    {
        var body = new StackPanel();
        foreach (var group in sources.GroupBy(source => source.Resolver))
        {
            var heading = _scripts.Plugins.FirstOrDefault(p => p.Id == group.Key)?.Name ?? "JS 音源";
            body.Children.Add(new TextBlock
            {
                Text = heading, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new(0, body.Children.Count == 0 ? 0 : 18, 0, 0)
            });
            var buttons = new UniformGrid { Columns = 2, Margin = new(-4, 0, -4, 0) };
            foreach (var source in group)
            {
                var button = PlayerDialog.Action(source.Provider.Name);
                button.Margin = new(4, 8, 4, 0);
                button.Click += (_, _) => select(source);
                buttons.Children.Add(button);
            }
            body.Children.Add(buttons);
        }
        return new ScrollViewer
        {
            MaxHeight = 290, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body
        };
    }

    private async Task AuditionAsync(TrackItem track, CancellationToken ct)
    {
        var resolved = await ResolvePlayUrlAsync(track, CapturePlaybackKey(track), ct);
        ct.ThrowIfCancellationRequested();
        if (resolved.Url == null || !_player.EnsureOutput()) throw new InvalidOperationException("无法打开音频或输出设备");
        var stream = OpenManagedStream(resolved);
        int decoder = 0, mixer = 0;
        TrackItem? paused = null;
        try
        {
            decoder = await Task.Run(() => stream == null
                ? Bass.CreateStream(resolved.Url, 0, 0, BassFlags.Float | BassFlags.Decode)
                : stream(ct), ct);
            ct.ThrowIfCancellationRequested();
            mixer = BassMix.CreateMixerStream(BassGaplessEngine.OutputSampleRate, 2, BassFlags.Float);
            if (decoder == 0 || mixer == 0 || !BassMix.MixerAddChannel(mixer, decoder, BassFlags.MixerChanNoRampin))
                throw new InvalidOperationException("该版本无法试听");
            Bass.ChannelSetAttribute(mixer, ChannelAttribute.Volume, _player.IsMuted ? 0f : (float)_player.Volume);
            if (_player.IsPlaying)
            {
                paused = _player.CurrentTrack;
                _player.TogglePlayPause();
            }
            if (!Bass.ChannelPlay(mixer)) throw new InvalidOperationException("试听失败");
            await Task.Delay(TimeSpan.FromSeconds(20), ct);
        }
        finally
        {
            if (mixer != 0) Bass.StreamFree(mixer);
            if (decoder != 0) Bass.StreamFree(decoder);
            if (paused != null && ReferenceEquals(_player.CurrentTrack, paused) && !_player.IsPlaying &&
                !_libraryLifetime.IsCancellationRequested) _player.TogglePlayPause();
        }
    }
}
