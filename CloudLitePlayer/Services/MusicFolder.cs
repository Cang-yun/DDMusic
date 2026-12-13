using System.IO;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// The folder owns an index, never the audio files. All index changes are published on the UI thread.
internal sealed class MusicFolder : PlaylistItem, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Timer _changes;
    private FileSystemWatcher? _watcher;
    private Dictionary<string, LocalMusic.Entry>? _index;
    private bool _refreshPending;
    private bool _fullScanPending;
    private bool _disposed;

    public string ViewKey => $"folder_{Id}";
    public List<TrackItem> Tracks { get; private set; } = [];
    private string? _coverItem;
    public TrackItem? CoverTrack { get; private set; }

    public void SelectCover(string? item)
    {
        _coverItem = item;
        CoverTrack = (item == null ? null : Tracks.FirstOrDefault(t => t.ItemId == item && t.CoverUrl.Length != 0))
            ?? Tracks.FirstOrDefault(t => t.CoverUrl.Length != 0);
        CoverUrl = CoverTrack?.CoverUrl ?? "";
    }
    public bool Scanning { get; private set; }
    public bool Unavailable { get; private set; }
    public override string TrackCountText => Unavailable ? "文件夹不可用" :
        Scanning && _index == null ? "正在扫描…" : base.TrackCountText;
    public string Summary => Unavailable ? "文件夹不可用，请检查路径后重新扫描" :
        Scanning ? "正在扫描…" : Tracks.Count == 0 ? "未找到支持的音频文件" : "";

    public MusicFolder(LocalLibrary.FolderRow row, Action<MusicFolder> onChanged)
    {
        Id = row.Id;
        ExternalId = row.Path;
        _coverItem = row.CoverItem;
        Name = new DirectoryInfo(row.Path).Name;
        Source = MusicSource.Local;
        _changes = new Timer(_ => onChanged(this));
    }

    public async Task RefreshAsync(bool fullScan = false)
    {
        if (_disposed) return;
        _fullScanPending |= fullScan;
        if (Scanning)
        {
            _refreshPending = true;
            return;
        }
        var ct = _lifetime.Token;
        Scanning = true;
        Unavailable = false;
        OnPropertyChanged(nameof(TrackCountText));
        try
        {
            do
            {
                _refreshPending = false;
                var previous = _fullScanPending ? null : _index;
                _fullScanPending = false;
                if (_watcher == null)
                {
                    var watcher = await Task.Run(Watch, ct);
                    if (_disposed) { watcher?.Dispose(); return; }
                    _watcher = watcher;
                }
                var result = await Task.Run(() =>
                {
                    var index = LocalMusic.Scan(ExternalId, previous, ct);
                    if (previous != null && index.Count == previous.Count &&
                        index.All(pair => ReferenceEquals(pair.Value, previous.GetValueOrDefault(pair.Key))))
                        return (index: previous, tracks: Tracks);
                    var tracks = index.OrderBy(pair => pair.Key, StringComparer.CurrentCultureIgnoreCase)
                        .Select(pair => pair.Value.Track).ToList();
                    return (index, tracks);
                }, ct);
                ct.ThrowIfCancellationRequested();
                _index = result.index;
                Tracks = result.tracks;
                TrackCount = Tracks.Count;
                SelectCover(_coverItem);
            } while (_refreshPending);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Unavailable = true;
            _watcher?.Dispose();
            _watcher = null;
        }
        finally
        {
            Scanning = false;
            OnPropertyChanged(nameof(TrackCountText));
        }
    }

    private FileSystemWatcher? Watch()
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(ExternalId)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
            };
            watcher.Created += OnFileEvent;
            watcher.Deleted += OnFileEvent;
            watcher.Changed += OnFileEvent;
            watcher.Renamed += OnFileEvent;
            watcher.Error += (_, _) => ScheduleScan();
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            watcher?.Dispose();
            return null; // Manual rescanning still works on volumes without change notifications.
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (e.ChangeType != WatcherChangeTypes.Changed || LocalMusic.IsAudio(e.FullPath) || LocalMusic.IsCoverFile(e.FullPath)) ScheduleScan();
    }

    private void ScheduleScan()
    {
        try { _changes.Change(750, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _watcher?.Dispose();
        _changes.Dispose();
    }
}
