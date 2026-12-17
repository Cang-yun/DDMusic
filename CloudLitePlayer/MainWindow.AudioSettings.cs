using System.IO;
using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private CancellationTokenSource? _qualityChangeCts;
    private CancellationTokenSource? _streamSeekCts;
    private CancellationTokenSource? _startingTrackCts;
    private int _qualityRevision;
    private string? _workingAudioFile;
    private Func<CancellationToken, int>? OpenManagedStream(PlaybackResolution resolution, bool seekable = false,
        Action<string>? rejected = null) =>
        resolution.Stream is not { } stream ? null :
        stream.BilibiliCdn || seekable
            ? ct => _audioTransport.OpenSeekableDecoder(stream, ct)
            : ct => _audioTransport.OpenStreamingDecoder(stream, ct, rejected);

    private static string PreferenceKey(IMusicProvider provider) =>
        provider is ScriptMusicProvider script ? script.PreferenceKey : provider.Id;

    private string GetPreferredQuality(string id, IMusicProvider? provider)
    {
        if (provider != null && _settings.SourceQualities.TryGetValue(PreferenceKey(provider), out var quality))
            return quality;
        // Before per-script preferences, every resolver on a platform shared one setting.
        return _settings.SourceQualities.GetValueOrDefault(id, MediaIdentity.DefaultQuality);
    }

    private static string QualityName(IMusicProvider? provider, string? id, TrackItem? track) => id switch
    {
        null => "未播放",
        MediaIdentity.DefaultQuality => "最高可用",
        _ when provider is ScriptMusicProvider script && track != null => script.TrackQualityLabel(track, id),
        _ => provider?.QualityLabel(id) ?? id
    };

    private void UpdateQualityBadgeTexts()
    {
        var track = _player.CurrentTrack ?? _pendingResumeTrack;
        var id = track?.ProviderId ?? _settings.BrowseProvider;
        var provider = track == null ? FindSource(id) : PlaybackProvider(track);
        if (SettingsQualityButton == null) return;
        string desired = QualityName(provider, GetPreferredQuality(id, provider), track);
        bool known = track != null && _actualQualityTrackId == track.Id && _actualQualitySource == track.Source;
        var format = track != null ? _player.DescribeAudio(track) : null;
        BigQualityBadge.IsHitTestVisible = track?.Source != MusicSource.Local;
        BigQualityBadge.Focusable = track?.Source != MusicSource.Local;
        if (track?.Source == MusicSource.Local)
        {
            string type = Path.GetExtension(track.ExternalId).TrimStart('.').ToUpperInvariant();
            BigQualityBadge.Content = format?.Badge ?? type;
            BigQualityBadge.ToolTip = SettingsQualityButton.ToolTip = $"本地文件 · {format?.Details ?? type}";
            LyricsActionsBtn.Visibility = BigAddToPlaylistBtn.Visibility = Visibility.Visible;
            return;
        }
        string? reported = known && _actualTrackQuality != null ? QualityName(provider, _actualTrackQuality, track) : null;
        string? badge = reported ?? format?.Badge;
        string actual = reported != null && format != null ? $"{reported} · {format.Value.Details}" :
            reported ?? format?.Details ?? "未播放";
        bool switching = track != null && ReferenceEquals(_player.CurrentTrack, track) &&
            _qualityChangeCts is { IsCancellationRequested: false };
        if (switching) actual = "正在切换";
        BigQualityBadge.Content = switching ? "正在切换" : badge ?? desired;
        LyricsActionsBtn.Visibility = BigAddToPlaylistBtn.Visibility = track == null ? Visibility.Collapsed : Visibility.Visible;
        BigQualityBadge.ToolTip = $"目标 {desired} / 实际 {actual}";
        SettingsQualityButton.ToolTip = $"{provider?.Name ?? id} · 目标 {desired} · 实际 {actual}";
    }

    private async void QualityBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor ||
            (_player.CurrentTrack ?? _pendingResumeTrack) is not { } track ||
            PlaybackProvider(track) is not { } source) return;

        var key = CapturePlaybackKey(track);
        bool IsCurrent() => ReferenceEquals(_player.CurrentTrack ?? _pendingResumeTrack, track) && IsPlaybackCurrent(key);
        var menu = NewMenu(anchor);
        MenuHeading(menu, $"{source.Name} · 当前曲目音质");
        var loading = MenuHeading(menu, "读取可用音质…");

        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        IReadOnlyList<QualityOption>? available = null;
        string? status = null;
        bool waiting = false;
        try
        {
            var query = source.GetTrackQualitiesAsync(track, request.Token);
            waiting = !query.IsCompleted;
            if (waiting) ShowMenu(menu);
            available = await query;
        }
        catch (Exception) { status = "暂时无法读取音质"; }

        if ((waiting && !ActionPopup.IsOpen) || !menu.Children.Contains(loading)) return;
        if (!IsCurrent())
        {
            ActionPopup.IsOpen = false;
            return;
        }
        menu.Children.Remove(loading);
        AddQualityChoices(menu, source, available ?? [], IsCurrent);
        if (available is not { Count: > 0 })
            MenuHeading(menu, status ?? (available == null ? "音源未提供曲目音质列表" : "此曲目无可切换档位"));
        ShowMenu(menu);
    }

    private async void SettingsQuality_Click(object sender, RoutedEventArgs e)
    {
        var menu = NewMenu((FrameworkElement)sender);
        MenuHeading(menu, "默认播放音质");
        var loading = MenuHeading(menu, "读取音源档位…");
        var sources = new IMusicProvider[] { _bilibili }.Concat(_scripts.Providers().Where(p => p.CanSearch || p.Qualities.Count > 0));
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var query = Task.WhenAll(sources.Select(async source =>
        {
            IReadOnlyList<QualityOption> options;
            try { options = await source.GetDefaultQualitiesAsync(request.Token); }
            catch (Exception) { options = []; }
            return (source, options);
        }));
        bool waiting = !query.IsCompleted;
        if (waiting) ShowMenu(menu);
        var choices = await query;
        if ((waiting && !ActionPopup.IsOpen) || !menu.Children.Contains(loading)) return;
        menu.Children.Remove(loading);
        foreach (var (source, options) in choices)
        {
            MenuDivider(menu);
            MenuHeading(menu, source.Name);
            AddQualityChoices(menu, source, options);
        }
        ShowMenu(menu);
    }

    private void AddQualityChoices(Panel menu, IMusicProvider source, IReadOnlyList<QualityOption> options,
        Func<bool>? isCurrent = null)
    {
        string selected = GetPreferredQuality(source.Id, source);
        foreach (var quality in new[] { new QualityOption(MediaIdentity.DefaultQuality, "最高可用") }.Concat(options))
        {
            MenuAction(menu, quality.Name, () => isCurrent?.Invoke() == false ? Task.CompletedTask : ChangeQualityAsync(source, quality.Id),
                isSelected: selected == quality.Id);
        }
    }

    private async Task ChangeQualityAsync(IMusicProvider source, string quality)
    {
        string preference = PreferenceKey(source);
        bool affectsCurrent = _player.CurrentTrack is { } current && current.ProviderId == source.Id &&
            PlaybackProvider(current) is { } active && PreferenceKey(active) == preference;
        if (GetPreferredQuality(source.Id, source) == quality && _qualityChangeCts == null &&
            (!affectsCurrent || _actualTrackQuality == quality)) return;

        void SavePreference()
        {
            if (_settings.SourceQualities.GetValueOrDefault(preference) == quality) return;
            _settings.SourceQualities[preference] = quality;
            AppSettingsService.Save(_settings);
        }
        if (affectsCurrent)
        {
            ++_qualityRevision;
            _qualityChangeCts?.Cancel();
            _streamSeekCts?.Cancel();
            _reconnectCts?.Cancel();
        }
        InvalidatePlaybackArtifacts(source.Id);
        if (!affectsCurrent || _startingTrackCts != null || _player.CurrentTrack is not { } track)
        {
            SavePreference();
            UpdateQualityBadgeTexts();
            return;
        }

        using var request = CancellationTokenSource.CreateLinkedTokenSource(_playTrackCts?.Token ?? CancellationToken.None);
        _qualityChangeCts = request;
        _player.BeginQualitySwitch(track);
        UpdateQualityBadgeTexts();
        var ct = request.Token;
        int revision = _qualityRevision;
        bool switched = false;
        bool IsCurrent() => !ct.IsCancellationRequested && revision == _qualityRevision &&
            ReferenceEquals(_player.CurrentTrack, track);
        try
        {
            // Keep the previous preference if opening the chosen stream fails or is cancelled.
            var result = await PlaybackPreparation.PrepareAsync(() => CapturePlaybackKey(track) with { Quality = quality },
                (key, token) => ResolveStreamAsync(track, key, token, forceRefresh: false, strictQuality: true),
                async (value, token) =>
                {
                    var prepared = value;
                    if (!IsCurrent() || !IsPlaybackCurrent(prepared.Key) || string.IsNullOrEmpty(prepared.Url))
                        return prepared with { Url = null };
                    bool IsCurrentStream() => IsCurrent() && IsPlaybackCurrent(value.Key);
                    bool local = _bufferedAudio.TryGetValue(value.Key, out var cached) && File.Exists(cached.Path);
                    if (local) prepared = value with { Url = cached!.Path, ActualQuality = cached.ActualQuality };
                    bool opened = await _player.SwitchQualityKeepingPositionAsync(track, prepared.Url!,
                        _player.Position, _player.PlayWhenReady, local, IsCurrentStream, token,
                        local ? null : OpenManagedStream(prepared, seekable: _player.Position > TimeSpan.Zero));
                    if (!opened && !local && IsCurrent() && IsPlaybackCurrent(prepared.Key))
                    {
                        prepared = await PrepareBufferedPlaybackAsync(track, value, token);
                        if (IsCurrent() && IsPlaybackCurrent(prepared.Key) && prepared.Url is { } localFile)
                            opened = await _player.SwitchQualityKeepingPositionAsync(track, localFile,
                                _player.Position, _player.PlayWhenReady, true, IsCurrentStream, token);
                        local = true;
                    }
                    if (opened && IsCurrentStream())
                    {
                        var previousFile = _workingAudioFile;
                        _workingAudioFile = local ? prepared.Url : null;
                        if (local && prepared.Url != null)
                            _bufferedAudio[prepared.Key] = new(prepared.Url, prepared.ActualQuality);
                        if (previousFile != _workingAudioFile) TryDeleteAudio(previousFile);
                        TrimBufferedAudio(prepared.Key);
                    }
                    else if (local && prepared.Url != cached?.Path) TryDeleteAudio(prepared.Url);
                    return opened && IsCurrentStream() ? prepared : prepared with { Url = null };
                }, IsPlaybackCurrent, ct);
            if (!IsCurrent()) return;
            if (result.Url == null)
            {
                ShowToast(result.Error ?? "此档音质加载失败，已恢复当前音轨");
                return;
            }
            switched = true;
            SavePreference();
            _actualQualityTrackId = track.Id;
            _actualQualitySource = track.Source;
            _actualTrackQuality = result.ActualQuality;
            string actual = result.ActualQuality != null ? QualityName(source, result.ActualQuality, track) :
                _player.DescribeAudio(track)?.Badge ?? "已接入新音轨";
            if (quality != MediaIdentity.DefaultQuality && result.ActualQuality != null && result.ActualQuality != quality)
                ShowToast($"实际返回 {actual}，目标为 {QualityName(source, quality, track)}");
            else
                ShowToast(actual);
            _ = PrefetchNextTrackUrlAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (IsCurrent()) ShowToast(error.Message); }
        finally
        {
            if (ReferenceEquals(_qualityChangeCts, request))
            {
                _qualityChangeCts = null;
                _player.EndQualitySwitch(track, switched);
                UpdateQualityBadgeTexts();
            }
        }
    }

    private IMusicProvider? PlaybackProvider(TrackItem track) => track.Source == MusicSource.Script
        ? _scripts?.ForTrack(track) : FindSource(track.ProviderId);

    private PlaybackCacheKey CapturePlaybackKey(TrackItem track) => new(track.Source, track.Id,
        GetPreferredQuality(track.ProviderId, track.Source == MusicSource.Script ? PlaybackProvider(track) : null),
        _playbackRevisions.Get(track.ProviderId), track.ProviderId,
        track.Source == MusicSource.Bilibili ? _bilibili.SessionRevision : -1) { ResolverId = track.ResolverId };

    private bool IsPlaybackCurrent(PlaybackCacheKey key) => _playbackRevisions.IsCurrent(key) &&
        (key.SessionRevision < 0 || key.SessionRevision == _bilibili.SessionRevision);

    private void InvalidateMatchSources()
    {
        ++_matchRevision;
        _matchPages?.Clear();
        _checkedSongs.Clear();
        _playlistCheck?.Cancel();
    }

    private void SourceChanged(string providerId, string? previousId = null)
    {
        InvalidateMatchSources();
        InvalidatePlaybackArtifacts(providerId);
        if (previousId != null && previousId != providerId) InvalidatePlaybackArtifacts(previousId);
        if (providerId.StartsWith("lx-", StringComparison.Ordinal) || previousId?.StartsWith("lx-", StringComparison.Ordinal) == true)
        {
            foreach (string id in ScriptRegistry.CatalogueIds())
                InvalidatePlaybackArtifacts(id);
        }
        _lyricsMatcher.ClearMisses();
    }

    private void InvalidatePlaybackArtifacts(string providerId)
    {
        _playbackRevisions.Advance(providerId);
        foreach (var key in _streamCache.Keys.Where(key => key.ProviderId == providerId).ToArray())
            _streamCache.Remove(key);
        if (_prefetchedUrl is { } cached && cached.Resolution.Key.ProviderId == providerId)
            _prefetchedUrl = null;
        if (_audioPrefetchKey?.ProviderId == providerId)
        {
            _audioPrefetchCts?.Cancel();
            _audioPrefetchKey = null;
        }
        foreach (var key in _bufferedAudio.Keys.Where(key => key.ProviderId == providerId).ToArray())
        {
            string path = _bufferedAudio[key].Path;
            _bufferedAudio.Remove(key);
            if (path != _workingAudioFile) TryDeleteAudio(path);
        }
        _player.InvalidateStalePreload();
    }

    private Task<PlaybackResolution> ResolvePlayUrlAsync(TrackItem track, PlaybackCacheKey key,
        CancellationToken ct, bool forceRefresh = false) =>
        ResolveStreamAsync(track, key, ct, forceRefresh, strictQuality: false);

    private SharedRequests<(PlaybackCacheKey, bool, bool), PlaybackResolution>? _streamRequests;

    private Task<PlaybackResolution> ResolveStreamAsync(TrackItem track, PlaybackCacheKey key,
        CancellationToken ct, bool forceRefresh, bool strictQuality)
    {
        if (track.Source != MusicSource.Script)
            return FetchStreamAsync(track, key, ct, forceRefresh, strictQuality);
        return (_streamRequests ??= new()).RunAsync((key, forceRefresh, strictQuality),
            token => FetchStreamAsync(track, key, token, forceRefresh, strictQuality), ct);
    }

    private async Task<PlaybackResolution> FetchStreamAsync(TrackItem track, PlaybackCacheKey key,
        CancellationToken ct, bool forceRefresh, bool strictQuality)
    {
        if (track.Source == MusicSource.Local)
            return await Task.Run(() => LocalMusic.Resolve(track, key), ct);
        if (PlaybackProvider(track) is not { } source)
            return new(key, null, Error: "音源已停用或尚未安装");
        if (forceRefresh) _streamCache.Remove(key);
        MediaStream stream;
        if (_streamCache.TryGetValue(key, out var hit) && hit.Until > DateTimeOffset.UtcNow)
            stream = hit.Stream;
        else
        {
            stream = source switch
            {
                BilibiliApiClient bili => await bili.ResolveAsync(track, key.Quality, ct, forceRefresh),
                ScriptMusicProvider script => await script.ResolveAsync(track, key.Quality, ct, strictQuality),
                _ => await source.ResolveAsync(track, key.Quality, ct)
            };
            ct.ThrowIfCancellationRequested();
            if (stream.Url != null && IsPlaybackCurrent(key))
            {
                var until = DateTimeOffset.UtcNow.AddMinutes(4);
                if (stream.Expires is { } expires && expires.AddSeconds(-20) < until) until = expires.AddSeconds(-20);
                if (_streamCache.Count >= 64) _streamCache.Remove(_streamCache.MinBy(pair => pair.Value.Until).Key);
                _streamCache[key] = (stream, until);
            }
        }
        string? url = stream.Url == null ? null :
            track.Source == MusicSource.Bilibili ? AudioTransport.FormatNativeUrl(stream) : stream.Url;
        return new(key, url, stream.ActualQuality, stream.Error, stream);
    }

    private async Task<PlaybackResolution> PrepareBufferedPlaybackAsync(TrackItem track, PlaybackResolution resolved,
        CancellationToken ct, bool forceRefresh = false)
    {
        if (!forceRefresh && _bufferedAudio.TryGetValue(resolved.Key, out var cached) && File.Exists(cached.Path))
            return resolved with { Url = cached.Path, ActualQuality = cached.ActualQuality };
        if (!forceRefresh && _audioPrefetchTask is { IsCompleted: false } pending && _audioPrefetchKey == resolved.Key)
        {
            await pending.WaitAsync(ct);
            if (_bufferedAudio.TryGetValue(resolved.Key, out var ready) && File.Exists(ready.Path))
                return resolved with { Url = ready.Path, ActualQuality = ready.ActualQuality };
        }
        var file = await _audioTransport.BufferAsync(resolved.Stream, ct);

        if (!IsPlaybackCurrent(resolved.Key) && file != null)
        {
            TryDeleteAudio(file);
            file = null;
        }
        return resolved with { Url = file };
    }

    private static void TryDeleteAudio(string? filename)
    {
        if (filename == null) return;
        try { File.Delete(filename); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task SeekNetworkAudioAsync(TrackItem track, TimeSpan position)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_playTrackCts?.Token ?? CancellationToken.None);
        _streamSeekCts = request;
        var ct = request.Token;
        var key = CapturePlaybackKey(track);
        bool rangedSeek = track.Source == MusicSource.Bilibili;
        bool switched = false;
        bool IsCurrent() => !ct.IsCancellationRequested && IsPlaybackCurrent(key) && ReferenceEquals(_player.CurrentTrack, track);
        try
        {
            if (rangedSeek)
            {
                _player.BeginQualitySwitch(track);
                _player.Seek(position);
                position = _player.Position;
            }
            var resolved = await ResolvePlayUrlAsync(track, key, ct);
            if (!IsCurrent()) return;
            if (resolved.Url is { } streamUrl &&
                await _player.SwitchQualityKeepingPositionAsync(track, streamUrl, position, _player.PlayWhenReady,
                    false, IsCurrent, ct, OpenManagedStream(resolved, seekable: true)))
            {
                if (IsCurrent())
                {
                    switched = true;
                    _actualQualityTrackId = track.Id;
                    _actualQualitySource = track.Source;
                    _actualTrackQuality = resolved.ActualQuality;
                    UpdateQualityBadgeTexts();
                }
                return;
            }
            if (!IsCurrent()) return;
            var buffered = await PrepareBufferedPlaybackAsync(track, resolved, ct);
            if (!IsCurrent()) return;
            if (buffered.Url is not { } file || !File.Exists(file))
            {
                ShowToast("未能缓冲到指定位置");
                return;
            }
            if (!await _player.SwitchQualityKeepingPositionAsync(track, file, position, _player.PlayWhenReady, true, IsCurrent, ct) || !IsCurrent())
                return;

            switched = true;
            if (_workingAudioFile != file) TryDeleteAudio(_workingAudioFile);
            _workingAudioFile = file;
            _bufferedAudio[key] = new(file, buffered.ActualQuality);
            TrimBufferedAudio(key);
            _actualQualityTrackId = track.Id;
            _actualQualitySource = track.Source;
            _actualTrackQuality = buffered.ActualQuality;
            UpdateQualityBadgeTexts();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) { if (IsCurrent()) ShowToast(error.Message); }
        finally
        {
            if (ReferenceEquals(_streamSeekCts, request))
            {
                _streamSeekCts = null;
                if (rangedSeek && _qualityChangeCts == null) _player.EndQualitySwitch(track, switched);
            }
        }
    }
}
