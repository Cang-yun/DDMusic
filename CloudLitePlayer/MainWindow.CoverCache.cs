using System.Windows;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private int _coverStatsRevision;

    private async void RefreshLiveDiskCacheLabel()
    {
        if (LiveDiskCacheText == null || _imageCache == null) return;
        CoverLimitText.Text = $"{_settings.CoverCacheLimitMB} MB";
        int revision = ++_coverStatsRevision;
        var (bytes, count) = await Task.Run(_imageCache.GetDiskCacheStats);
        if (revision != _coverStatsRevision) return;
        LiveDiskCacheText.Text = $"已用 {bytes / 1048576.0:0.##} MB · {count} 张";
    }

    private void CoverLimit_Click(object sender, RoutedEventArgs e)
    {
        var menu = NewMenu(CoverLimitButton, 172);
        MenuHeading(menu, "封面缓存上限");
        foreach (int mb in new[] { 100, 250, 500, 1024, 2048 })
            MenuAction(menu, $"{mb} MB", () => SetCoverLimitAsync(mb), _settings.CoverCacheLimitMB == mb);
        MenuDivider(menu);
        MenuAction(menu, "自定义…", async () =>
        {
            string? answer = Prompt("封面缓存上限", "输入 1 到 102400 之间的整数（MB）", _settings.CoverCacheLimitMB.ToString());
            if (answer == null) return;
            if (!int.TryParse(answer, out int mb) || ImageCacheService.NormalizeLimit(mb) != mb)
            {
                ShowToast("请输入 1 到 102400 之间的整数");
                return;
            }
            await SetCoverLimitAsync(mb);
        });
        ShowMenu(menu);
    }

    private async Task SetCoverLimitAsync(int mb)
    {
        if (_settings.CoverCacheLimitMB == mb) return;
        CoverLimitButton.IsEnabled = ClearCoverButton.IsEnabled = false;
        try
        {
            _settings.CoverCacheLimitMB = mb;
            CoverLimitText.Text = $"{mb} MB";
            AppSettingsService.SaveAsync(_settings);
            await Task.Run(() => _imageCache.SetDiskLimit(mb));
            if ((await Task.Run(_imageCache.GetDiskCacheStats)).TotalBytes > mb * 1048576L)
                ShowToast("部分封面正在使用，稍后将重试清理");
            RefreshLiveDiskCacheLabel();
        }
        finally { CoverLimitButton.IsEnabled = ClearCoverButton.IsEnabled = true; }
    }

    private async void ClearCoverCache_Click(object sender, RoutedEventArgs e)
    {
        CoverLimitButton.IsEnabled = ClearCoverButton.IsEnabled = false;
        try
        {
            int removed = await Task.Run(_imageCache.ClearDiskCache);
            int remaining = (await Task.Run(_imageCache.GetDiskCacheStats)).FileCount;
            RefreshLiveDiskCacheLabel();
            RefreshLiveMemoryLabel();
            ShowToast(remaining > 0 ? $"已清理 {removed} 张，剩余 {remaining} 张" :
                removed > 0 ? $"已清理 {removed} 张封面缓存" : "封面缓存已清空");
        }
        finally { CoverLimitButton.IsEnabled = ClearCoverButton.IsEnabled = true; }
    }
}
