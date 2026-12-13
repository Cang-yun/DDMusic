using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal sealed partial class BilibiliApiClient
{
    public bool CanDiscover => true;

    public Task<IReadOnlyList<MusicChart>> GetChartsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<MusicChart>>([new("music", "音乐热榜")]);

    public async Task<TrackPage> LoadChartAsync(string id, int page, CancellationToken ct)
    {
        if (id != "music") throw new ArgumentException("未知的 B 站榜单", nameof(id));
        await InitializeVisitorAsync(ct);
        // Current music parent partition. The retired rid=3 still responds, but serves an old list.
        var data = await GetApiAsync("/x/web-interface/ranking/v2", ct, ("rid", "1003"), ("type", "all"));
        var ranked = data.Get("list").Rows().Select(row => MapTrack(row)).OfType<TrackItem>()
            .DistinctBy(track => track.ItemId).ToList();
        int offset = (Math.Max(1, page) - 1) * 30;
        return new(ranked.Skip(offset).Take(30).ToList(), offset + 30 < ranked.Count, "音乐热榜");
    }
}
