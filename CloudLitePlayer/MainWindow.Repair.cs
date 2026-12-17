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

    private bool ApplyRepair(TrackItem old, TrackItem next, bool playing = false) =>
        ApplyRepairs([(old, next)], playing).Count != 0;

    // Commit and notify once per small group. Database work and queue/UI changes stay on
    // the dispatcher; no partial UI state is published if the transaction rolls back.
    private List<TrackItem> ApplyRepairs(List<(TrackItem Old, TrackItem Next)> changes, bool playing = false)
    {
        if (changes.Count == 0) return [];
        var counts = _library.ReplaceTracks(changes);
        bool album = _detail is { IsBilibili: false };
        var accepted = changes.Where((pair, i) => counts[i] > 0 || playing ||
            album && _allTracksInView.Any(t => SongIdentity.Same(t, pair.Old))).ToList();
        if (accepted.Count == 0) return [];
        var replacements = new Dictionary<(string, string), TrackItem>();
        foreach (var (old, next) in accepted)
        {
            replacements[(old.ProviderId, old.ItemId)] = next;
            if (SongIdentity.Same(old, next)) _streamCache.Remove(CapturePlaybackKey(old));
        }
        bool Changed(TrackItem t) => replacements.ContainsKey((t.ProviderId, t.ItemId));
        TrackItem Replace(TrackItem t) => replacements.GetValueOrDefault((t.ProviderId, t.ItemId), t);

        bool queued = _player.Queue.Any(Changed);
        if (!playing && queued) _player.ReplaceQueueTracks(accepted);
        if (_pendingResumeTrack is { } pending) _pendingResumeTrack = Replace(pending);
        if (_settings.LastTrack is { } saved && replacements.TryGetValue((saved.ProviderId, saved.ItemId), out var resumed))
        {
            _settings.LastTrack = SavedTrackSnapshot.FromTrack(resumed);
            AppSettingsService.SaveAsync(_settings);
        }
        if (_recentTracks.Any(Changed))
        {
            _recentTracks = _recentTracks.Select(Replace).DistinctBy(t => t.Id).ToList();
            try { SaveRecentHistory(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { DiagnosticLogger.Warn("History", ex.GetType().Name); }
        }
        if (counts.Any(count => count > 0)) RefreshLocalPlaylists();
        if ((album || _localPlaylistId > 0) && _allTracksInView.Any(Changed))
        {
            var scroll = FindDescendant<System.Windows.Controls.ScrollViewer>(TracksListBox);
            double offset = scroll?.VerticalOffset ?? 0;
            var updated = _allTracksInView.Select(Replace);
            if (!album) updated = updated.DistinctBy(t => t.Id);
            foreach (var (old, next) in accepted)
                if (_picked.Remove((old.ProviderId, old.ItemId))) _picked[(next.ProviderId, next.ItemId)] = next;
            _allTracksInView = updated.ToList();
            SyncPlayingFlags(_allTracksInView);
            ApplyPlaylistFilter(PlaylistFilterBox.Text);
            if (offset > 0) scroll?.ScrollToVerticalOffset(offset);
            if (!album && _createdPlaylists.FirstOrDefault(p => p.Id == _localPlaylistId) is { } list)
                SetHeroCover(FindPlaylistCover(list, _allTracksInView));
        }
        SyncLikedFlags(_allTracksInView);
        SyncLikedFlags(replacements.Values);
        UpdateBigLikeVisual(_player.CurrentTrack);
        if (queued && _player.CurrentTrack is { } active) SaveLastQueueIfChanged(active.Id, force: true);
        foreach (var next in replacements.Values) RememberHealthy(next);
        return accepted.Select(pair => pair.Old).ToList();
    }

    private void SaveRecentHistory()
    {
        Directory.CreateDirectory(MediaIdentity.DataDirectory);
        string staging = RecentTracksPath + ".new";
        File.WriteAllText(staging, System.Text.Json.JsonSerializer.Serialize(_recentTracks));
        File.Move(staging, RecentTracksPath, overwrite: true);
    }

    private static bool Throttled(string? error) => error != null &&
        new[] { "429", "限流", "频繁", "限制了请求", "too many requests", "rate limit" }
            .Any(word => error.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static bool Transient(string? error) => error != null && (Throttled(error) ||
        new[] { "超时", "频繁", "繁忙", "网络", "登录", "限流", "请求失败", "限制了请求", "稍后重试",
            "-352", "-412", "-509", "timeout", "ECONN", "503", "502", "504", "401", "403", "API Key", "密钥" }
            .Any(word => error.Contains(word, StringComparison.OrdinalIgnoreCase)));

    internal static bool ShouldRefreshSource(string error, bool cached)
    {
        if (Throttled(error) || error.Contains("API Key", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("密钥") || error.Contains("登录")) return false;
        // Refresh stale links, but skip repeated work for definitive failures and outages.
        return cached || error.Contains("网络请求失败") || error.Contains("ECONN", StringComparison.OrdinalIgnoreCase);
    }

    private bool HasCachedUrl(TrackItem track) =>
        _streamCache != null && _streamCache.TryGetValue(CapturePlaybackKey(track), out var hit) && hit.Until > DateTimeOffset.UtcNow;

    private async Task<bool?> ProbeTrackAsync(TrackItem track, CancellationToken ct, bool refresh = false,
        MatchSearch? status = null, bool forPlayback = false)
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
            if (value.Url == null)
            {
                if (status != null && Throttled(value.Error)) status.RateLimited = true;
                return Transient(value.Error) ? null : false;
            }
            // During playback the real decoder validates the candidate before it can be saved.
            if (track.Source == MusicSource.Local || forPlayback) return true;
            if (value.Stream == null) return null;
            bool? result = await _audioTransport.ProbeAsync(value.Stream, deadline.Token,
                () => { if (status != null) status.RateLimited = true; });
            if (result != true) _streamCache.Remove(key);
            return IsPlaybackCurrent(key) ? result : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            if (status != null && Throttled(ex.Message)) status.RateLimited = true;
            return ex is InvalidOperationException && !Transient(ex.Message) ? false : null;
        }
    }

    private sealed class MatchSearch
    {
        public bool Inconclusive;
        public bool RateLimited;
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
        [EnumeratorCancellation] CancellationToken ct, string? manualQuery = null, MatchSource? only = null,
        bool forPlayback = false)
    {
        bool manual = manualQuery != null;
        if (!CanMatchPlatform(original)) yield break;
        if (only != null && !IsMatchSourceEnabled(only)) yield break;
        int revision = _matchRevision;
        string query = manualQuery ?? $"{original.Name} {original.Artists}".Trim();
        var seen = new HashSet<(long, string?)>();
        bool Eligible(TrackItem candidate, int score) =>
            (manual || score >= 95) &&
            (manual || only != null && original.IsUnavailable || !SongIdentity.Same(original, candidate)) &&
            seen.Add((candidate.Id, candidate.ResolverId));

        if (only == null)
        {
            var locals = _musicFolders.SelectMany(f => f.Tracks).Where(t =>
                (!manual || query.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
                    (t.Name + " " + t.Artists).Contains(word, StringComparison.OrdinalIgnoreCase))) &&
                    Eligible(t, manual ? 0 : SongIdentity.Match(original, t)))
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
            .OrderByDescending(s => s.Provider.Id == _settings.BrowseProvider).ToList();
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new List<Task<Queue<TrackItem>>>();
        int next = 0;
        try
        {
            while (pending.Count > 0 || next < sources.Count)
            {
                ct.ThrowIfCancellationRequested();
                if (revision != _matchRevision) { status.Inconclusive = true; yield break; }
                while (pending.Count < (_isInLowPowerBackground ? 1 : 3) && next < sources.Count)
                    pending.Add(FindAsync(sources[next++], race.Token));

                var ready = await Task.WhenAny(pending);
                pending.Remove(ready);
                var matches = await ready;
                if (revision != _matchRevision) { status.Inconclusive = true; yield break; }
                while (matches.TryDequeue(out var candidate))
                {
                    ct.ThrowIfCancellationRequested();
                    if (revision != _matchRevision) { status.Inconclusive = true; yield break; }
                    yield return candidate;
                    // Only reached if playback of the previous URL failed. Verify the next one.
                    if (!manual && matches.Count > 0)
                    {
                        pending.Add(VerifyNextAsync(matches, race.Token));
                        break;
                    }
                }
            }
        }
        finally { race.Cancel(); }

        async Task<Queue<TrackItem>> FindAsync(MatchSource source, CancellationToken token)
        {
            try
            {
                var page = await MatchPageAsync(source.Provider, query, status.Page, revision, token);
                token.ThrowIfCancellationRequested();
                if (manual && page.HasMore) status.HasMore = true;
                var matches = new Queue<TrackItem>();
                foreach (var row in page.Tracks.Select(t => (Track: t, Score: SongIdentity.Match(original, t)))
                    .OrderByDescending(t => t.Score).Take(manual ? 250 : 5))
                {
                    if (!manual && row.Score < 95) break;
                    // Never attach a resolver to a shared or cached catalogue entry.
                    var candidate = SavedTrackSnapshot.FromTrack(row.Track).ToTrackItem();
                    candidate.ResolverId = source.Resolver;
                    if (Eligible(candidate, row.Score)) matches.Enqueue(candidate);
                }
                return manual ? matches : await VerifyNextAsync(matches, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return new(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                status.Inconclusive = true;
                if (Throttled(ex.Message)) status.RateLimited = true;
                return new();
            }
        }

        async Task<Queue<TrackItem>> VerifyNextAsync(Queue<TrackItem> candidates, CancellationToken token)
        {
            try
            {
                while (candidates.TryPeek(out var item))
                {
                    var available = await ProbeTrackAsync(item, token, refresh: original.IsUnavailable && only != null,
                        status: status, forPlayback: forPlayback);
                    token.ThrowIfCancellationRequested();
                    if (available == true) break;
                    // Network failure or throttling is not a reason to probe four more versions on this source.
                    if (available == null) { status.Inconclusive = true; return new(); }
                    candidates.Dequeue();
                }
                return candidates;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return new(); }
        }
    }

    private readonly record struct MatchQuery(int Revision, string Provider, string Text, int Page);
    private Dictionary<MatchQuery, (DateTime Until, TrackPage Page)>? _matchPages;
    private SharedRequests<MatchQuery, TrackPage>? _matchRequests;

    private Task<TrackPage> MatchPageAsync(ScriptMusicProvider provider, string text, int page, int revision, CancellationToken ct)
    {
        var key = new MatchQuery(revision, provider.Id, text, page);
        var pages = _matchPages ??= [];
        if (pages.TryGetValue(key, out var hit) && hit.Until > DateTime.UtcNow) return Task.FromResult(hit.Page);
        return (_matchRequests ??= new()).RunAsync(key, async token =>
        {
            using var search = CancellationTokenSource.CreateLinkedTokenSource(token);
            search.CancelAfter(TimeSpan.FromSeconds(7));
            var result = await provider.SearchAsync(text, page, search.Token);
            search.Token.ThrowIfCancellationRequested();
            if (!_isInLowPowerBackground && _matchRevision == revision && result.Tracks.Count > 0)
            {
                if (pages.Count >= 48) pages.Remove(pages.MinBy(item => item.Value.Until).Key);
                pages[key] = (DateTime.UtcNow.AddMinutes(5), result);
            }
            return result;
        }, ct);
    }

    // Explicit replacements stay on the chosen script/platform, even if other catalogues
    // have a closer match. Only remove a row once the permanent library write succeeds.
    internal async Task<int> ReplaceMatchesAsync(List<TrackItem> remaining, MatchSource source,
        Action<int, TrackItem> progress, CancellationToken ct)
    {
        int revision = _matchRevision, done = 0, alreadyMatched = 0;
        var songs = new Queue<TrackItem>(remaining.Where(CanMatchPlatform));
        int parallel = 3, clean = 0, delay = 0;
        using var group = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (songs.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (revision != _matchRevision || !IsMatchSourceEnabled(source)) break;
                if (delay > 0)
                {
                    await Task.Delay(delay, ct);
                    if (revision != _matchRevision || !IsMatchSourceEnabled(source)) break;
                }
                var batch = new List<Task<(TrackItem Old, TrackItem? Next, bool Limited)>>();
                int limit = _isInLowPowerBackground ? 1 : parallel;
                while (batch.Count < limit && songs.TryDequeue(out var song))
                {
                    ct.ThrowIfCancellationRequested();
                    progress(++done, song);
                    if (!song.IsUnavailable && song.ProviderId == source.Provider.Id)
                    {
                        remaining.Remove(song);
                        alreadyMatched++;
                    }
                    else if (!BusyWith(song)) batch.Add(MatchAsync(song));
                }

                var results = await Task.WhenAll(batch);
                ct.ThrowIfCancellationRequested();
                if (revision != _matchRevision || !IsMatchSourceEnabled(source)) break;
                var verified = results.Where(pair => pair.Next != null && !BusyWith(pair.Old))
                    .Select(pair => (pair.Old, pair.Next!)).ToList();
                foreach (var saved in ApplyRepairs(verified)) remaining.Remove(saved);

                if (results.Any(pair => pair.Limited))
                {
                    parallel = 1;
                    clean = 0;
                    delay = Math.Min(8000, Math.Max(1500, delay * 2));
                }
                else if (parallel < 3 && ++clean >= 3)
                {
                    parallel++;
                    clean = delay = 0;
                }
            }
            return alreadyMatched;
        }
        finally { group.Cancel(); }

        async Task<(TrackItem Old, TrackItem? Next, bool Limited)> MatchAsync(TrackItem song)
        {
            var state = new MatchSearch();
            await foreach (var candidate in CandidatesAsync(song, state, group.Token, only: source))
                return (song, candidate, state.RateLimited);
            return (song, null, state.RateLimited);
        }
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
            bool cached = track.Source == MusicSource.Script && HasCachedUrl(track);
            var available = await ProbeTrackAsync(track, ct);
            ct.ThrowIfCancellationRequested();
            if (revision != _matchRevision || BusyWith(track)) return false;
            if (available == true) { RememberHealthy(track); return false; }
            if (available == null) return false;
            if (cached && PlaybackProvider(track) != null && !track.IsUnavailable)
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
