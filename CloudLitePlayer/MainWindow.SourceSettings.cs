using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;
using Microsoft.Win32;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private CancellationTokenSource? _sourceImport;

    private void ManageSources_Click(object sender, RoutedEventArgs e) => OpenSourceSettings(fromPreferences: true);

    private void OpenSourceSettings(bool fromPreferences)
    {
        SetSourceSettingsPage(true, fromPreferences);
        RefreshInstalledSources();
        SourceSettingsScroll.ScrollToTop();
        ShowSettingsOverlay();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (_isSettingsOpen && SourceSettingsScroll.Visibility == Visibility.Visible)
                SourceUrlBox.Focus();
        });
    }

    private void SettingsBack_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsBackBtn.Visibility == Visibility.Visible)
            SetSourceSettingsPage(false);
    }

    private void SetSourceSettingsPage(bool showSources, bool fromPreferences = false)
    {
        ActionPopup.IsOpen = false;
        LeaveDesktopSettings();
        PreferencesScroll.Visibility = showSources ? Visibility.Collapsed : Visibility.Visible;
        SourceSettingsScroll.Visibility = showSources ? Visibility.Visible : Visibility.Collapsed;
        bool showBack = showSources && fromPreferences;
        SettingsBackBtn.Visibility = showBack ? Visibility.Visible : Visibility.Collapsed;
        SettingsTitleText.Margin = new Thickness(showBack ? 42 : 0, 0, 42, 0);
        SettingsTitleText.Text = showSources ? "JS 音源" : "偏好设置";
    }

    private void RefreshInstalledSources()
    {
        string? active = _scripts.ActiveLxResolver?.Id;
        var rows = _scripts.Plugins.Select(plugin => new InstalledSourceRow(plugin, plugin.Id == active)).ToArray();
        InstalledSourcesList.ItemsSource = rows;
        EmptySourcesText.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ManageSourcesButton.ToolTip = rows.Length == 0 ? "从网址或文件导入" : $"已安装 {rows.Length} 个脚本";
        ImportSourceFileBtn.IsEnabled = _sourceImport == null;
        SourceUrlBox.IsReadOnly = _sourceImport != null;
        if (ImportSourceUrlBtn != null)
            ImportSourceUrlBtn.IsEnabled = _sourceImport == null && !string.IsNullOrWhiteSpace(SourceUrlBox.Text);
    }

    private void SourceUrlBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ImportSourceUrlBtn != null)
            ImportSourceUrlBtn.IsEnabled = _sourceImport == null && !string.IsNullOrWhiteSpace(SourceUrlBox.Text);
    }

    private async void SourceUrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !ImportSourceUrlBtn.IsEnabled) return;
        e.Handled = true;
        await ImportSourceUrlAsync();
    }

    private async void ImportSourceUrl_Click(object sender, RoutedEventArgs e) => await ImportSourceUrlAsync();

    private Task ImportSourceUrlAsync()
    {
        string address = SourceUrlBox.Text.Trim();
        return ImportSourceAsync(ct => _scripts.ImportFromUrlAsync(address, ct), "正在下载并验证脚本…");
    }

    private async void ImportSourceFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "音源脚本 (*.js)|*.js" };
        if (dialog.ShowDialog(this) == true)
            await ImportSourceAsync(ct => _scripts.ImportAsync(dialog.FileName, ct), "正在读取脚本…");
    }

    private async Task ImportSourceAsync(Func<CancellationToken, Task<ScriptPlugin>> import, string message)
    {
        if (_sourceImport != null) return;
        using var request = new CancellationTokenSource();
        _sourceImport = request;
        RefreshInstalledSources();
        SetSourceImportStatus(message);
        try
        {
            var plugin = await import(request.Token);
            SourceChanged(plugin.Id);
            await RefreshBrowseSourceAsync();
            SourceUrlBox.Clear();
            string hint = plugin.Enabled && plugin.Lx
                ? _scripts.ActiveLxResolver?.Id == plugin.Id ? "可在搜索框左侧切换平台。" : "点击「查看平台」可切换到此脚本。"
                : "";
            SetSourceImportStatus($"已导入「{plugin.Name}」。{hint}");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) { SetSourceImportStatus(error.Message); }
        finally
        {
            _sourceImport = null;
            RefreshInstalledSources();
        }
    }

    private void SetSourceImportStatus(string message)
    {
        SourceImportStatusText.Text = message;
        SourceImportStatusText.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OpenInstalledSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: InstalledSourceRow row } anchor) return;
        if (row.Plugin is { Lx: true, Enabled: true, LxSources.Length: > 0 })
        {
            try
            {
                if (!row.Plugin.SelectedLxPlatforms.Any())
                {
                    await ManagePlatformsAsync(row.Plugin);
                    return;
                }
                if (!row.Active) await SelectLxResolverAsync(row.Plugin);
                // Refreshing the installed rows can replace the button that initiated the request.
                var target = row.Active ? anchor : InstalledSourcesList;
                var menu = NewMenu(target);
                MenuHeading(menu, row.Plugin.Name);
                AddLxPlatformChoices(menu, _scripts.EnabledLxPlatforms(), fromSettings: true);
                ShowMenu(menu);
            }
            catch (Exception error) { ShowToast(error.Message); }
            return;
        }
        if (_scripts.Find(row.Plugin.Id) is not { } source) return;
        try
        {
            if (source.CanSearch)
            {
                CloseSettingsPanel();
                await SelectSearchSourceAsync(source, repeatSearch: false);
            }
            else if (source.CanLoadPlaylist)
                await OpenPluginPlaylistAsync(source, closeSettings: true);
        }
        catch (Exception error) { ShowToast(error.Message); }
    }

    private void InstalledSourceOptions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ScriptPlugin plugin } anchor || _sourceImport != null) return;
        var menu = NewMenu(anchor);
        MenuHeading(menu, plugin.Name);
        if (plugin is { Lx: true, LxSources.Length: > 0 })
            MenuAction(menu, "平台管理", () => ManagePlatformsAsync(plugin));
        if (plugin.Enabled && plugin.Lx && _scripts.ActiveLxResolver?.Id != plugin.Id)
            MenuAction(menu, "设为当前取链脚本", () => SelectLxResolverAsync(plugin));
        if (plugin.ImportUrl is { } url)
            MenuAction(menu, "从原网址更新…", () =>
            {
                SourceSettingsScroll.ScrollToTop();
                SourceUrlBox.Text = url;
                SourceUrlBox.Focus();
                SourceUrlBox.SelectAll();
                return Task.CompletedTask;
            });
        MenuAction(menu, plugin.Enabled ? "停用" : "启用", () => ChangeInstalledSource(plugin, () => _scripts.SetEnabled(plugin, !plugin.Enabled)));
        MenuAction(menu, "删除…", () => PlayerDialog.Confirm(this, "删除音源", $"删除「{plugin.Name}」？", "删除")
            ? ChangeInstalledSource(plugin, () => _scripts.Remove(plugin)) : Task.CompletedTask);
        ShowMenu(menu);
    }

    private async Task ManagePlatformsAsync(ScriptPlugin plugin)
    {
        var picker = new PlatformPicker(plugin);
        var dialog = picker.CreateDialog();
        dialog.Owner = this;
        if (dialog.ShowDialog() != true) return;
        var selected = picker.SelectedPlatforms;
        if (selected.SequenceEqual(plugin.SelectedLxPlatforms)) return;

        _scripts.SetSelectedLxPlatforms(plugin.Id, selected);
        InvalidateMatchSources();
        await RefreshBrowseSourceAsync();
        RefreshInstalledSources();
        SetSourceImportStatus("");
    }

    private async Task ChangeInstalledSource(ScriptPlugin plugin, Action change)
    {
        change();
        if (plugin.Lx && _settings.ActiveLxResolverId != _scripts.ActiveLxResolver?.Id)
        {
            _settings.ActiveLxResolverId = _scripts.ActiveLxResolverId = _scripts.ActiveLxResolver?.Id;
            AppSettingsService.Save(_settings);
        }
        SourceChanged(plugin.Id);
        await RefreshBrowseSourceAsync();
        RefreshInstalledSources();
        SetSourceImportStatus("");
    }

    private async Task RefreshBrowseSourceAsync()
    {
        string previous = _settings.BrowseProvider;
        RefreshSourceButton();
        if (previous != _settings.BrowseProvider)
        {
            AppSettingsService.Save(_settings);
            if (_activeViewKey.StartsWith($"search_{previous}_", StringComparison.Ordinal) ||
                _activeViewKey.StartsWith($"chart_{previous}_", StringComparison.Ordinal))
                await LoadDiscoverAsync();
        }
        UpdateQualityBadgeTexts();
    }

    private Task SelectLxResolverAsync(ScriptPlugin plugin) =>
        ChangeInstalledSource(plugin, () => _scripts.ActiveLxResolverId = plugin.Id);

    private sealed record InstalledSourceRow(ScriptPlugin Plugin, bool Active)
    {
        public string ActionLabel => Plugin.Lx ? (Plugin.SelectedLxPlatforms.Any() ? "查看平台" : "平台管理")
            : Plugin.Supports("search") ? "搜索" : "打开歌单";
        public bool HasAction => Plugin.Enabled && (Plugin.LxSources is { Length: > 0 } ||
            Plugin.Supports("search") || Plugin.Supports("getPlaylist") || Plugin.Supports("importPlaylist"));

        public string Detail
        {
            get
            {
                if (Plugin.Lx)
                {
                    string state = !Plugin.Enabled ? "已停用" : Active ? "当前取链脚本" : "兼容洛雪协议";
                    return $"{state} · 已选 {Plugin.SelectedLxPlatforms.Count()} / {Plugin.LxSources?.Length ?? 0} 个平台";
                }
                var capabilities = new List<string>();
                if (!Plugin.Enabled) capabilities.Add("已停用");
                if (Plugin.Supports("search")) capabilities.Add("曲库搜索");
                if (Plugin.Supports("getPlaylist") || Plugin.Supports("importPlaylist")) capabilities.Add("歌单");
                if (Plugin.Supports("searchLyrics") || Plugin.Supports("getLyric")) capabilities.Add("歌词");
                if (capabilities.Count == 0) capabilities.Add("播放地址");
                if (Plugin.Version.Length != 0) capabilities.Add(Plugin.Version);
                return string.Join(" · ", capabilities);
            }
        }
    }
}
