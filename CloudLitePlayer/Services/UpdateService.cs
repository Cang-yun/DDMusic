using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace CloudLitePlayer.Services;

internal enum UpdateChoice { Later, Ignore, Install }

internal static class UpdatePolicy
{
    internal static bool ShouldCheck(AppSettings settings, bool checkedThisSession) =>
        settings.CheckUpdatesAtStartup && !checkedThisSession;

    internal static bool ShouldPrompt(AppSettings settings, Version version, bool manual) =>
        manual || (settings.CheckUpdatesAtStartup && settings.IgnoredUpdateVersion != version.ToString());

    internal static void Remember(AppSettings settings, Version version, UpdateChoice choice)
    {
        if (choice == UpdateChoice.Ignore) settings.IgnoredUpdateVersion = version.ToString();
        else if (settings.IgnoredUpdateVersion == version.ToString()) settings.IgnoredUpdateVersion = "";
    }
}

internal sealed record UpdateRelease(Version Version, string Notes, long Size, string Sha256)
{
    public string Download => $"https://github.com/Cang-yun/DDMusic/releases/download/v{Version}/{UpdatePackage.Setup}";
}

internal sealed class UpdateService(HttpClient client)
{
    private const string Latest = "https://api.github.com/repos/Cang-yun/DDMusic/releases/latest";
    private const int MaxBytes = 256 * 1024 * 1024;
    private static readonly string Root = AppContext.BaseDirectory;
    private static readonly string Updates = Path.Combine(MediaIdentity.DataDirectory, "Updates");
    private static readonly Version Current = Version.Parse(AppSettings.CurrentAppVersion);
    internal static readonly UpdateService Shared = new(new HttpClient(new HttpClientHandler { UseCookies = false }));
    internal static bool IsInstalled => MediaIdentity.IsInstalled &&
        string.Equals(Environment.ProcessPath, Path.Combine(Root, AppInfo.ExecutableName), StringComparison.OrdinalIgnoreCase) &&
        File.Exists(Path.Combine(Root, UpdatePackage.Helper));

    private async Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("DDMusic/" + Current);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;
        var status = response.StatusCode;
        response.Dispose();
        throw new HttpRequestException($"HTTP {(int)status}", null, status);
    }

    internal async Task<UpdateRelease?> CheckOnStartupAsync(CancellationToken ct, Action<HttpRequestException> onRetry)
    {
        try { return await CheckAsync(ct).ConfigureAwait(false); }
        catch (HttpRequestException error) when (!ct.IsCancellationRequested &&
            (error.StatusCode == null || error.StatusCode == System.Net.HttpStatusCode.RequestTimeout ||
             (int)error.StatusCode >= 500))
        {
            // One delayed retry within the same startup deadline. Never poll or retry a rate limit.
            onRetry(error);
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            return await CheckAsync(ct).ConfigureAwait(false);
        }
    }

    internal async Task<UpdateRelease?> CheckAsync(CancellationToken ct)
    {
        using var response = await GetAsync(Latest, ct).ConfigureAwait(false);
        var text = await SourceHttp.ReadTextAsync(response.Content, 2 * 1024 * 1024, ct).ConfigureAwait(false);
        return Parse(text, Current);
    }

    internal static UpdateRelease? Parse(string text, Version current)
    {
        using var json = JsonDocument.Parse(text);
        var data = json.RootElement;
        if (data.Bool("draft") || data.Bool("prerelease")) return null;
        string tag = data.Str("tag_name");
        if (!tag.StartsWith('v') || !Version.TryParse(tag[1..], out var version) ||
            version.Build < 0 || version.Revision >= 0 || tag != "v" + version)
            throw new InvalidDataException("无法识别发布版本");
        if (version <= current) return null;

        var setup = data.Get("assets").Rows().FirstOrDefault(a => a.Str("name") == UpdatePackage.Setup);
        var digest = setup.Str("digest");
        if (setup.Int("size") is <= 0 or > MaxBytes ||
            !digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 71 || !digest[7..].All(Uri.IsHexDigit))
            throw new InvalidDataException("新版安装包或校验信息尚未就绪，请稍后重试");
        string notes = data.Str("body").Trim();
        return new(version, notes.Length > 8000 ? notes[..8000] + "…" : notes,
            setup.Int("size"), digest[7..].ToLowerInvariant());
    }

    internal async Task DownloadAsync(UpdateRelease release, string stage, IProgress<int> progress, CancellationToken ct)
    {
        if (release.Version <= Current) throw new InvalidDataException("只能更新到更高版本");

        using var response = await GetAsync(release.Download, ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is long length && length != release.Size)
            throw new InvalidDataException("安装包大小不符，已取消安装");
        string setup = Path.Combine(stage, UpdatePackage.Setup);
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (var output = new FileStream(setup + ".part", FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long total = 0;
            int count, percent = 0;
            while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
            {
                total += count;
                if (total > release.Size) throw new InvalidDataException("安装包大小不符，已取消安装");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                int next = (int)(total * 100 / release.Size);
                if (next != percent) progress.Report(percent = next);
            }
            if (total != release.Size || Convert.ToHexStringLower(hash.GetHashAndReset()) != release.Sha256)
                throw new InvalidDataException("安装包校验失败，已取消安装");
        }
        File.Move(setup + ".part", setup);
    }

    internal async Task PrepareAsync(UpdateRelease release, IProgress<int> progress, CancellationToken ct)
    {
        if (!IsInstalled) throw new InvalidOperationException("Missing installer components");
        string id = Guid.NewGuid().ToString("N");
        string stage = Path.Combine(Updates, id);
        Directory.CreateDirectory(stage);
        try
        {
            await DownloadAsync(release, stage, progress, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var helper = Path.Combine(stage, UpdatePackage.Helper);
            File.Copy(Path.Combine(Root, UpdatePackage.Helper), helper);
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\DDMusic.Update." + id);
            var start = new ProcessStartInfo(helper)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = stage,
                ArgumentList = { Environment.ProcessId.ToString(), release.Version.ToString(), release.Sha256 }
            };
            using var process = Process.Start(start) ?? throw new IOException("Update helper failed to start");
            // Exit the player only after the helper has independently verified and locked the setup.
            await Task.Run(() =>
            {
                var timer = Stopwatch.StartNew();
                while (!ready.WaitOne(100))
                {
                    if (process.HasExited || timer.Elapsed > TimeSpan.FromSeconds(30))
                        throw new InvalidDataException("安装前校验失败，已取消更新");
                }
            }).ConfigureAwait(false);
        }
        catch
        {
            CleanStage(stage);
            throw;
        }
    }

    internal static bool ConsumeRestartFlag() => IsInstalled && ConsumeRestartFlag(Updates);

    internal static bool ConsumeRestartFlag(string updates)
    {
        var flag = new FileInfo(Path.Combine(updates, "restart.flag"));
        try
        {
            if (!flag.Exists) return false;
            bool current = flag.Length <= 64 && flag.LastWriteTimeUtc >= DateTime.UtcNow.AddMinutes(-5) &&
                Version.TryParse(File.ReadAllText(flag.FullName), out var version) &&
                version == typeof(AppInfo).Assembly.GetName().Version;
            flag.Delete();
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static void CleanPreviousStages()
    {
        try
        {
            if (!Directory.Exists(Updates)) return;
            foreach (string dir in Directory.EnumerateDirectories(Updates))
                if (Guid.TryParseExact(Path.GetFileName(dir), "N", out _) &&
                    (File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0)
                    CleanStage(dir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void CleanStage(string stage)
    {
        try
        {
            // Do not recursively remove arbitrary files. Keep a failed setup's log for diagnosis.
            foreach (string file in new[] { UpdatePackage.Helper, UpdatePackage.Setup, UpdatePackage.Setup + ".part" })
                File.Delete(Path.Combine(stage, file));
            if (!Directory.EnumerateFileSystemEntries(stage).Any()) Directory.Delete(stage);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
