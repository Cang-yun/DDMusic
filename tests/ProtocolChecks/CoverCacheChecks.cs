using System.IO;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class CoverCacheChecks
{
    public static async Task RunAsync(Func<int, int, byte[]> makeCover, Action<bool, string> check, CancellationToken ct)
    {
        var root = Directory.CreateTempSubdirectory("DDMusic-CacheChecks-");
        try
        {
            check(new AppSettings().CoverCacheLimitMB == 500 && ImageCacheService.NormalizeLimit(-1) == 500 &&
                  ImageCacheService.NormalizeLimit(321) == 321, "500 MB default, validation and custom cache limits");
            string budget = root.CreateSubdirectory("budget").FullName;
            var disk = new CoverDiskCache(budget, 20);
            disk.Store("old.jpg", new byte[8], 0);
            disk.Store("other.jpg", new byte[8], 0);
            _ = disk.Read("old.jpg");
            disk.Store("new.jpg", new byte[8], 0);
            check(disk.Read("other.jpg") == null && disk.Read("old.jpg") != null && disk.Stats() == (16, 2),
                "network and thumbnail cache writes evict the least recently read file by bytes");
            disk.Store("oversize.jpg", new byte[21], 0);
            check(disk.Stats() == (16, 2), "a single oversized cover does not flush the cache");
            disk.SetLimit(9);
            check(disk.Stats() == (8, 1), "a reduced limit is enforced immediately");
            int before = disk.Generation;
            disk.Clear();
            disk.Store("late.jpg", new byte[3], before);
            check(disk.Stats() == (0, 0), "late writes cannot refill a cleared cache");
            disk.SetLimit(64);
            await Task.WhenAll(Enumerable.Range(0, 45).Select(i => Task.Run(() => disk.Store(i + ".jpg", new byte[5], disk.Generation), ct)));
            check(disk.Stats() == (60, 12) && Directory.GetFiles(budget).Length == 12, "simultaneous writes respect the same byte cap");
            var reopened = new CoverDiskCache(budget, 20);
            check(reopened.Stats() == (20, 4), "startup prunes an existing oversized cache");

            var cache = root.CreateSubdirectory("covers");
            var album = root.CreateSubdirectory("album");
            string cover = Path.Combine(album.FullName, "cover.png");
            File.WriteAllBytes(cover, makeCover(900, 600));
            string legacyFile = Path.Combine(cache.FullName, "1234567890abcdef1234.art");
            File.Copy(cover, legacyFile);
            File.WriteAllBytes(Path.Combine(cache.FullName, "online.jpg"), makeCover(10, 10));
            string unrelated = Path.Combine(cache.FullName, "notes.txt");
            File.WriteAllText(unrelated, "keep");
            using var images = new ImageCacheService(cache.FullName);
            check(images.GetDiskCacheStats().FileCount == 1 && !File.Exists(legacyFile), "legacy full-size copies are retired on startup");
            var track = new TrackItem { Source = MusicSource.Local, ExternalId = Path.Combine(album.FullName, "song.wav"),
                CoverUrl = "local-cover:old-hash", ProviderId = MediaIdentity.Local };
            var thumb = await images.GetImageAsync(track.ThumbCoverUrl, 72, ct);
            var hero = await images.GetImageAsync(track.CoverUrl, 220, ct);
            check(thumb is { PixelWidth: 240, PixelHeight: 160 } && ReferenceEquals(thumb, hero),
                "legacy playlist regenerates one bounded thumbnail shared by rows and playlist artwork");
            var thumbnailFile = cache.GetFiles("*.jpg").Single(file => file.Name != "online.jpg");
            using (var input = thumbnailFile.OpenRead())
            {
                var image = new JpegBitmapDecoder(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                check(image.PixelWidth == 240 && image.PixelHeight == 160 && images.GetDiskCacheStats().FileCount == 2,
                    "on-disk local cache contains a thumbnail and is counted with remote covers");
            }
            File.WriteAllBytes(cover, makeCover(1600, 1200));
            var original = await images.GetPlaybackArtworkAsync(track, ct);
            check(original is { PixelWidth: 1600, PixelHeight: 1200 } && images.GetDiskCacheStats().FileCount == 2,
                "playback reads changed original without using the cached thumbnail or saving a full copy");
            check(images.ClearDiskCache() == 2 && images.GetDiskCacheStats() == (0, 0) &&
                  File.Exists(unrelated) && File.Exists(cover), "clear removes both cache types and leaves original artwork alone");
            original = await images.GetPlaybackArtworkAsync(track, ct);
            check(original?.PixelWidth == 1600 && images.GetDiskCacheStats().FileCount == 0,
                "playing after clear reads the original with zero additional disk cache");
            await images.GetImageAsync(track.CoverUrl, 64, ct);
            check(images.GetDiskCacheStats().FileCount == 1, "a thumbnail is regenerated on demand after clear");
        }
        finally { root.Delete(recursive: true); }
    }
}
