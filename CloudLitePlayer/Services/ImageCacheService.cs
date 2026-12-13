using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>
/// Dual-pool bounded LRU RAM cache (tiny thumbnails vs. large covers) + disk cache + in-flight deduplication.
/// Separates thumbnail entries from the few larger playback covers.
/// </summary>
public sealed class ImageCacheService : IDisposable
{
    private readonly HttpClient _http;
    private readonly CoverDiskCache _disk;
    private const int ThumbnailSize = 240;

    // Separate pools so large covers never pile up in RAM
    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapImage Image)>> _smallMap = new();
    private readonly LinkedList<(string Key, BitmapImage Image)> _smallLru = new();
    private const int MaxSmallEntries = 20;

    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapImage Image)>> _largeMap = new();
    private readonly LinkedList<(string Key, BitmapImage Image)> _largeLru = new();
    private const int MaxLargeEntries = 4;

    internal const int PlaybackArtworkSize = 1200;
    private const int StandardArtworkSize = 400;

    private readonly ConcurrentDictionary<string, Lazy<Task<BitmapImage?>>> _inFlight = new();
    private readonly ConcurrentDictionary<string, string> _albumCovers = new();
    private readonly SemaphoreSlim _decodeGate = new(3, 3);
    private readonly object _lock = new();

    public ImageCacheService(int limitMB = 500) : this(Path.Combine(MediaIdentity.DataDirectory, "covers"), limitMB) { }

    internal ImageCacheService(string diskCacheDirectory, int limitMB = 500)
    {
        _disk = new CoverDiskCache(diskCacheDirectory, LimitBytes(limitMB));
        _http = SourceHttp.CreateClient();
    }

    internal static int NormalizeLimit(int mb) => mb is >= 1 and <= 102400 ? mb : 500;
    private static long LimitBytes(int mb) => NormalizeLimit(mb) * 1024L * 1024;
    internal void SetDiskLimit(int mb) => _disk.SetLimit(LimitBytes(mb));
    private static bool IsLocal(string url) => url.StartsWith(TrackItem.LocalArtworkPrefix, StringComparison.Ordinal);
    private static int SizeFor(string url, int size) => IsLocal(url) ? ThumbnailSize : Math.Min(size, PlaybackArtworkSize);
    private static string DiskName(string key) => HashKey(key) + ".jpg";

    public BitmapImage? TryGetCached(string? url, int decodeSize = 320)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        decodeSize = SizeFor(url, decodeSize);
        var cacheKey = $"{url}#{decodeSize}";
        bool isSmall = decodeSize <= 100 || IsLocal(url);

        lock (_lock)
        {
            var map = isSmall ? _smallMap : _largeMap;
            var lru = isSmall ? _smallLru : _largeLru;
            if (map.TryGetValue(cacheKey, out var node))
            {
                lru.Remove(node);
                lru.AddFirst(node);
                _disk.Touch(DiskName(cacheKey));
                return node.Value.Image;
            }
        }
        return null;
    }

    public Task<BitmapImage?> GetImageAsync(string? url, int decodeSize = 320, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return Task.FromResult<BitmapImage?>(null);

        decodeSize = SizeFor(url, decodeSize);

        var ramHit = TryGetCached(url, decodeSize);
        if (ramHit != null)
            return Task.FromResult<BitmapImage?>(ramHit);

        var cacheKey = $"{url}#{decodeSize}";

        int generation = _disk.Generation;
        string request = $"{generation}:{cacheKey}";
        var task = _inFlight.GetOrAdd(request, _ => new Lazy<Task<BitmapImage?>>(() =>
            Task.Run(() => FetchAndDecodeCoreAsync(url, cacheKey, decodeSize, request, generation)))).Value;
        return ct.CanBeCanceled ? task.WaitAsync(ct) : task;
    }

    internal async Task<BitmapImage?> GetPlaybackArtworkAsync(TrackItem track, CancellationToken ct = default)
    {
        if (track.Source == MusicSource.Local)
        {
            await _decodeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    var bytes = LocalMusic.ReadArtwork(track.ExternalId);
                    ct.ThrowIfCancellationRequested();
                    return bytes == null ? null : DecodeBitmap(bytes, 4096);
                }, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException)) { return null; }
            finally { _decodeGate.Release(); }
        }
        BitmapImage? best = null;
        var urls = PlaybackArtworkUrls(track);
        var metadata = track.ProviderData.GetValueOrDefault();
        if (metadata.Str("lxSource") == "wy" && metadata.Str("artworkHd").Length == 0 &&
            await GetNeteaseAlbumCoverAsync(track.ItemId, ct).ConfigureAwait(false) is { } albumCover)
            urls = urls.Prepend(albumCover);
        foreach (string url in urls.Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var cover = await GetImageAsync(url, PlaybackArtworkSize, ct).ConfigureAwait(false);
            if (cover == null) continue;
            if (Math.Max(cover.PixelWidth, cover.PixelHeight) >= 800) return cover;
            if (best == null || (long)cover.PixelWidth * cover.PixelHeight > (long)best.PixelWidth * best.PixelHeight)
                best = cover;
        }
        return best;
    }

    private async Task<string?> GetNeteaseAlbumCoverAsync(string id, CancellationToken ct)
    {
        if (id.Length is 0 or > 20 || !id.All(char.IsAsciiDigit)) return null;
        if (_albumCovers.TryGetValue(id, out string? cached)) return cached;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            using var response = await SourceHttp.SendAsync(_http, $"https://music.163.com/api/song/detail/?id={id}&ids=%5B{id}%5D",
                deadline.Token, headers: new Dictionary<string, string> { ["Referer"] = "https://music.163.com/" }).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await SourceHttp.ReadTextAsync(response.Content, 256 * 1024, deadline.Token).ConfigureAwait(false));
            var song = doc.RootElement.Get("songs").Rows().FirstOrDefault();
            if (song.Int("id").ToString(System.Globalization.CultureInfo.InvariantCulture) != id ||
                !SourceHttp.TryUri(song.Get("album").Str("picUrl"), out var uri, allowHttp: true)) return null;
            string url = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.AbsoluteUri;
            if (_albumCovers.Count >= 128) _albumCovers.Clear();
            _albumCovers[id] = url;
            return url;
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidDataException)
        {
            return null;
        }
    }

    internal static IEnumerable<string> PlaybackArtworkUrls(TrackItem track)
    {
        if (track.Source == MusicSource.Local) yield break;
        if (SourceHttp.TryUri(track.ProviderData.GetValueOrDefault().Str("artworkHd"), out var declared))
            yield return declared.AbsoluteUri;
        if (!SourceHttp.TryUri(track.CoverUrl, out var cover)) yield break;

        string host = cover.IdnHost;
        string path = cover.AbsolutePath;
        if (TrackItem.BilibiliCoverVariant(cover, "") is { } originalCover)
        {
            yield return originalCover;
        }
        else if (host.EndsWith(".kugou.com", StringComparison.Ordinal) &&
                 Regex.Match(path, @"^/stdmusic/\d{2,4}/(?<image>[^?#]+\.(?:jpe?g|png|webp))$", RegexOptions.IgnoreCase) is { Success: true } kugou)
        {
            string image = kugou.Groups["image"].Value;
            yield return new UriBuilder(cover) { Path = "/stdmusic/" + image }.Uri.AbsoluteUri;
            yield return new UriBuilder(cover) { Path = "/stdmusic/800/" + image }.Uri.AbsoluteUri;
        }
        else if (host == "y.gtimg.cn" && Regex.Match(path, @"^/music/photo_new/T00[12]R(?<size>\d+)x\d+M000") is { Success: true } qq &&
                 int.TryParse(qq.Groups["size"].Value, out int size) && size < 800)
        {
            int sizeStart = qq.Groups["size"].Index;
            yield return new UriBuilder(cover) { Path = path[..sizeStart] + "800x800M000" + path[qq.Length..] }.Uri.AbsoluteUri;
        }
        else if (host.EndsWith(".kuwo.cn", StringComparison.Ordinal) &&
                 Regex.Match(path, @"^(?<prefix>/star/(?:albumcover|starheads)/)(?<size>\d+)/") is { Success: true } kuwo &&
                 int.TryParse(kuwo.Groups["size"].Value, out int kuwoSize) && kuwoSize < 1000)
        {
            yield return new UriBuilder(cover) { Path = kuwo.Groups["prefix"].Value + "1000/" + path[kuwo.Length..] }.Uri.AbsoluteUri;
        }
        else if (host.EndsWith(".music.126.net", StringComparison.Ordinal))
        {
            string[] query = cover.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            var original = query.Where(part => !Regex.IsMatch(part, @"^param=\d+y\d+$", RegexOptions.IgnoreCase)).ToArray();
            if (original.Length != query.Length)
                yield return new UriBuilder(cover) { Query = string.Join("&", original) }.Uri.AbsoluteUri;
        }
        yield return track.CoverUrl;
    }

    private async Task<BitmapImage?> FetchAndDecodeCoreAsync(string url, string cacheKey, int decodeSize,
        string request, int generation)
    {
        try
        {
            bool local = IsLocal(url);
            string diskFile = DiskName(cacheKey);
            byte[]? bytes = _disk.Read(diskFile);
            if (!local && bytes == null && decodeSize > StandardArtworkSize)
            {
                foreach (int previousSize in new[] { StandardArtworkSize, 64, 72 })
                {
                    bytes = _disk.Read(DiskName($"{url}#{previousSize}"));
                    if (bytes is { Length: > 0 }) break;
                }
            }
            bool needsWrite = bytes == null;
            if (!local && needsWrite)
            {
                int limit = decodeSize > StandardArtworkSize ? 12 * 1024 * 1024 : 4 * 1024 * 1024;
                bytes = await DownloadWithRetryAsync(url, limit).ConfigureAwait(false);
            }
            await _decodeGate.WaitAsync().ConfigureAwait(false);
            BitmapImage bmp;
            try
            {
                if (local && needsWrite)
                {
                    int delimiter = url.IndexOf('|');
                    if (delimiter < TrackItem.LocalArtworkPrefix.Length) return null;
                    bytes = LocalMusic.ReadArtwork(url[(delimiter + 1)..]);
                }
                if (bytes is not { Length: > 0 }) return null;
                bmp = DecodeBitmap(bytes, decodeSize, downsampleOnly: local);
                if (needsWrite && local)
                {
                    var encoder = new JpegBitmapEncoder { QualityLevel = 86 };
                    encoder.Frames.Add(BitmapFrame.Create(bmp));
                    using var output = new MemoryStream();
                    encoder.Save(output);
                    bytes = output.ToArray();
                    // BitmapImage keeps its StreamSource. Keep only the thumbnail bytes in the RAM pool too.
                    bmp = DecodeBitmap(bytes, ThumbnailSize, downsampleOnly: true);
                }
                if (needsWrite) _disk.Store(diskFile, bytes, generation);
            }
            finally { _decodeGate.Release(); }
            bool isSmall = local || decodeSize <= 100;
            lock (_lock)
            {
                if (generation != _disk.Generation) return bmp;
                var map = isSmall ? _smallMap : _largeMap;
                var lru = isSmall ? _smallLru : _largeLru;
                int limit = isSmall ? MaxSmallEntries : MaxLargeEntries;

                if (!map.ContainsKey(cacheKey))
                {
                    var node = lru.AddFirst((cacheKey, bmp));
                    map[cacheKey] = node;
                    while (lru.Count > limit)
                    {
                        var last = lru.Last!;
                        map.Remove(last.Value.Key);
                        lru.RemoveLast();
                    }
                }
            }
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            _inFlight.TryRemove(request, out _);
        }
    }

    private async Task<byte[]?> DownloadWithRetryAsync(string sizedUrl, int byteLimit)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4.5));
                using var response = await SourceHttp.SendAsync(_http, sizedUrl, cts.Token);
                if (!response.IsSuccessStatusCode) return null;
                using var output = new MemoryStream();
                await SourceHttp.CopyAsync(response.Content, output, byteLimit, cts.Token);
                return output.Length > 0 ? output.ToArray() : null;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (InvalidDataException) { return null; }
        }
        return null;
    }

    internal static BitmapImage DecodeBitmap(byte[] bytes, int decodeSize, bool downsampleOnly = false)
    {
        var bmp = new BitmapImage();
        using var ms = new MemoryStream(bytes);
        bmp.BeginInit();
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        if (downsampleOnly || decodeSize > StandardArtworkSize)
        {
            using var metadata = new MemoryStream(bytes);
            var frame = BitmapDecoder.Create(metadata, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnDemand).Frames[0];
            int longestEdge = Math.Max(frame.PixelWidth, frame.PixelHeight);
            if (longestEdge > decodeSize)
                bmp.DecodePixelWidth = Math.Max(1, (int)((long)frame.PixelWidth * decodeSize / longestEdge));
        }
        else
        {
            bmp.DecodePixelWidth = decodeSize;
        }
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static string HashKey(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash.AsSpan(0, 10)).ToLowerInvariant();
    }


    public void ClearLargePool()
    {
        lock (_lock)
        {
            _largeMap.Clear();
            _largeLru.Clear();
        }
    }

    public (long TotalBytes, int FileCount) GetDiskCacheStats() => _disk.Stats();

    public int ClearDiskCache()
    {
        int removed = _disk.Clear();
        lock (_lock)
        {
            _smallMap.Clear();
            _smallLru.Clear();
            _largeMap.Clear();
            _largeLru.Clear();
        }
        return removed;
    }

    public void Dispose()
    {
        _http.Dispose();
        _decodeGate.Dispose();
    }
}
