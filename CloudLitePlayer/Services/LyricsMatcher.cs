using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal sealed record LyricSource(string Id, string Name,
    Func<LyricQuery, bool, CancellationToken, Task<IReadOnlyList<LyricCandidate>>> Search);

internal sealed partial class LyricsMatcher : IDisposable
{
    private readonly HttpClient _client = SourceHttp.CreateClient();
    private readonly Dictionary<(string Provider, string Item), DateTimeOffset> _misses = new();

    internal IReadOnlyList<LyricSource> Sources(ScriptRegistry scripts)
    {
        var sources = new List<LyricSource>();
        foreach (var provider in scripts.LyricProviders())
        {
            sources.Add(new("provider:" + provider.Id, provider.Name, (query, manual, token) =>
                provider.CataloguePlatform == null ? provider.SearchLyricsAsync(query, token)
                    : SearchCatalogueAsync(provider, query, manual, token)));
        }
        sources.Add(new("lrclib", "LRCLIB", (query, _, token) => SearchLrcLibAsync(query, token)));
        return sources;
    }

    internal static async Task<LocalLibrary.SavedLyric?> ResolveAsync(TrackItem track, LocalLibrary library,
        Func<Task<LyricText?>> searchOnline, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var saved = library.GetLyric(track);
        if (saved?.Bound == 1) return saved;

        var lyric = await LocalMusic.ReadLyricsAsync(track, ct);
        ct.ThrowIfCancellationRequested();
        var cached = saved?.Value;
        if (lyric == null)
        {
            // A removed local file or tag must not survive as a stale automatic match.
            if (cached != null && cached.Source is not (LocalMusic.SidecarSource or LocalMusic.EmbeddedSource) &&
                IsUsable(cached)) return saved;
            lyric = await searchOnline();
            ct.ThrowIfCancellationRequested();
        }
        if (lyric == null) return null;
        if (lyric != cached) library.SaveLyric(track, lyric, 0, false);
        // A manual selection made while reading the file or searching still wins.
        return library.GetLyric(track);
    }

    public async Task<LyricText?> FindAsync(TrackItem track, IMusicProvider? origin,
        IReadOnlyList<LyricSource> sources, CancellationToken ct, bool force = false)
    {
        ct.ThrowIfCancellationRequested();
        var key = (track.ProviderId, track.ItemId);
        if (!force && _misses.TryGetValue(key, out var miss) && miss > DateTimeOffset.UtcNow) return null;
        LyricText? original = null;
        if (origin != null)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var own = await origin.GetLyricsAsync(track, deadline.Token).WaitAsync(deadline.Token);
                if (own != null && IsUsable(own))
                {
                    original = own with { Source = origin.Name };
                    if (DesktopWordTiming.HasUsableWords(original)) return original;
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }

        var query = Query(track);
        if (Normalize(query.Title).Length == 0 || query.DurationSeconds <= 0) return original;
        // Let the player start resolving audio before starting catalogue workers.
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        if (original != null)
        {
            // The current platform was already queried by exact song ID. LRCLIB
            // supplies line timings only, so neither can improve this fallback.
            sources = sources.Where(s => s.Id != "lrclib" &&
                (origin is not ScriptMusicProvider { CataloguePlatform: not null } || s.Id != "provider:" + origin.Id)).ToArray();
        }
        var candidates = await SearchAsync(query, sources, ct, manual: false, hasFallback: original != null);
        ct.ThrowIfCancellationRequested();
        var selected = Select(query, candidates, original);
        if (selected == null)
        {
            if (_misses.Count > 256) _misses.Clear();
            _misses[key] = DateTimeOffset.UtcNow.AddMinutes(2);
        }
        else _misses.Remove(key);
        return selected;
    }

    // One slow or broken service cannot discard another service's synchronized lyrics.
    // Report each source independently so the user can preview results while others load.
    internal async Task<IReadOnlyList<LyricCandidate>> SearchAsync(LyricQuery query,
        IReadOnlyList<LyricSource> sources, CancellationToken ct, bool manual = true,
        Action<LyricSource, IReadOnlyList<LyricCandidate>>? completed = null, bool hasFallback = false)
    {
        using var slots = new SemaphoreSlim(3);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(manual ? 18 : hasFallback ? 2.5 : 8));
        async Task<IReadOnlyList<LyricCandidate>> Fetch(LyricSource source)
        {
            IReadOnlyList<LyricCandidate> results = [];
            try
            {
                await slots.WaitAsync(budget.Token);
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(manual ? 10 : 5));
                    var found = await source.Search(query, manual, deadline.Token).WaitAsync(deadline.Token);
                    var usable = found.Where(row => !string.IsNullOrWhiteSpace(row.Title) && IsUsable(row.Text))
                        .Where(row => manual || Matches(query, row));
                    results = usable
                        .OrderByDescending(row => Relevance(query, row)).ThenBy(row => Distance(query, row))
                        .GroupBy(row => (row.Text.Lyric, Artist: Normalize(row.Artist))).Take(25)
                        .Select(group => group.Count() == 1 ? group.First() :
                            group.FirstOrDefault(row => DesktopWordTiming.HasUsableWords(row.Text)) ?? group.First())
                        .Select(row => row with { Source = source.Name, Text = row.Text with { Source = source.Name } }).ToList();
                    // A plain result must not cancel a slower word-synced match.
                    // Unknown singers still need a cross-source ambiguity check.
                    if (!manual && query.Artist.Length > 0 &&
                        results.Any(row => Distance(query, row) <= 1 && DesktopWordTiming.HasUsableWords(row.Text)))
                        budget.Cancel();
                }
                finally { slots.Release(); }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            ct.ThrowIfCancellationRequested();
            completed?.Invoke(source, results);
            return results;
        }
        return (await Task.WhenAll(sources.Select(Fetch))).SelectMany(rows => rows).ToArray();
    }

    private static async Task<IReadOnlyList<LyricCandidate>> SearchCatalogueAsync(IMusicProvider provider,
        LyricQuery query, bool manual, CancellationToken ct)
    {
        // Resolve a platform-specific song ID before calling its own timed-lyrics API.
        // Artist remains a ranking constraint even when the recording uses different separators.
        var artist = SplitArtists(query.Artist).FirstOrDefault() ?? "";
        string term = artist.Length == 0 ? query.Title : $"{query.Title} {artist}";
        var page = await provider.SearchAsync(term, 1, ct);
        if (page.Tracks.Count == 0 && artist.Length > 0)
            page = await provider.SearchAsync(query.Title, 1, ct);
        string title = Normalize(query.Title);
        var relevant = page.Tracks.Where(track => Normalize(track.Name) is { Length: > 0 } name &&
            (name.Contains(title, StringComparison.Ordinal) || title.Contains(name, StringComparison.Ordinal))).ToList();
        if (provider is ScriptMusicProvider { CataloguePlatform: "mg" })
            await CatalogueLyrics.FillMiguDurationsAsync(relevant, ct);
        var ranked = relevant.Select(track => (Track: track, Row: new LyricCandidate(track.Name,
                track.Artists, track.DurationMs / 1000d, new(""), provider.Name)))
            .Where(hit => manual || Matches(query, hit.Row))
            .OrderByDescending(hit => Relevance(query, hit.Row))
            .ThenBy(hit => Distance(query, hit.Row))
            .DistinctBy(hit => hit.Track.ItemId).Take(manual ? 4 : 2).ToList();
        var candidates = new List<LyricCandidate>();
        foreach (var hit in ranked)
        {
            ct.ThrowIfCancellationRequested();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var text = await provider.GetLyricsAsync(hit.Track, attempt.Token);
                if (text == null || !IsUsable(text)) continue;
                candidates.Add(hit.Row with { Text = text });
                if (!manual && DesktopWordTiming.HasUsableWords(text)) break;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }
        return candidates;
    }

    private async Task<IReadOnlyList<LyricCandidate>> SearchLrcLibAsync(LyricQuery query, CancellationToken ct)
    {
        string parameters = query.Artist.Length == 0
            ? "q=" + Uri.EscapeDataString(query.Title)
            : "track_name=" + Uri.EscapeDataString(query.Title) + "&artist_name=" + Uri.EscapeDataString(query.Artist);
        using var response = await SourceHttp.SendAsync(_client, "https://lrclib.net/api/search?" + parameters,
            ct, headers: new Dictionary<string, string> { ["User-Agent"] = "DDMusic/1.1" });
        if (!response.IsSuccessStatusCode) return [];
        using var doc = JsonDocument.Parse(await SourceHttp.ReadTextAsync(response.Content, 2 * 1024 * 1024, ct));
        return doc.RootElement.Rows().Take(30).Where(row => row.Str("syncedLyrics").Length > 0)
            .Select(row => new LyricCandidate(row.Str("trackName"), row.Str("artistName"), row.Number("duration"),
                new(row.Str("syncedLyrics")), "LRCLIB")).ToList();
    }

    internal static LyricQuery Query(TrackItem track)
    {
        string title = track.Name.Trim();
        string artist = track.Source == MusicSource.Bilibili ? "" : track.Artists;
        if (track.Source == MusicSource.Bilibili)
        {
            title = Promo().Replace(title, " ").Trim(' ', '-', '【', '】');
            if (title.Split(['|', '｜'], 2, StringSplitOptions.TrimEntries) is [var intro, { Length: > 0 } song]
                && Soundtrack().IsMatch(intro)) title = song;
            var quotedTitles = QuotedTitle().Matches(title);
            if (quotedTitles.Count > 0)
            {
                var quoted = quotedTitles.Count > 1 && Soundtrack().IsMatch(title) ? quotedTitles[^1] : quotedTitles[0];
                var before = title[..quoted.Index].Trim(' ', '-', '：', ':');
                if (before.Length is > 0 and <= 24 && !VersionTag().IsMatch(before) &&
                    !Soundtrack().IsMatch(before) && !before.Contains('】')) artist = before;
                title = quoted.Groups[1].Value;
            }
            else if (title.Split(" - ", 2) is [var left, var right])
            {
                artist = left.Trim();
                title = right.Trim();
            }
        }

        var version = VersionTag().Match(track.Name + " " + track.OriginalTitle);
        return new(title.Trim(), artist.Trim(), track.DurationMs / 1000.0, version.Success ? version.Value : null);
    }

    internal static bool IsUsable(LyricText text)
    {
        var lines = LrcParser.Parse(text.Lyric);
        return lines.Count > 0 && (lines.Count > 4 || !lines.Any(line => Placeholder().IsMatch(line.Text)));
    }

    internal static bool IsPlainText(string text) =>
        !string.IsNullOrWhiteSpace(text) && !Placeholder().IsMatch(text) &&
        text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(line => !line.StartsWith('[') && line.Any(char.IsLetterOrDigit));

    internal static double Distance(LyricQuery query, LyricCandidate row) =>
        query.DurationSeconds > 0 && row.DurationSeconds > 0
            ? Math.Abs(query.DurationSeconds - row.DurationSeconds) : double.MaxValue;

    internal static int Relevance(LyricQuery query, LyricCandidate row) =>
        (Normalize(query.Title) == Normalize(row.Title) ? 4 : 0) +
        (query.Artist.Length > 0 && SameArtists(query.Artist, row.Artist) ? 2 : 0) +
        (SameVersion(query, row) ? 1 : 0);

    private static bool Matches(LyricQuery query, LyricCandidate row) =>
        Normalize(query.Title) == Normalize(row.Title) &&
        (query.Artist.Length == 0 || SameArtists(query.Artist, row.Artist)) &&
        Distance(query, row) <= (query.Artist.Length == 0 ? 2 : 5) && SameVersion(query, row);

    private static bool SameVersion(LyricQuery query, LyricCandidate row)
    {
        string expected = VersionTag().Match(query.Version + " " + query.Title).Value;
        string actual = VersionTag().Match(row.Version + " " + row.Title).Value;
        return string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
    }

    internal static LyricText? Select(LyricQuery query, IEnumerable<LyricCandidate> candidates, LyricText? original = null)
    {
        var matches = candidates.Where(row => Matches(query, row) && IsUsable(row.Text))
            .OrderBy(row => Distance(query, row)).ToArray();
        if (matches.Length == 0 || (query.Artist.Length == 0 &&
            matches.Any(row => !SameArtists(row.Artist, matches[0].Artist)))) return original;
        return matches.FirstOrDefault(row => DesktopWordTiming.HasUsableWords(row.Text))?.Text
            ?? original ?? matches[0].Text;
    }

    private static string Normalize(string text) =>
        string.Concat(text.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static string[] SplitArtists(string name) =>
        name.Split(['/', '、', ';', '&', '，', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static bool SameArtists(string left, string right)
    {
        if (Normalize(left) == Normalize(right)) return true;
        var names = SplitArtists(left).Select(Normalize).Where(name => name.Length > 0).ToHashSet();
        return names.Count > 1 && names.SetEquals(SplitArtists(right).Select(Normalize).Where(name => name.Length > 0));
    }

    [GeneratedRegex(@"[【\[(（][^】\])）]*(?:高音质|超清|无损|完整版|官方MV|Hi-?Res|\dK|\d{2}FPS?)[^】\])）]*[】\])）]", RegexOptions.IgnoreCase)]
    private static partial Regex Promo();
    [GeneratedRegex(@"[《「『](.+?)[》」』]")]
    private static partial Regex QuotedTitle();
    [GeneratedRegex(@"(?:\bOST\b|主题曲|片头曲|片尾曲|插曲|剧情曲|幕间|原声)", RegexOptions.IgnoreCase)]
    private static partial Regex Soundtrack();
    [GeneratedRegex(@"现场|翻唱|伴奏|纯音乐|加速版|\blive\b|\bcover\b|\bremix\b", RegexOptions.IgnoreCase)]
    private static partial Regex VersionTag();
    [GeneratedRegex(@"暂无歌词|暂时没有歌词|纯音乐[，, ]*请欣赏|此歌曲为纯音乐|歌词暂不支持|no lyrics|instrumental only", RegexOptions.IgnoreCase)]
    private static partial Regex Placeholder();

    public void ClearMisses() => _misses.Clear();
    public void Dispose() => _client.Dispose();
}
