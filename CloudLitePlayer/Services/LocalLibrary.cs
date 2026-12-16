using System.IO;
using System.Text.Json;
using CloudLitePlayer.Models;
using SQLite;

namespace CloudLitePlayer.Services;

internal sealed partial class LocalLibrary : IDisposable
{
    public const long FavoritesId = 1;
    private readonly Lazy<SQLiteConnection> _connection;
    private SQLiteConnection Database => _connection.Value;

    public LocalLibrary(string? path = null)
    {
        _connection = new(() =>
        {
            path ??= Path.Combine(MediaIdentity.DataDirectory, "library.db");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var db = new SQLiteConnection(path);
            db.Execute("PRAGMA foreign_keys = ON");
            db.Execute("CREATE TABLE IF NOT EXISTS playlist (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)");
            db.Execute("CREATE TABLE IF NOT EXISTS music_folder (id INTEGER PRIMARY KEY AUTOINCREMENT, path TEXT NOT NULL UNIQUE COLLATE NOCASE)");
            db.Execute("""
                CREATE TABLE IF NOT EXISTS playlist_track (
                    playlist_id INTEGER NOT NULL REFERENCES playlist(id) ON DELETE CASCADE,
                    provider TEXT NOT NULL, item TEXT NOT NULL, track TEXT NOT NULL,
                    position INTEGER NOT NULL, PRIMARY KEY (playlist_id,provider,item))
                """);
            db.Execute("""
                CREATE TABLE IF NOT EXISTS playlist_cover (
                    playlist_id INTEGER PRIMARY KEY, provider TEXT NOT NULL, item TEXT NOT NULL,
                    FOREIGN KEY(playlist_id,provider,item) REFERENCES playlist_track(playlist_id,provider,item) ON DELETE CASCADE)
                """);
            db.Execute("""
                CREATE TABLE IF NOT EXISTS folder_cover (
                    folder_id INTEGER PRIMARY KEY REFERENCES music_folder(id) ON DELETE CASCADE, item TEXT NOT NULL)
                """);
            db.Execute("""
                CREATE TABLE IF NOT EXISTS lyric (
                    provider TEXT NOT NULL,item TEXT NOT NULL, text TEXT NOT NULL,
                    offset_ms INTEGER NOT NULL DEFAULT 0, bound INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY(provider,item))
                """);
            db.Execute("INSERT OR IGNORE INTO playlist (id,name) VALUES (?,?)", FavoritesId, "我喜欢");
            return db;
        });
    }

    public List<FolderRow> Folders() => Database.Query<FolderRow>("""
        SELECT f.id AS Id, f.path AS Path, c.item AS CoverItem
        FROM music_folder f LEFT JOIN folder_cover c ON c.folder_id=f.id ORDER BY f.id
        """);

    public FolderRow AddFolder(string directory)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var existing = Folders().FirstOrDefault(row => string.Equals(row.Path, path, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return existing;
        Database.Execute("INSERT OR IGNORE INTO music_folder (path) VALUES (?)", path);
        return Database.Query<FolderRow>("SELECT id AS Id, path AS Path FROM music_folder WHERE path=?", path).Single();
    }

    public void RemoveFolder(long id) => Database.Execute("DELETE FROM music_folder WHERE id=?", id);

    internal sealed class FolderRow
    {
        public long Id { get; set; }
        public string Path { get; set; } = "";
        public string? CoverItem { get; set; }
    }

    public void SetFolderCover(long id, TrackItem? track)
    {
        if (track == null) Database.Execute("DELETE FROM folder_cover WHERE folder_id=?", id);
        else Database.Execute("INSERT OR REPLACE INTO folder_cover(folder_id,item) VALUES (?,?)", id, track.ItemId);
    }

    public void SetPlaylistCover(long id, TrackItem? track)
    {
        if (track == null)
        {
            Database.Execute("DELETE FROM playlist_cover WHERE playlist_id=?", id);
            return;
        }
        if (Database.Execute("""
            INSERT OR REPLACE INTO playlist_cover(playlist_id,provider,item)
            SELECT playlist_id,provider,item FROM playlist_track WHERE playlist_id=? AND provider=? AND item=?
                AND length(trim(json_extract(track,'$.CoverUrl'))) > 0
            """, id, track.ProviderId, track.ItemId) == 0)
            throw new InvalidOperationException("该歌曲已移除或没有封面");
    }

    public List<PlaylistItem> Playlists() => Database.Query<PlaylistRow>("""
        SELECT p.id AS Id,p.name AS Name,COUNT(t.item) AS TrackCount,
            COALESCE(chosen.track, (SELECT item.track FROM playlist_track item WHERE item.playlist_id=p.id
                AND length(trim(json_extract(item.track,'$.CoverUrl'))) > 0
                ORDER BY item.position LIMIT 1)) AS Artwork
        FROM playlist p LEFT JOIN playlist_track t ON p.id=t.playlist_id
        LEFT JOIN playlist_cover c ON c.playlist_id=p.id
        LEFT JOIN playlist_track chosen ON chosen.playlist_id=p.id AND chosen.provider=c.provider AND chosen.item=c.item
        GROUP BY p.id ORDER BY p.id
        """).Select(row =>
        {
            var track = row.Artwork == null ? null : JsonSerializer.Deserialize<TrackItem>(row.Artwork);
            return new PlaylistItem
            {
                Id = row.Id, Name = row.Name, TrackCount = row.TrackCount, IsMine = true,
                CoverUrl = track?.CoverUrl ?? "", CoverSource = track?.Source ?? MusicSource.Unknown
            };
        }).ToList();

    public long Create(string name)
    {
        long id = 0;
        Database.RunInTransaction(() => id = InsertPlaylist(name));
        return id;
    }

    private long InsertPlaylist(string name)
    {
        Database.Execute("INSERT INTO playlist (name) VALUES (?)", name.Trim());
        return Database.ExecuteScalar<long>("SELECT last_insert_rowid()");
    }

    public void Rename(long id, string name)
    {
        if (id != FavoritesId) Database.Execute("UPDATE playlist SET name=? WHERE id=?", name.Trim(), id);
    }

    public void Delete(long id)
    {
        if (id != FavoritesId) Database.Execute("DELETE FROM playlist WHERE id=?", id);
    }

    public bool Contains(long id, TrackItem track) => Database.ExecuteScalar<int>(
        "SELECT COUNT(*) FROM playlist_track WHERE playlist_id=? AND provider=? AND item=?",
        id, track.ProviderId, track.ItemId) != 0;

    public bool Add(long id, TrackItem track) => Database.Execute("""
        INSERT OR IGNORE INTO playlist_track(playlist_id,provider,item,track,position)
        SELECT ?,?,?,?,COALESCE(MAX(position),0)+1 FROM playlist_track WHERE playlist_id=?
        """, id, track.ProviderId, track.ItemId, JsonSerializer.Serialize(track), id) != 0;

    internal (long Id, List<TrackItem> Added) AddTracks(long? existingId, string name, IReadOnlyList<TrackItem> songs)
    {
        var id = existingId ?? 0;
        var added = new List<TrackItem>();
        Database.RunInTransaction(() =>
        {
            if (existingId == null) id = InsertPlaylist(name);
            // A previous album import may already have resolved the same track on another platform.
            var known = songs.Any(t => t.ProviderId == SongIdentity.Pending)
                ? Tracks(id).ToLookup(t => SongIdentity.Title(t.Name)) : null;
            long position = Database.ExecuteScalar<long>(
                "SELECT COALESCE(MAX(position),0) FROM playlist_track WHERE playlist_id=?", id);
            foreach (var track in songs)
            {
                if (track.ProviderId == SongIdentity.Pending && known![SongIdentity.Title(track.Name)]
                    .Any(t => SongIdentity.Match(track, t) >= 95)) continue;
                if (Database.Execute("""
                    INSERT OR IGNORE INTO playlist_track(playlist_id,provider,item,track,position)
                    VALUES(?,?,?,?,?)
                    """, id, track.ProviderId, track.ItemId, JsonSerializer.Serialize(track), ++position) != 0)
                    added.Add(track);
            }
        });
        return (id, added);
    }

    public void Remove(long id, TrackItem track) => Database.Execute(
        "DELETE FROM playlist_track WHERE playlist_id=? AND provider=? AND item=?", id, track.ProviderId, track.ItemId);

    public bool Move(long playlistId, TrackItem track, int direction)
    {
        bool moved = false;
        Database.RunInTransaction(() =>
        {
            var rows = Database.Query<PlaylistPosition>("""
                SELECT provider AS Provider,item AS Item,position AS Position
                FROM playlist_track WHERE playlist_id=? ORDER BY position
                """, playlistId);
            int index = rows.FindIndex(row => row.Provider == track.ProviderId && row.Item == track.ItemId);
            int neighbor = index + Math.Sign(direction);
            if (index < 0 || neighbor < 0 || neighbor >= rows.Count || neighbor == index) return;
            var current = rows[index];
            var next = rows[neighbor];
            Database.Execute("UPDATE playlist_track SET position=? WHERE playlist_id=? AND provider=? AND item=?",
                next.Position, playlistId, current.Provider, current.Item);
            Database.Execute("UPDATE playlist_track SET position=? WHERE playlist_id=? AND provider=? AND item=?",
                current.Position, playlistId, next.Provider, next.Item);
            moved = true;
        });
        return moved;
    }

    public IEnumerable<(string Provider, string Item)> FavoriteKeys() => Database.Query<PlaylistPosition>(
        "SELECT provider AS Provider,item AS Item FROM playlist_track WHERE playlist_id=?", FavoritesId)
        .Select(row => (row.Provider, row.Item));

    public List<TrackItem> Tracks(long id) => Database.Query<TrackRow>(
        "SELECT track AS Track FROM playlist_track WHERE playlist_id=? ORDER BY position", id)
        .Select(row => JsonSerializer.Deserialize<TrackItem>(row.Track)).OfType<TrackItem>().ToList();

    public SavedLyric? GetLyric(TrackItem track) => Database.Query<SavedLyric>("""
        SELECT text AS Text,offset_ms AS OffsetMs,bound AS Bound FROM lyric WHERE provider=? AND item=?
        """, track.ProviderId, track.ItemId).FirstOrDefault();

    public void SaveLyric(TrackItem track, LyricText lyric, int offset, bool bound, bool replaceBinding = false)
    {
        Database.Execute("""
            INSERT INTO lyric (provider,item,text,offset_ms,bound) VALUES (?,?,?,?,?)
            ON CONFLICT(provider,item) DO UPDATE SET text=excluded.text,offset_ms=excluded.offset_ms,bound=excluded.bound
            WHERE lyric.bound=0 OR excluded.bound=1 OR ?=1
            """, track.ProviderId, track.ItemId, JsonSerializer.Serialize(lyric), offset, bound ? 1 : 0, replaceBinding ? 1 : 0);
    }

    public void Dispose()
    {
        if (_connection.IsValueCreated) _connection.Value.Dispose();
    }

    private sealed class PlaylistRow
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public int TrackCount { get; set; }
        public string? Artwork { get; set; }
    }

    private sealed class PlaylistPosition
    {
        public string Provider { get; set; } = "";
        public string Item { get; set; } = "";
        public int Position { get; set; }
    }

    private sealed class TrackRow
    {
        public string Track { get; set; } = "";
    }

    internal sealed class SavedLyric
    {
        public string Text { get; set; } = "";
        public int OffsetMs { get; set; }
        public int Bound { get; set; }
        public LyricText? Value => JsonSerializer.Deserialize<LyricText>(Text);
    }
}
