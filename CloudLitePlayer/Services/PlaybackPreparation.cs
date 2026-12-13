using System.Collections.Concurrent;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal readonly record struct PlaybackCacheKey(MusicSource Source, long Id, string Quality,
    int SourceRevision, string ProviderId = "", long SessionRevision = -1)
{
    public string? ResolverId { get; init; }
    public bool IsTrack(TrackItem track) => Source == track.Source && Id == track.Id && ProviderId == track.ProviderId && ResolverId == track.ResolverId;
}

internal sealed class PlaybackRevisions
{
    private readonly ConcurrentDictionary<string, int> _revisions = new(StringComparer.Ordinal);

    public int Get(string provider) => _revisions.GetValueOrDefault(provider);
    public void Advance(string provider) => _revisions.AddOrUpdate(provider, 1, (_, count) => count + 1);
    public bool IsCurrent(PlaybackCacheKey key) => key.SourceRevision == Get(key.ProviderId);
}

internal sealed record PlaybackResolution(PlaybackCacheKey Key, string? Url,
    string? ActualQuality = null, string? Error = null, MediaStream? Stream = null);
internal sealed record PrefetchedPlayback(PlaybackResolution Resolution, DateTime At);
internal sealed record BufferedPlayback(string Path, string? ActualQuality);

internal static class PlaybackPreparation
{
    public static async Task<PlaybackResolution> PrepareAsync(
        Func<PlaybackCacheKey> capture,
        Func<PlaybackCacheKey, CancellationToken, Task<PlaybackResolution>> resolve,
        Func<PlaybackResolution, CancellationToken, Task<PlaybackResolution>> prepare,
        Func<PlaybackCacheKey, bool> isCurrent, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var resolved = await resolve(capture(), ct);
            ct.ThrowIfCancellationRequested();
            if (!isCurrent(resolved.Key)) continue;
            if (string.IsNullOrEmpty(resolved.Url)) return resolved;
            var prepared = await prepare(resolved, ct);
            ct.ThrowIfCancellationRequested();
            if (isCurrent(prepared.Key)) return prepared;
        }
    }
}
