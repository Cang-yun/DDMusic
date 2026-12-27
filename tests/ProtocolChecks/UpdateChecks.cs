using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using CloudLitePlayer;
using CloudLitePlayer.Services;

internal static class UpdateChecks
{
    private static readonly Version NewVersion = new(Version.Parse(AppSettings.CurrentAppVersion).Major + 1, 0, 0);

    private static string Metadata(byte[] setup, string tag, bool prerelease = false, bool draft = false) =>
        JsonSerializer.Serialize(new
        {
            tag_name = tag, prerelease, draft, body = "更新说明",
            assets = new[]
            {
                new { name = UpdatePackage.Setup, size = setup.Length, digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(setup)) }
            }
        });

    private sealed class Feed(byte[] setup) : HttpMessageHandler
    {
        public bool RequestedSetup { get; private set; }
        public Queue<HttpStatusCode> Failures { get; } = new();
        public int Checks { get; private set; }
        public int GiteeChecks { get; private set; }
        public int GiteeDownloads { get; private set; }
        public int GitHubDownloads { get; private set; }
        public bool GiteeUnavailable { get; set; }
        public bool CorruptGitee { get; set; }
        public bool GiteeCurrent { get; set; }
        public string? Manifest { get; set; }
        public bool CorruptSetup { get; set; }
        public CancellationTokenSource? CancelDownload { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (request.Headers.Authorization != null || request.Headers.UserAgent.Count == 0)
                throw new InvalidOperationException("Unexpected update headers");
            string url = request.RequestUri!.AbsoluteUri;
            string package = $"https://github.com/Cang-yun/DDMusic/releases/download/v{NewVersion}/{UpdatePackage.Setup}";
            string gitee = $"https://gitee.com/leavesrain/DDMusic/releases/download/v{NewVersion}/";
            HttpContent content;
            if (url == "https://gitee.com/api/v5/repos/leavesrain/DDMusic/releases/latest")
            {
                GiteeChecks++;
                if (GiteeUnavailable) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                content = new StringContent(JsonSerializer.Serialize(new
                {
                    tag_name = GiteeCurrent ? "v" + AppSettings.CurrentAppVersion : "v" + NewVersion,
                    body = "更新说明",
                    assets = new[] { new { name = UpdatePackage.Setup }, new { name = "update.json" } }
                }));
            }
            else if (url == gitee + "update.json")
            {
                content = new StringContent(Manifest ?? JsonSerializer.Serialize(new
                {
                    version = NewVersion.ToString(), size = setup.Length, sha256 = Convert.ToHexString(SHA256.HashData(setup))
                }));
            }
            else if (url == "https://api.github.com/repos/Cang-yun/DDMusic/releases/latest")
            {
                Checks++;
                if (Failures.TryDequeue(out var status)) return Task.FromResult(new HttpResponseMessage(status));
                content = new StringContent(Metadata(setup, "v" + NewVersion));
            }
            else if (url == package || url == gitee + UpdatePackage.Setup)
            {
                RequestedSetup = true;
                if (url == package) GitHubDownloads++;
                else GiteeDownloads++;
                CancelDownload?.Cancel();
                content = new ByteArrayContent(CorruptSetup || (url != package && CorruptGitee) ? new byte[setup.Length] : setup);
            }
            else throw new InvalidOperationException("Unexpected update URL " + url);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    internal static async Task RunAsync(Action<bool, string> check, CancellationToken ct)
    {
        var settings = new AppSettings();
        check(UpdatePolicy.ShouldCheck(settings, false), "automatic checks default on");
        var previous = AppSettingsService.DeserializeSettings($$"""{"LastUpdateCheck":"{{DateTime.Today:yyyy-MM-dd}}"}""");
        check(!UpdatePolicy.ShouldCheck(previous, true) && UpdatePolicy.ShouldCheck(previous, false),
            "a check earlier today does not block a new launch, but a manual check during startup prevents a duplicate");
        UpdatePolicy.Remember(settings, NewVersion, UpdateChoice.Later);
        check(UpdatePolicy.ShouldCheck(settings, false), "later checks again on the next startup even on the same day");
        UpdatePolicy.Remember(settings, NewVersion, UpdateChoice.Ignore);
        var persisted = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
        check(UpdatePolicy.ShouldCheck(persisted, false) && !UpdatePolicy.ShouldPrompt(persisted, NewVersion, false)
            && UpdatePolicy.ShouldPrompt(persisted, new Version(NewVersion.Major, 0, 1), false)
            && UpdatePolicy.ShouldPrompt(persisted, NewVersion, true), "only automatic prompts for the ignored release stay suppressed");
        UpdatePolicy.Remember(settings, NewVersion, UpdateChoice.Later);
        check(UpdatePolicy.ShouldPrompt(settings, NewVersion, false), "later overrides a prior ignore on manual check");
        settings.CheckUpdatesAtStartup = false;
        check(!UpdatePolicy.ShouldCheck(settings, false) && UpdatePolicy.ShouldPrompt(settings, NewVersion, true),
            "manual checks remain available with startup checks off");

        byte[] sample = [1, 2, 3];
        var old = new Version(1, 0, 0);
        check(UpdateService.Parse(Metadata(sample, "v2.0.0", prerelease: true), old) == null &&
              UpdateService.Parse(Metadata(sample, "v2.0.0", draft: true), old) == null &&
              UpdateService.Parse("""{"tag_name":"v0.9.0"}""", old) == null &&
              UpdateService.Parse("""{"tag_name":"v1.0.0"}""", old) == null, "ignore preview, draft, older and same version releases");
        foreach (string metadata in new[] { Metadata(sample, "v1.2.0").Replace("digest", "missing"), Metadata(sample, "v1.2.0-rc"),
            Metadata([], "v1.2.0"), Metadata(sample, "v1.2.0").Replace("sha256:", "md5:") })
        {
            try { UpdateService.Parse(metadata, old); throw new Exception("Invalid release accepted"); }
            catch (InvalidDataException) { }
        }
        check(true, "reject invalid tags, empty packages, missing digests and unknown digests");
        var feed = new Feed(sample);
        using var client = new HttpClient(feed);
        var service = new UpdateService(client);
        var candidate = await service.CheckAsync(ct) ?? throw new Exception("Missing next release");
        check(candidate.Version == NewVersion && candidate.Notes == "更新说明" && candidate.Size == 3 &&
              feed.GiteeChecks == 1 && feed.Checks == 0, "Gitee release and manifest work without GitHub");
        feed.GiteeCurrent = true;
        check(await service.CheckAsync(ct) == null && feed.Checks == 0, "current Gitee release needs no manifest or GitHub");
        feed.GiteeCurrent = false;
        foreach (string manifest in new[] { "invalid", "{}", """{"version":"1.0.0","size":3,"sha256":"abc"}""",
            $$"""{"version":"{{NewVersion}}","size":3,"sha256":"abc"}""" })
        {
            feed.Manifest = manifest;
            int before = feed.Checks;
            check(await service.CheckAsync(ct) == candidate && feed.Checks == before + 1, "invalid Gitee manifest falls back to GitHub");
        }
        feed.Manifest = null;
        feed.GiteeUnavailable = true;
        int prior = feed.Checks;
        check(await service.CheckAsync(ct) == candidate && feed.Checks == prior + 1, "GitHub works while Gitee is unavailable");
        feed.Failures.Enqueue(HttpStatusCode.BadGateway);
        int retries = 0;
        var recovered = await service.CheckOnStartupAsync(ct, _ => retries++);
        check(recovered?.Version == NewVersion && retries == 1 && feed.Checks == prior + 3,
            "a transient startup error retries once and can still offer a release");
        feed.Failures.Enqueue(HttpStatusCode.TooManyRequests);
        try { await service.CheckOnStartupAsync(ct, _ => retries++); throw new Exception("rate limit ignored"); }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.TooManyRequests) { }
        check(retries == 1 && feed.Checks == prior + 4, "rate limited startup checks do not retry");
        feed.GiteeUnavailable = false;
        string stage = Directory.CreateTempSubdirectory("DDMusic-Update-").FullName;
        try
        {
            var flag = Path.Combine(stage, "restart.flag");
            File.WriteAllText(flag, typeof(AppInfo).Assembly.GetName().Version!.ToString());
            check(UpdateService.ConsumeRestartFlag(stage) && !UpdateService.ConsumeRestartFlag(stage),
                "a successful update brings the window forward only once");
            File.WriteAllText(flag, NewVersion.ToString());
            check(!UpdateService.ConsumeRestartFlag(stage) && !File.Exists(flag), "ignore another version's restart");
            File.WriteAllText(flag, typeof(AppInfo).Assembly.GetName().Version!.ToString());
            File.SetLastWriteTimeUtc(flag, DateTime.UtcNow.AddHours(-1));
            check(!UpdateService.ConsumeRestartFlag(stage) && !File.Exists(flag), "ignore stale restart flags");

            try { await service.DownloadAsync(candidate with { Version = old }, stage, new Progress<int>(), ct); throw new Exception("Downgrade accepted"); }
            catch (InvalidDataException) { }
            check(!feed.RequestedSetup, "reject downgrades before downloading");
            await service.DownloadAsync(candidate, stage, new Progress<int>(), ct);
            string setup = Path.Combine(stage, UpdatePackage.Setup);
            check(File.ReadAllBytes(setup).SequenceEqual(sample) && feed.GiteeDownloads == 1 &&
                feed.GitHubDownloads == 0, "download from Gitee first");
            File.Delete(setup);
            feed.CorruptGitee = true;
            await service.DownloadAsync(candidate, stage, new Progress<int>(), ct);
            check(File.ReadAllBytes(setup).SequenceEqual(sample) && feed.GiteeDownloads == 2 &&
                feed.GitHubDownloads == 1 && Directory.EnumerateFiles(stage).Count() == 1,
                "discard corrupt primary and verify the same version and digest on GitHub");
            File.Delete(setup);
            using var cancel = new CancellationTokenSource();
            feed.CancelDownload = cancel;
            try { await service.DownloadAsync(candidate, stage, new Progress<int>(), cancel.Token); throw new Exception("Cancellation ignored"); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            check(feed.GitHubDownloads == 1, "cancelled downloads never switch sources");
        }
        finally { Directory.Delete(stage, true); }
    }

    // Only run in the temporary fixture created by Test-Update.ps1.
    internal static async Task StageAsync(string packagePath, CancellationToken ct)
    {
        string root = AppContext.BaseDirectory;
        if (!root.StartsWith(Path.Combine(Path.GetTempPath(), "DDMusic-UpdateTest-"), StringComparison.OrdinalIgnoreCase)
            || !UpdateService.IsInstalled || !File.Exists(Path.Combine(root, "Data", "probe")))
            throw new InvalidOperationException("Isolated test directory required");
        var feed = new Feed(File.ReadAllBytes(packagePath));
        using var client = new HttpClient(feed);
        var service = new UpdateService(client);
        var release = await service.CheckAsync(ct) ?? throw new Exception("No test release");
        var progress = new Progress<int>();
        feed.CorruptSetup = true;
        try { await service.PrepareAsync(release, progress, ct); throw new Exception("Tampered update accepted"); }
        catch (InvalidDataException) { }
        if (!feed.RequestedSetup || Directory.EnumerateFileSystemEntries(Path.Combine(root, "Data", "Updates")).Any())
            throw new Exception("Rejected update not cleaned up");
        feed.CorruptSetup = false;
        using var cancel = new CancellationTokenSource();
        feed.CancelDownload = cancel;
        try { await service.PrepareAsync(release, progress, cancel.Token); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        if (Directory.EnumerateFileSystemEntries(Path.Combine(root, "Data", "Updates")).Any())
            throw new Exception("Cancelled update not cleaned up");
        feed.CancelDownload = null;
        await service.PrepareAsync(release, progress, ct);
        File.WriteAllText(Path.Combine(root, "verified"), release.Version.ToString());
    }
}
