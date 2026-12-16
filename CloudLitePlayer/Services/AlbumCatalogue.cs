using System.IO;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal sealed record AlbumChoice(string Mid, string Name, string Detail, string State = "");
internal sealed record AlbumResult(AlbumChoice Album, List<TrackItem> Tracks);

// QQ supplies metadata only. A track without an enabled QQ resolver uses the
// same pending identity as a portable playlist import until it is matched.
internal sealed class AlbumCatalogue(ScriptMusicProvider source)
{
    internal static string Mid(TrackItem song)
    {
        var data = song.ProviderData.GetValueOrDefault();
        if (data.Str("lxSource") != "tx") return "";
        var info = data.Get("lxMusicInfo");
        string id = info.Str("albumMid", info.Str("albumId"));
        return id.Length is > 0 and <= 40 && id.All(char.IsAsciiLetterOrDigit) ? id : "";
    }

    internal static AlbumChoice? Direct(TrackItem song) =>
        Mid(song) is { Length: > 0 } id
            ? new(id, song.Album, song.Artists, song.ProviderData.GetValueOrDefault().Get("lxMusicInfo").Str("albumDate", id))
            : null;

    internal async Task<(AlbumChoice[] Albums, TrackPage Page)> SearchAsync(string query, int page, CancellationToken ct)
    {
        var results = await source.SearchAsync(query, page, ct);
        var albums = results.Tracks.Select(Direct).OfType<AlbumChoice>()
            .Where(a => !string.IsNullOrWhiteSpace(a.Name)).DistinctBy(a => a.Mid).ToArray();
        return (albums, results);
    }

    internal static AlbumChoice? Exact(TrackItem song, IEnumerable<TrackItem> hits)
    {
        var matches = hits.Where(t => SongIdentity.Match(song, t) >= 95 &&
            SongIdentity.Title(t.Album) == SongIdentity.Title(song.Album))
            .Select(Direct).OfType<AlbumChoice>().DistinctBy(a => a.Mid).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal async Task<AlbumResult> LoadAsync(AlbumChoice choice, CancellationToken ct)
    {
        List<TrackItem> tracks = [];
        int total = 0;
        var pages = new HashSet<string>();
        do
        {
            ct.ThrowIfCancellationRequested();
            var batch = await source.AlbumPageAsync(choice.Mid, tracks.Count, ct);
            if (total != 0 && total != batch.Total || tracks.Count + batch.Songs.Count > batch.Total ||
                !pages.Add(string.Join('|', batch.Songs.Select(t => t.ItemId))) ||
                batch.Songs.Any(t => Mid(t) != choice.Mid))
                throw new InvalidDataException("专辑曲目有变动，请重新打开专辑");
            tracks.AddRange(batch.Songs);
            total = batch.Total;
        } while (tracks.Count < total);

        // Some releases have no disc or position tags. Preserve service order in that case.
        if (tracks.All(t => t.ProviderData.GetValueOrDefault().Int("albumIndex") > 0))
            tracks = tracks.OrderBy(t => t.ProviderData.GetValueOrDefault().Int("albumDisc"))
                .ThenBy(t => t.ProviderData.GetValueOrDefault().Int("albumIndex")).ToList();
        var artists = tracks.SelectMany(t => t.ArtistList).Select(a => a.Name).Where(s => s.Length > 0).Distinct().Take(4);
        string artist = string.Join("、", artists);
        return new(choice with { Name = tracks[0].Album, Detail = artist.Length > 0 ? artist : choice.Detail }, tracks);
    }

    internal static TrackItem ForMatching(TrackItem qqTrack)
    {
        var pending = new SharedSong(qqTrack.Name, qqTrack.Artists, qqTrack.Album, qqTrack.DurationMs).ToTrack();
        pending.CoverUrl = qqTrack.CoverUrl;
        pending.ProviderData = JsonSerializer.SerializeToElement(new
        {
            lxSource = "tx", lxMusicInfo = new { albumMid = Mid(qqTrack) }
        });
        pending.UnavailableReason = null;
        return pending;
    }
}
