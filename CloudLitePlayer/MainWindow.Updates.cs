using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private bool _checkingUpdates;
    private bool _checkedThisSession;
    private UpdateRelease? _pendingUpdate;

    private void AutoUpdateToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.CheckUpdatesAtStartup = AutoUpdateToggle.IsChecked == true;
        AppSettingsService.Save(_settings);
        if (!_settings.CheckUpdatesAtStartup) ClearPendingUpdate();
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        if (!UpdateService.IsInstalled) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), _libraryLifetime.Token);
            if (_checkedThisSession) return;
            await Task.Run(UpdateService.CleanPreviousStages, _libraryLifetime.Token);
            if (UpdatePolicy.ShouldCheck(_settings, _checkedThisSession))
                await CheckUpdatesAsync(manual: false);
        }
        catch (OperationCanceledException) { }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e) =>
        await CheckUpdatesAsync(manual: true);

    private static string CheckFailure(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } code } => $"HTTP {(int)code}",
        HttpRequestException http => http.HttpRequestError.ToString(),
        OperationCanceledException => "请求超时",
        _ => error.GetType().Name
    };

    private async Task CheckUpdatesAsync(bool manual)
    {
        if (_checkingUpdates || _isReallyExiting) return;
        _checkingUpdates = true;
        _checkedThisSession = true;
        ClearPendingUpdate();
        CheckUpdateButton.IsEnabled = false;
        CheckUpdateButton.Content = "检查中…";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_libraryLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var release = manual ? await UpdateService.Shared.CheckAsync(timeout.Token) :
                await UpdateService.Shared.CheckOnStartupAsync(timeout.Token, failure =>
                    DiagnosticLogger.Warn("UpdateRetry", $"启动检查遇到 {CheckFailure(failure)}，2 秒后重试"));
            if (_isReallyExiting) return;
            if (!manual)
                DiagnosticLogger.Info("Update", release == null ? "启动检查完成，已是最新版本" : $"启动检查发现 v{release.Version}");
            if (release == null)
            {
                if (manual) ShowToast("已是最新版本");
                return;
            }
            if (!UpdatePolicy.ShouldPrompt(_settings, release.Version, manual)) return;

            if (!IsActive || !IsVisible || _isHiddenToTray || WindowState == WindowState.Minimized)
            {
                _pendingUpdate = release;
                Activated += OnUpdateActivated;
                return;
            }
            OfferUpdate(release);
        }
        catch (Exception error)
        {
            if (!_isReallyExiting)
                DiagnosticLogger.Warn("Update", $"{(manual ? "手动" : "启动")}检查失败，{CheckFailure(error)}");
            if (manual && !_isReallyExiting)
                ShowToast(error is InvalidDataException ? error.Message : "检查更新失败，请稍后重试");
        }
        finally
        {
            _checkingUpdates = false;
            CheckUpdateButton.Content = "检查更新";
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private void ClearPendingUpdate()
    {
        _pendingUpdate = null;
        Activated -= OnUpdateActivated;
    }

    private void OnUpdateActivated(object? sender, EventArgs e)
    {
        // Never steal focus from a game, the tray or another dialog.
        Dispatcher.InvokeAsync(() =>
        {
            if (_isReallyExiting || !IsActive || _pendingUpdate is not { } release) return;
            ClearPendingUpdate();
            OfferUpdate(release);
        });
    }

    private void OfferUpdate(UpdateRelease release)
    {
        if (!UpdateService.IsInstalled)
        {
            ShowToast("请使用完整安装包更新至 v" + release.Version);
            return;
        }

        var choice = UpdateChoice.Later;
        var dialog = CreateUpdateDialog(release, result => choice = result);
        dialog.Owner = this;
        dialog.ShowDialog();
        if (_isReallyExiting) return;
        UpdatePolicy.Remember(_settings, release.Version, choice);
        AppSettingsService.Save(_settings);
        if (choice == UpdateChoice.Install) ExitFromTray();
    }

    internal PlayerDialog CreateUpdateDialog(UpdateRelease release, Action<UpdateChoice> select)
    {
        var dialog = new PlayerDialog($"发现新版本 v{release.Version}", 480);
        var ignore = PlayerDialog.Action("忽略本次更新");
        var later = PlayerDialog.Action("稍后");
        var install = PlayerDialog.Action("立即", primary: true);
        later.Margin = new Thickness(0, 0, 8, 0);
        var actions = new Grid
        {
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Children = { ignore } },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { later, install } }
            }
        };
        var status = new TextBlock
        {
            Text = $"更新包 {release.Size / 1048576.0:0.#} MB，下载完成后将自动安装并重启。",
            Margin = new Thickness(0, 0, 0, 16)
        };
        var body = new StackPanel();
        if (release.Notes.Length > 0)
            body.Children.Add(new ScrollViewer
            {
                MaxHeight = 210, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Margin = new Thickness(0, 0, 0, 16),
                Content = new TextBlock { Text = release.Notes, TextWrapping = TextWrapping.Wrap, LineHeight = 22 }
            });
        body.Children.Add(status);
        body.Children.Add(actions);
        dialog.SetBody(body);

        CancellationTokenSource? download = null;
        bool verifying = false, cancelling = false;
        ignore.Click += (_, _) => { select(UpdateChoice.Ignore); dialog.Close(); };
        later.Click += (_, _) => dialog.Close();
        dialog.Closing += (_, e) =>
        {
            if (download == null || _isReallyExiting) return;
            // Wait for the transfer to unwind before closing. Once handed off, setup owns the files.
            e.Cancel = true;
            if (verifying || cancelling) return;
            cancelling = true;
            status.Text = "正在取消…";
            download.Cancel();
        };
        install.Click += async (_, _) =>
        {
            if (download != null) return;
            download = CancellationTokenSource.CreateLinkedTokenSource(_libraryLifetime.Token);
            actions.Visibility = Visibility.Collapsed;
            var cancel = PlayerDialog.Action("取消下载");
            cancel.HorizontalAlignment = HorizontalAlignment.Right;
            cancel.Click += (_, _) => dialog.Close();
            body.Children.Add(cancel);
            status.Text = "正在下载更新 0%";
            download.CancelAfter(TimeSpan.FromMinutes(15));
            var progress = new Progress<int>(percent =>
            {
                if (download == null || cancelling) return;
                verifying = percent >= 100;
                cancel.IsEnabled = !verifying;
                status.Text = verifying ? "正在校验安装包…" : $"正在下载更新 {percent}%";
            });
            try
            {
                await UpdateService.Shared.PrepareAsync(release, progress, download.Token);
                select(UpdateChoice.Install);
            }
            catch (OperationCanceledException)
            {
                if (!cancelling && !_isReallyExiting) ShowToast("更新下载超时，请重试");
            }
            catch (Exception error)
            {
                if (!_isReallyExiting)
                    ShowToast(error is InvalidDataException ? error.Message : "更新下载失败，请稍后重试");
            }
            finally
            {
                download.Dispose();
                download = null;
                if (dialog.IsVisible) dialog.Close();
            }
        };

        return dialog;
    }
}
