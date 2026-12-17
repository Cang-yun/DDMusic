using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using ManagedBass;

namespace CloudLitePlayer.Services;

internal sealed class AudioTransport : IDisposable
{
    private readonly HttpClient _client = SourceHttp.CreateClient();
    private readonly HttpClient _bilibiliCdn = new(new SocketsHttpHandler
    {
        UseCookies = false, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    }) { Timeout = TimeSpan.FromSeconds(12) };
    private readonly string _directory = MediaIdentity.AudioCacheDirectory;
    private const int FileLimit = 96 * 1024 * 1024;

    // A small ranged GET avoids downloading a song just to validate a playlist.
    // null means a transient or inconclusive response and must not invalidate a saved track.
    public async Task<bool?> ProbeAsync(MediaStream media, CancellationToken ct, Action? rateLimited = null)
    {
        if (media.Url == null) return false;
        bool uncertain = false;
        foreach (var url in new[] { media.Url }.Concat(media.BackupUrls ?? []))
        {
            bool bili = media.BilibiliCdn;
            try
            {
                using var response = await SourceHttp.SendAsync(bili ? _bilibiliCdn : _client, url, ct,
                    headers: media.Headers, rangeStart: 0, rangeEnd: 4095,
                    acceptsUrl: bili ? BilibiliApiClient.IsBilibiliCdn : null,
                    upgradeRedirect: media.LxPlatform == "kw" ? IsKuwoCdn : null, allowHttp: media.LxPlatform != null)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests) { rateLimited?.Invoke(); return null; }
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) continue;
                if (!response.IsSuccessStatusCode) { uncertain = true; continue; }
                if (response.Content.Headers.ContentType?.MediaType is "text/html" or "application/json") continue;
                var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                byte[] head = new byte[32];
                int length = await input.ReadAtLeastAsync(head, 8, false, ct).ConfigureAwait(false);
                if (length >= 8 && head[0] is not (byte)'<' and not (byte)'{' &&
                    (head.AsSpan().StartsWith("ID3"u8) || head.AsSpan().StartsWith("fLaC"u8) ||
                     head.AsSpan().StartsWith("OggS"u8) || head.AsSpan().StartsWith("RIFF"u8) ||
                     head.AsSpan(4).StartsWith("ftyp"u8) || head[0] == 0xff && (head[1] & 0xe0) == 0xe0 ||
                     response.Content.Headers.ContentType?.MediaType?.StartsWith("audio/") == true)) return true;
                uncertain = true;
            }
            catch (Exception e) when (e is IOException or HttpRequestException) { uncertain = true; }
        }
        return uncertain ? null : false;
    }

    public static string FormatNativeUrl(MediaStream stream)
    {
        if (!SourceHttp.TryUri(stream.Url, out var uri)) throw new InvalidDataException("音频地址无效");
        string url = uri.AbsoluteUri;
        if (stream.Headers == null) return url;
        return url + string.Concat(stream.Headers.Where(p => SourceHttp.IsMediaHeader(p.Key, p.Value))
            .Select(p => $"\r\n{p.Key}: {p.Value}")) + "\r\n";
    }

    public int OpenStreamingDecoder(MediaStream media, CancellationToken ct, Action<string>? rejected = null)
    {
        if (media.Url == null || ct.IsCancellationRequested) return 0;
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromSeconds(5));
        HttpResponseMessage? response = null;
        StreamingReader? reader = null;
        int handle = 0;
        try
        {
            response = SourceHttp.SendAsync(_client, media.Url, startup.Token, headers: media.Headers,
                upgradeRedirect: media.LxPlatform == "kw" ? IsKuwoCdn : null, allowHttp: media.LxPlatform != null)
                .GetAwaiter().GetResult();
            var headers = response.Content.Headers;
            if (!response.IsSuccessStatusCode || headers.ContentType?.MediaType is "text/html" or "application/json" ||
                headers.ContentLength is 0 or > FileLimit)
            {
                // Buffering would send the exact same GET. Keep it for partial files and
                // formats that need a seekable decoder, not error pages or dead links.
                if (media.BackupUrls is not { Count: > 0 })
                    rejected?.Invoke(response.IsSuccessStatusCode ? "返回的内容不是有效音频" :
                        $"音频地址不可用（HTTP {(int)response.StatusCode}）");
                return 0;
            }
            // A partial representation needs range continuation, which the disk fallback already handles.
            if (response.StatusCode == HttpStatusCode.PartialContent &&
                (headers.ContentRange?.From != 0 || headers.ContentRange.Length != headers.ContentLength))
                return 0;

            var input = response.Content.ReadAsStreamAsync(startup.Token).GetAwaiter().GetResult();
            reader = new StreamingReader(response, input, headers.ContentLength ?? 0);
            response = null;
            // Only opening belongs to this request token. A preloaded decoder can become current later.
            using (startup.Token.Register(reader.Dispose))
                handle = Bass.CreateStream(StreamSystem.Buffer, BassFlags.Decode | BassFlags.Float, reader.Procedures);
            if (!startup.IsCancellationRequested) return handle;
            if (handle != 0) Bass.StreamFree(handle);
            handle = 0;
            return 0;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
        {
            if (!ct.IsCancellationRequested) DiagnosticLogger.Warn("AudioStream", error.GetType().Name);
            return 0;
        }
        finally
        {
            response?.Dispose();
            if (handle == 0) reader?.Dispose();
        }
    }

    public int OpenSeekableDecoder(MediaStream media, CancellationToken ct, Action<int>? received = null)
    {
        if (media.Url == null) return 0;
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromSeconds(5));
        foreach (string url in new[] { media.Url }.Concat(media.BackupUrls ?? []))
        {
            if (startup.IsCancellationRequested) break;
            var reader = new RangeReader(this, media, url, startup.Token, received);
            int handle = 0;
            try
            {
                if (!reader.Open()) continue;
                handle = Bass.CreateStream(StreamSystem.NoBuffer, BassFlags.Decode | BassFlags.Float, reader.Procedures);
                if (handle != 0 && !startup.IsCancellationRequested)
                {
                    reader.EndOpening();
                    return handle;
                }
                if (handle != 0) Bass.StreamFree(handle);
                handle = 0;
            }
            finally { if (handle == 0) reader.Dispose(); }
        }
        return 0;
    }

    private sealed class RangeReader : IDisposable
    {
        private const int MinBlockSize = 128 * 1024;
        private const int MaxBlockSize = 512 * 1024;
        private readonly AudioTransport _owner;
        private readonly MediaStream _media;
        private readonly string _url;
        private readonly Action<int>? _received;
        private readonly LinkedList<RangeBlock> _cache = new();
        private (long Offset, Task<RangeBlock?> Task)? _prefetch;
        private RangeBlock? _current;
        private long _position;
        private long _length;
        private CancellationToken _opening;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly CancellationToken _closed;
        private int _disposed;

        public FileProcedures Procedures { get; }

        private sealed record RangeBlock(long Start, byte[] Bytes, long Length)
        {
            public long End => Start + Bytes.Length;
        }

        public RangeReader(AudioTransport owner, MediaStream media, string url, CancellationToken opening, Action<int>? received)
        {
            _owner = owner;
            _media = media;
            _url = url;
            _opening = opening;
            _received = received;
            _closed = _lifetime.Token;
            Procedures = new FileProcedures { Length = _ => _length, Read = Read, Close = _ => Dispose(), Seek = Seek };
        }

        public void EndOpening() => _opening = CancellationToken.None;

        public bool Open() => SelectBlock(0);

        private static int BlockSize(long length) => (int)Math.Clamp(length / 10, MinBlockSize, MaxBlockSize);

        private async Task<RangeBlock?> FetchAsync(long offset, long length, CancellationToken opening)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closed, opening);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                var ct = timeout.Token;
                bool bili = _media.BilibiliCdn;
                long end = offset + BlockSize(length) - 1;
                if (length > 0) end = Math.Min(length - 1, end);
                using var response = await SourceHttp.SendAsync(bili ? _owner._bilibiliCdn : _owner._client, _url, ct,
                    headers: _media.Headers, rangeStart: offset, rangeEnd: end,
                    acceptsUrl: bili ? BilibiliApiClient.IsBilibiliCdn : null,
                    upgradeRedirect: _media.LxPlatform == "kw" ? IsKuwoCdn : null, allowHttp: _media.LxPlatform != null)
                    .ConfigureAwait(false);
                var range = response.Content.Headers.ContentRange;
                if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" || range.From != offset ||
                    range.To is not { } last || last < offset || last > end ||
                    range.Length is not (> 0 and <= FileLimit) || last >= range.Length ||
                    (length != 0 && length != range.Length) ||
                    response.Content.Headers.ContentType?.MediaType is "text/html" or "application/json")
                    return null;
                var bytes = await SourceHttp.ReadBytesAsync(response.Content, (int)(last - offset + 1), ct).ConfigureAwait(false);
                _received?.Invoke(bytes.Length);
                return bytes.Length == last - offset + 1 ? new(offset, bytes, range.Length.Value) : null;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
            {
                return null;
            }
        }

        private bool SelectBlock(long position)
        {
            if (_current != null && position >= _current.Start && position < _current.End) return true;
            for (var node = _cache.First; node != null; node = node.Next)
            {
                if (position < node.Value.Start || position >= node.Value.End) continue;
                _current = node.Value;
                _cache.Remove(node);
                _cache.AddFirst(node);
                return true;
            }

            var block = _prefetch is { } prefetched && position >= prefetched.Offset && position - prefetched.Offset < BlockSize(_length)
                ? prefetched.Task.GetAwaiter().GetResult() : null;
            if (block == null || position >= block.End)
                block = FetchAsync(position, _length, _opening).GetAwaiter().GetResult();
            if (block == null) return false;
            _current = block;
            _length = block.Length;
            _cache.AddFirst(block);
            if (_cache.Count > 6) _cache.RemoveLast();
            return true;
        }

        private void Prefetch(long offset)
        {
            if (offset >= _length || _prefetch is { } pending && (!pending.Task.IsCompleted || pending.Offset == offset) ||
                _cache.Any(block => offset >= block.Start && offset < block.End)) return;
            _prefetch = (offset, FetchAsync(offset, _length, CancellationToken.None));
        }

        private bool Seek(long offset, IntPtr user)
        {
            if (offset < 0 || offset > _length || _closed.IsCancellationRequested) return false;
            _position = offset;
            return true;
        }

        private int Read(IntPtr buffer, int length, IntPtr user)
        {
            int copied = 0;
            while (copied < length && _position < _length && !_closed.IsCancellationRequested)
            {
                if (!SelectBlock(_position) || _current is not { } block) break;
                int offset = (int)(_position - block.Start);
                int count = Math.Min(length - copied, block.Bytes.Length - offset);
                Marshal.Copy(block.Bytes, offset, IntPtr.Add(buffer, copied), count);
                _position += count;
                copied += count;
                if (!_opening.CanBeCanceled) Prefetch(block.End);
            }
            return copied > 0 ? copied : -1;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _lifetime.Cancel();
            _lifetime.Dispose();
        }
    }

    private sealed class StreamingReader : IDisposable
    {
        private readonly HttpResponseMessage _response;
        private readonly Stream _input;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly CancellationToken _closed;
        private int _bytes;
        private int _disposed;

        public FileProcedures Procedures { get; }

        public StreamingReader(HttpResponseMessage response, Stream input, long length)
        {
            _response = response;
            _input = input;
            _closed = _lifetime.Token;
            Procedures = new FileProcedures { Length = _ => length, Read = Read, Close = _ => Dispose(), Seek = (_, _) => false };
        }

        private int Read(IntPtr target, int length, IntPtr user)
        {
            int count = Math.Min(Math.Min(length, FileLimit - _bytes), 64 * 1024);
            if (count <= 0 || _closed.IsCancellationRequested) return -1;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(count);
            try
            {
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(_closed);
                readTimeout.CancelAfter(TimeSpan.FromSeconds(12));
                int read = _input.ReadAsync(buffer.AsMemory(0, count), readTimeout.Token).AsTask().GetAwaiter().GetResult();
                if (read == 0) return -1;
                Marshal.Copy(buffer, 0, target, read);
                _bytes += read;
                return read;
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or HttpRequestException)
            {
                return -1;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _lifetime.Cancel();
            _response.Dispose();
            _lifetime.Dispose();
        }
    }

    public async Task<string?> BufferAsync(MediaStream? stream, CancellationToken ct)
    {
        if (stream?.Url == null) return null;
        Directory.CreateDirectory(_directory);
        foreach (string existing in Directory.EnumerateFiles(_directory, "audio_*"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(existing) < DateTime.UtcNow.AddHours(-1)) File.Delete(existing);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        foreach (var url in new[] { stream.Url }.Concat(stream.BackupUrls ?? []))
        {
            if (!SourceHttp.TryUri(url, out var uri, allowHttp: stream.LxPlatform != null)) continue;
            string extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (extension is not (".mp3" or ".flac" or ".ogg" or ".wav" or ".opus" or ".m4a" or ".aac")) extension = ".m4a";
            string filename = Path.Combine(_directory, "audio_" + Guid.NewGuid().ToString("N") + extension);
            bool complete = false;
            try
            {
                bool ranged = stream.BilibiliCdn && BilibiliApiClient.IsBilibiliCdn(url);
                await using var file = new FileStream(filename, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                complete = await CopyAudioAsync(stream, url, file, ranged, timeout.Token);
                if (complete) return filename;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
            catch (HttpRequestException error) { DiagnosticLogger.Warn("AudioBuffer", $"HTTP: {error.StatusCode ?? 0} · {error.HttpRequestError}"); }
            catch (Exception error) when (error is IOException or InvalidDataException)
            {
                DiagnosticLogger.Warn("AudioBuffer", error.GetType().Name);
            }
            finally
            {
                if (!complete)
                    try { File.Delete(filename); } catch (IOException) { }
            }
        }
        return null;
    }

    private async Task<bool> CopyAudioAsync(MediaStream stream, string url, FileStream file, bool ranged, CancellationToken ct)
    {
        long? total = null;
        for (int attempt = 0; attempt < 32; attempt++)
        {
            long start = file.Length;
            using var response = await SourceHttp.SendAsync(ranged ? _bilibiliCdn : _client, url, ct,
                headers: stream.Headers, rangeStart: ranged || start > 0 ? start : null,
                acceptsUrl: ranged ? BilibiliApiClient.IsBilibiliCdn : null,
                upgradeRedirect: stream.LxPlatform == "kw" ? IsKuwoCdn : null, allowHttp: stream.LxPlatform != null);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType is "text/html" or "application/json")
            {
                DiagnosticLogger.Warn("AudioBuffer", $"CDN returned HTTP {(int)response.StatusCode}");
                return false;
            }
            var range = response.Content.Headers.ContentRange;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                if (range?.From != start || range.Length is not (> 0 and <= FileLimit) ||
                    (total.HasValue && range.Length != total)) return false;
                total = range.Length;
            }
            else if (start > 0) return false;
            await SourceHttp.CopyAsync(response.Content, file, FileLimit - (int)start, ct);
            if (file.Length <= start) return false;
            if (total == null || file.Length == total) return true;
            if (file.Length > total || range?.To != file.Length - 1) return false;
        }
        return false;
    }

    private static bool IsKuwoCdn(Uri uri) => uri.IdnHost.EndsWith(".kuwo.cn", StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        _client.Dispose();
        _bilibiliCdn.Dispose();
    }
}
