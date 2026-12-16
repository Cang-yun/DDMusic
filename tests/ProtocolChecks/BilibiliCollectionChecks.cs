using System.IO;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class BilibiliCollectionChecks
{
    internal static void Run(Action<bool, string> check)
    {
        using var json = JsonDocument.Parse("""
        {
          "bvid":"BV1GJ411x7h7", "title":"视频", "owner":{"name":"合集作者"},
          "pages":[{"page":1,"cid":1,"part":"原视频上"},{"page":2,"cid":2,"part":"原视频下"}],
          "ugc_season":{"id":17,"title":"原声合集","cover":"//i0.hdslb.com/cover.jpg","sections":[
            {"episodes":[{"bvid":"BV1GJ411x7h7","title":"开场","cid":1,
             "arc":{"title":"视频一","author":{"name":"甲"},"duration":300,"pic":"//i0.hdslb.com/one.jpg"},
             "pages":[{"page":1,"cid":1,"part":"第一曲","duration":100},{"page":2,"cid":2,"part":"第二曲","duration":200}]}]},
            {"episodes":[{"bvid":"BV1xx411c7mD","title":"终曲","cid":3,
             "arc":{"title":"视频二","duration":123}},{"bvid":"BV1xx411c7mD","cid":3},{"title":"缺少视频编号"}]}
          ]}
        }
        """);
        var season = BilibiliApiClient.ReadCollection(json.RootElement);
        var songs = season.Tracks;
        check(season.Key == "season_17" && season.Title == "原声合集" && season.CoverUrl.StartsWith("https://") &&
            songs.Select(t => t.Name).SequenceEqual(["第一曲", "第二曲", "终曲"]),
            "Bilibili collections preserve section and part order and skip repeat and invalid entries");
        check(songs[1].ItemId == "BV1GJ411x7h7:2" && songs[1].BilibiliCid == 2 &&
            songs[1].DurationMs == 200000 && songs[1].Artists == "甲" && songs[2].Artists == "合集作者" &&
            songs[2].BilibiliCid == 3 && songs[2].OriginalTitle == "视频二" && songs[2].Album == season.Title &&
            songs.All(t => t.Source == MusicSource.Bilibili && t.ProviderId == MediaIdentity.Bilibili),
            "collection rows retain BV, CID, duration and uploader for playback and playlist addition");
        var parts = BilibiliApiClient.ReadCollection(json.RootElement, partsOnly: true);
        check(parts.Tracks.Count == 2 && parts.Tracks[1].Name == "原视频下" && parts.Key == "parts_BV1GJ411x7h7",
            "video parts can be requested separately from the collection");
        using var single = JsonDocument.Parse("""{"bvid":"BV1GJ411x7h7","cid":5,"title":"单曲"}""");
        try { _ = BilibiliApiClient.ReadCollection(single.RootElement); throw new Exception("unexpected collection"); }
        catch (InvalidDataException) { check(true, "an unrelated single video cannot masquerade as a collection"); }
    }
}
