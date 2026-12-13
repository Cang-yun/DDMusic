using System.IO;
using System.Text.RegularExpressions;

namespace CloudLitePlayer.Services;

/// <summary>One byte budget for remote covers and local thumbnails. File IO runs off the UI thread.</summary>
internal sealed class CoverDiskCache
{
    private readonly string _directory;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Entry> _recency = new();
    private readonly Task _ready;
    private long _limit, _bytes;
    private int _generation;
    private sealed record Entry(string Name, long Size);
    internal int Generation => Volatile.Read(ref _generation);

    public CoverDiskCache(string directory, long limit)
    {
        _directory = directory;
        _limit = limit;
        Directory.CreateDirectory(directory);
        _ready = Task.Run(Index);
    }

    private void Index()
    {
        try
        {
            foreach (var file in new DirectoryInfo(_directory).EnumerateFiles().OrderBy(f => f.LastWriteTimeUtc))
            {
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                // Only migrate cache files created by DDMusic, never a user's album folder.
                bool legacy = Regex.IsMatch(file.Name, @"^[0-9a-f]{20}\.(art|jpg\.[0-9a-f]{32}\.tmp)$", RegexOptions.IgnoreCase);
                if (legacy)
                {
                    try { file.Delete(); continue; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                if (legacy || file.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)) Add(file.Name, file.Length);
            }
            Trim(0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Add(string name, long size)
    {
        _files[name] = _recency.AddLast(new Entry(name, size));
        _bytes += size;
    }

    private void Forget(LinkedListNode<Entry> file)
    {
        _files.Remove(file.Value.Name);
        _recency.Remove(file);
        _bytes -= file.Value.Size;
    }

    private void Trim(long incoming, bool clear = false)
    {
        var node = _recency.First;
        while (node != null && (clear || _bytes + incoming > _limit))
        {
            var next = node.Next;
            try
            {
                File.Delete(Path.Combine(_directory, node.Value.Name));
                Forget(node);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            node = next;
        }
    }

    public void SetLimit(long bytes)
    {
        _ready.GetAwaiter().GetResult();
        lock (_gate)
        {
            _limit = bytes;
            Trim(0);
        }
    }

    public (long TotalBytes, int FileCount) Stats()
    {
        _ready.GetAwaiter().GetResult();
        lock (_gate) return (_bytes, _files.Count);
    }

    public int Clear()
    {
        _ready.GetAwaiter().GetResult();
        lock (_gate)
        {
            Interlocked.Increment(ref _generation);
            int before = _files.Count;
            Trim(0, clear: true);
            return before - _files.Count;
        }
    }

    public void Touch(string name)
    {
        // A RAM hit must never block the dispatcher on a disk operation.
        if (!_ready.IsCompletedSuccessfully || !Monitor.TryEnter(_gate)) return;
        try
        {
            if (!_files.TryGetValue(name, out var entry)) return;
            _recency.Remove(entry);
            _recency.AddLast(entry);
        }
        finally { Monitor.Exit(_gate); }
    }

    public byte[]? Read(string name)
    {
        _ready.GetAwaiter().GetResult();
        lock (_gate)
        {
            if (!_files.TryGetValue(name, out var entry)) return null;
            string path = Path.Combine(_directory, name);
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                Touch(name);
                try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                return bytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!File.Exists(path)) Forget(entry);
                return null;
            }
        }
    }

    public void Store(string name, byte[] bytes, int generation)
    {
        _ready.GetAwaiter().GetResult();
        lock (_gate)
        {
            if (generation != Generation || bytes.Length == 0 || bytes.Length > _limit || _files.ContainsKey(name)) return;
            Trim(bytes.Length);
            if (_bytes + bytes.Length > _limit) return; // A locked file may prevent eviction.
            string path = Path.Combine(_directory, name);
            string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(staging, bytes);
                File.Move(staging, path, overwrite: true);
                Add(name, bytes.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            finally
            {
                try { File.Delete(staging); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
