using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Windows;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private CancellationTokenSource? _playlistCheck;
    private readonly CancellationTokenSource _libraryLifetime = new();
    private readonly HashSet<long> _matchingImports = [];
    private readonly Dictionary<long, DateTime> _checkedSongs = [];
    private readonly SemaphoreSlim _backgroundProbe = new(1);
    private int _matchRevision;
    private static bool NetworkAvailable => NetworkInterface.GetIsNetworkAvailable();

    private void PlaybackPolicy_Click(object sender, RoutedEventArgs e)
    {
        _settings.SkipFailedTracks = SkipFailedToggle.IsChecked == true;
        _settings.RepairFailedTracks = RepairFailedToggle.IsChecked == true;
        AppSettingsService.Save(_settings);
        _checkedSongs.Clear();
        if (!_settings.RepairFailedTracks) _playlistCheck?.Cancel();
    }

    private void SetIssue(TrackItem track, string? reason)
    {
        if (track.UnavailableReason == reason && reason != null) return;
        _library.SetIssue(track, reason);
        foreach (var row in _allTracksInView.Concat(_player.Queue).Where(t => SongIdentity.Same(t, track)))
            row.UnavailableReason = reason;
    }

    private void RememberHealthy(TrackItem track)
    {
        if (_checkedSongs.Count >= 2048) _checkedSongs.Clear();
        _checkedSongs[track.Id] = DateTime.UtcNow;
        if (track.IsUnavailable || _allTracksInView.Any(t => t.IsUnavailable && SongIdentity.Same(t, track)))
            SetIssue(track, null);
    }

    private string SourceLabel(TrackItem track) => track.Source switch
    {
        MusicSource.Local => "本地音乐",
        MusicSource.Bilibili => "B 站",
        _ => PlaybackProvider(track)?.Name ?? "待匹配"
    };

    private bool ApplyRepair(TrackItem old, TrackItem next, bool playing = false)
    {
        int count = _library.ReplaceTrack(old, next);
        bool albumRow = _detail is { IsBilibili: false } && _allTracksInView.Any(t => SongIdentity.Same(t, old));
        if (count == 0 && !playing && !albumRow) return false;
        bool queued = _player.Queue.Any(t => SongIdentity.Same(t, old));
        if (!playing && queued) _player.ReplaceQueueTrack(old, next);
        if (SongIdentity.Same(old, next)) _streamCache.Remove(CapturePlaybackKey(old));
        if (_pendingResumeTrack is { } pending && SongIdentity.Same(pending, old)) _pendingResumeTrack = next;
        if (_settings.LastTrack is { } saved && saved.ProviderId == old.ProviderId && saved.ItemId == old.ItemId)
        {
            _settings.LastTrack = SavedTrackSnapshot.FromTrack(next);
            AppSettingsService.SaveAsync(_settings);
        }
        if (_recentTracks.Any(t => SongIdentity.Same(t, old)))
        {
            _recentTracks = _recentTracks.Select(t => SongIdentity.Same(t, old) ? next : t).DistinctBy(t => t.Id).ToList();
            try { SaveRecentHistory(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { DiagnosticLogger.Warn("History", ex.GetType().Name); }
        }
        if (count > 0 || albumRow)
        {
            if (count > 0) RefreshLocalPlaylists();
            if (albumRow || _localPlaylistId > 0 && _allTracksInView.Any(t => SongIdentity.Same(t, old)))
            {
                var scroll = FindDescendant<System.Windows.Controls.ScrollViewer>(TracksListBox);
                double offset = scroll?.VerticalOffset ?? 0;
                var updated = _allTracksInView.Select(t => SongIdentity.Same(t, old) ? next : t).ToList();
                if (!albumRow) updated = updated.DistinctBy(t => t.Id).ToList();
                if (_picked.Remove((old.ProviderId, old.ItemId)))
                    _picked[(next.ProviderId, next.ItemId)] = next;
                _allTracksInView = updated;
                SyncPlayingFlags(updated);
                ApplyPlaylistFilter(PlaylistFilterBox.Text);
                if (offset > 0) scroll?.ScrollToVerticalOffset(offset);
                if (!albumRow && _createdPlaylists.FirstOrDefault(p => p.Id == _localPlaylistId) is { } list)
                    SetHeroCover(FindPlaylistCover(list, _allTracksInView));
            }
            SyncLikedFlags(_allTracksInView);
            SyncLikedFlags([next]);
            UpdateBigLikeVisual(_player.CurrentTrack);
            if (queued && _player.CurrentTrack is { } active) SaveLastQueueIfChanged(active.Id, force: true);
        }
        RememberHealthy(next);
        return true;
    }

    private void SaveRecentHistory()
    {
        Directory.CreateDirectory(MediaIdentity.DataDirectory);
        string staging = RecentTracksPath + ".new";
        File.WriteAllText(staging, System.Text.Json.JsonSerializer.Serialize(_recentTracks));
        File.Move(staging, RecentTracksPath, overwrite: true);
    }

    private static bool Transient(string? error) => error != null &&
        new[] { "超时", "频繁", "繁忙", "网络", "登录", "限流", "请求失败", "限制了请求", "稍后重试",
            "-352", "-412", "-509", "timeout", "429", "ECONN", "503", "502" }
            .Any(word => error.Contains(word, StringComparison.OrdinalIgnoreCase));

    private async Task<bool?> ProbeTrackAsync(TrackItem track, CancellationToken ct, bool refresh = false)
    {
        if (track.ProviderId == SongIdentity.Pending) return false;
        if (track.Source != MusicSource.Local && !NetworkAvailable) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(9));
        try
        {
            var key = CapturePlaybackKey(track);
            var value = await ResolvePlayUrlAsync(track, key, deadline.Token, refresh);
            if (!IsPlaybackCurrent(key)) return null;
            if (value.Url == null) return Transient(value.Error) ? null : false;
            if (track.Source == MusicSource.Local) return true;
            if (value.Stream == null) return null;
            bool? result = await _audioTransport.ProbeAsync(value.Stream, deadline.Token);
            if (result != true) _streamCache.Remove(key);
            return IsPlaybackCurrent(key) ? result : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            return ex is InvalidOperationException && !Transient(ex.Message) ? false : null;
        }
    }

    private sealed class MatchSearch
    {
        public bool Inconclusive;
        public int Page = 1;
        public bool HasMore;
    }

    private static bool CanMatchPlatform(TrackItem song) =>
        song.Source != MusicSource.Bilibili && song.ProviderId != MediaIdentity.Bilibili;

    private bool IsMatchSourceEnabled(MatchSource source) => _scripts.MatchSources(pinResolver: true)
        .Any(s => s.Provider.Id == source.Provider.Id && s.Resolver == source.Resolver);

    // Local matches come exclusively from folders already registered on this computer.
    // A portable file cannot nominate executable code, a stream URL, or a filesystem path.
    private async IAsyncEnumerable<TrackItem> CandidatesAsync(TrackItem original, MatchSearch status,
        [EnumeratorCancellation] CancellationToken ct, string? manualQuery = null, MatchSource? only = null)
    {
        bool manual = manualQuery != null;
        if (!CanMatchPlatform(original)) yield break;
        if (only != null && !IsMatchSourceEnabled(only)) yield break;
        int revision = _matchRevision;
        string query = manualQuery ?? $"{original.Name} {original.Artists}".Trim();
        var seen = new HashSet<(long, string?)>();
        bool Eligible(TrackItem candidate) =>
            (!SongIdentity.Same(original, candidate) || candidate.ResolverId != original.ResolverId || manual ||
                only != null && original.IsUnavailable) &&
            (manual || SongIdentity.Match(original, candidate) >= 95) && seen.Add((candidate.Id, candidate.ResolverId));

        if (only == null)
        {
            var locals = _musicFolders.SelectMany(f => f.Tracks).Where(t =>
                (!manual || query.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
                    (t.Name + " " + t.Artists).Contains(word, StringComparison.OrdinalIgnoreCase))) && Eligible(t))
                .OrderByDescending(t => SongIdentity.Match(original, t))
                .Skip((status.Page - 1) * 12).Take(13).ToList();
            if (manual && locals.Count > 12) status.HasMore = true;
            foreach (var local in locals.Take(12))
            {
                ct.ThrowIfCancellationRequested();
                if (await ProbeTrackAsync(local, ct) == true) yield return local;
            }
        }
        if (!NetworkAvailable) { status.Inconclusive = true; yield break; }
        List<MatchSource> sources = only != null ? [only] : _scripts.MatchSources()
            .OrderByDescending(s => s.Provider.Id == original.ProviderId && s.Resolver != original.ResolverId)
            .ThenByDescending(s => s.Provider.Id == _settings.BrowseProvider).ToList();
        var pages = new Dictionary<string, TrackPage>();
        foreach (var (source, resolver) in sources)
        {
            ct.ThrowIfCancellationRequested();
            if (revision != _matchRevision) { status.Inconclusive = true; yield break; }
            if (!pages.TryGetValue(source.Id, out var page))
            {
                using var search = CancellationTokenSource.CreateLinkedTokenSource(ct);
                search.CancelAfter(TimeSpan.FromSeconds(7));
                try
                {
                    pages[source.Id] = page = await source.SearchAsync(query, status.Page, search.Token);
                    if (manual && page.HasMore) status.HasMore = true;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
                {
                    status.Inconclusive = true;
                    continue;
                }
            }
            foreach (var row in page.Tracks.OrderByDescending(t => SongIdentity.Match(original, t)).Take(manual ? 250 : 5))
            {
                ct.ThrowIfCancellationRequested();
                if (revision != _matchRevision) { status.Inconclusive = true; yield break; }
                // Each resolver needs its own identity. Never mutate a queued search result.
                var candidate = SavedTrackSnapshot.FromTrack(row).ToTrackItem();
                candidate.ResolverId = resolver;
                if (!Eligible(candidate)) continue;
                if (manual) { yield return candidate; continue; }
                var available = await ProbeTrackAsync(candidate, ct, refresh: only != null);
                ct.ThrowIfCancellationRequested();
                if (available == null) status.Inconclusive = true;
                if (available == true && revision == _matchRevision) yield return candidate;
            }
        }
    }

    // Explicit replacements stay on the chosen script/platform, even if other catalogues
    // have a closer match. Only remove a row once the permanent library write succeeds.
    internal async Task<int> ReplaceMatchesAsync(List<TrackItem> remaining, MatchSource source,
        Action<int, TrackItem> progress, CancellationToken ct)
    {
        int revision = _matchRevision, done = 0, alreadyMatched = 0;
        foreach (var song in remaining.ToArray())
        {
            ct.ThrowIfCancellationRequested();
            if (!CanMatchPlatform(song)) continue;
            if (revision != _matchRevision || !IsMatchSourceEnabled(source)) break;
            progress(++done, song);
            if (!song.IsUnavailable && song.ProviderId == source.Provider.Id &&
                (song.ResolverId == null || song.ResolverId == source.Resolver))
            {
                remaining.Remove(song);
                alreadyMatched++;
                continue;
            }
            if (BusyWith(song)) continue;
            await foreach (var candidate in CandidatesAsync(song, new(), ct, only: source))
            {
                ct.ThrowIfCancellationRequested();
                if (revision == _matchRevision && IsMatchSourceEnabled(source) && !BusyWith(song) && ApplyRepair(song, candidate))
                    remaining.Remove(song);
                break;
            }
        }
        return alreadyMatched;
    }

    private bool BusyWith(TrackItem t) => _player.CurrentTrack is { } current && SongIdentity.Same(current, t) &&
        (_player.IsPlaying || _startingTrackCts != null || _player.HasLoadedTrack(current));

    private async Task<bool> CheckSavedTrackAsync(TrackItem track, CancellationToken ct, bool importing)
    {
        await _backgroundProbe.WaitAsync(ct);
        try
        {
            if (BusyWith(track)) return false;
            int revision = _matchRevision;
            var available = await ProbeTrackAsync(track, ct);
            ct.ThrowIfCancellationRequested();
            if (revision != _matchRevision || BusyWith(track)) return false;
            if (available == true) { RememberHealthy(track); return false; }
            if (available == null) return false;
            if (track.Source == MusicSource.Script && PlaybackProvider(track) != null && !track.IsUnavailable)
            {
                // An expired URL alone is not evidence of a removed song.
                var retried = await ProbeTrackAsync(track, ct, true);
                if (retried == true) { RememberHealthy(track); return false; }
                if (retried == null) return false;
            }
            var status = new MatchSearch();
            if (importing || _settings.RepairFailedTracks)
            {
                await foreach (var candidate in CandidatesAsync(track, status, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if (revision != _matchRevision || BusyWith(track)) return false;
                    return ApplyRepair(track, candidate);
                }
            }
            ct.ThrowIfCancellationRequested();
            if (revision == _matchRevision && !BusyWith(track) && (!status.Inconclusive || track.ProviderId == SongIdentity.Pending ||
                track.Source == MusicSource.Local || PlaybackProvider(track) == null))
                SetIssue(track, "未找到可用音源，点击重新匹配");
            return false;
        }
        finally { _backgroundProbe.Release(); }
    }

    private async Task CheckOpenedPlaylistAsync(long id, List<TrackItem> tracks)
    {
        _playlistCheck?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_libraryLifetime.Token);
        _playlistCheck = request;
        var ct = request.Token;
        try
        {
            await Task.Delay(600, ct);
            int fixedCount = 0;
            foreach (var t in tracks.OrderByDescending(t => t.IsUnavailable || t.Source == MusicSource.Local))
            {
                if (_localPlaylistId != id || !IsVisible || _isInLowPowerBackground) break;
                if (_matchingImports.Contains(t.Id) ||
                    t.Source != MusicSource.Local && _checkedSongs.TryGetValue(t.Id, out var last) &&
                    DateTime.UtcNow - last < TimeSpan.FromMinutes(30)) continue;
                if (await CheckSavedTrackAsync(t, ct, false)) fixedCount++;
                if (t.Source != MusicSource.Local) await Task.Delay(500, ct);
            }
            if (fixedCount > 0 && _localPlaylistId == id) ShowToast($"已为 {fixedCount} 首歌曲更换音源");
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { DiagnosticLogger.Warn("Playlist", e.GetType().Name); }
        finally { if (_playlistCheck == request) _playlistCheck = null; }
    }
}
