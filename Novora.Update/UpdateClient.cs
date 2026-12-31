using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.IO.Compression;

namespace Novora.Update;

public sealed record ReleaseDownloads(string? PackageUrl = null, string? SetupUrl = null);
public sealed record VerifiedRelease(ReleaseManifest Manifest, byte[] ManifestBytes, byte[] Signature, string Source = "offline", ReleaseDownloads? Downloads = null)
{
    public string PackageDownloadUrl => Source == "author" ? Downloads?.PackageUrl ?? Manifest.PackageUrl : Manifest.PackageUrl;
    public SetupAsset? SetupDownload => Manifest.Setup is { } setup
        ? setup with { Url = Source == "author" ? Downloads?.SetupUrl ?? setup.Url : setup.Url } : null;
}
public sealed record UpdateCheckResult(bool Available, VerifiedRelease? Release, string Source = "author");
public sealed record UpdateEvent(string EventId, string InstallationId, string AttemptId, string Stage,
    string CurrentVersion, string? TargetVersion = null, string? ErrorCode = null, string? Source = null);
public sealed record DownloadSource(string Name, string Url);

public sealed class UpdateClient : IDisposable
{
    private readonly HttpClient http;
    public UpdateClient(HttpMessageHandler? handler = null)
    {
        http = handler is null ? new HttpClient() : new HttpClient(handler);
        http.Timeout = TimeSpan.FromMinutes(20);
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("NovoraUpdater", UpdatePackage.UpdaterVersion));
    }

    public async Task<UpdateCheckResult> CheckAsync(UpdateTrust trust, string currentVersion, CancellationToken token)
        => await CheckAsync(trust, currentVersion, null, token);

    public async Task<UpdateCheckResult> CheckAsync(UpdateTrust trust, string clientVersion, string? serverVersion, CancellationToken token)
    {
        UpdatePackage.ValidateTrust(trust);
        UpdatePackage.ParseVersion(clientVersion);
        if (serverVersion is not null) UpdatePackage.ParseVersion(serverVersion);
        try { return await CheckAuthorAsync(trust, clientVersion, serverVersion, token); }
        catch (HttpRequestException error) when (!token.IsCancellationRequested &&
            (error.StatusCode is null or System.Net.HttpStatusCode.RequestTimeout or System.Net.HttpStatusCode.TooManyRequests || (int)error.StatusCode >= 500))
        { return await CheckGitHubAsync(trust, clientVersion, serverVersion, token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return await CheckGitHubAsync(trust, clientVersion, serverVersion, token); }
    }

    private async Task<UpdateCheckResult> CheckAuthorAsync(UpdateTrust trust, string clientVersion, string? serverVersion, CancellationToken token)
    {
        var url = UpdatePackage.AuthorManifestUri(trust.AuthorBaseUrl);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        response.EnsureSuccessStatusCode();
        var bytes = await ReadSmallAsync(response.Content, 256 * 1024, deadline.Token);
        using var root = JsonDocument.Parse(bytes);
        var body = root.RootElement;
        if (!body.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True ||
            !body.TryGetProperty("source", out var source) || source.GetString() != "author")
            throw new InvalidDataException("作者端更新响应无效。");
        if (!body.TryGetProperty("available", out var available) || available.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("作者端未返回更新可用状态。");
        if (body.TryGetProperty("platform", out var platform) && platform.GetString() != "win-x64" ||
            body.TryGetProperty("channel", out var channel) && channel.GetString() != "stable")
            throw new InvalidDataException("作者端返回了不匹配的平台或渠道。");
        if (available.ValueKind == JsonValueKind.False) return new(false, null);
        if (!body.TryGetProperty("version", out var versionElement) || versionElement.ValueKind != JsonValueKind.String ||
            !body.TryGetProperty("repository", out var repositoryElement) || repositoryElement.ValueKind != JsonValueKind.String ||
            !body.TryGetProperty("manifestBase64", out var manifestElement) || manifestElement.ValueKind != JsonValueKind.String ||
            !body.TryGetProperty("signatureBase64", out var signatureElement) || signatureElement.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("作者端 Windows 发布清单字段不完整。");
        var repository = repositoryElement.GetString()!;
        if (!string.Equals(repository, trust.Repository, StringComparison.Ordinal)) throw new InvalidDataException("作者端发布仓库与本机信任配置不一致。");
        var manifestBytes = UpdatePackage.DecodeBase64(manifestElement.GetString()!, 64 * 1024, "签名清单");
        var signatureBytes = UpdatePackage.DecodeBase64(signatureElement.GetString()!, 1024, "签名");
        var manifest = UpdatePackage.VerifyManifest(manifestBytes, signatureBytes, trust, clientVersion, requireNewer: false);
        if (!string.Equals(manifest.Version, versionElement.GetString(), StringComparison.Ordinal)) throw new InvalidDataException("作者端推荐版本与签名清单版本不一致。");
        if (!IsNewer(manifest, clientVersion, serverVersion)) return new(false, null);
        ReleaseDownloads? downloads = null;
        if (body.TryGetProperty("downloads", out var downloadElement) && downloadElement.ValueKind != JsonValueKind.Null)
        {
            if (downloadElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("作者端下载地址格式无效。");
            downloads = downloadElement.Deserialize<ReleaseDownloads>(UpdatePackage.Json);
            if (downloads?.PackageUrl is { } packageUrl) UpdatePackage.ValidateDownloadUrl(packageUrl);
            if (downloads?.SetupUrl is { } setupUrl)
            {
                if (manifest.Setup is null) throw new InvalidDataException("此发布没有签名安装包信息。");
                UpdatePackage.ValidateDownloadUrl(setupUrl);
            }
        }
        return new(true, new(manifest, manifestBytes, signatureBytes, "author", downloads));
    }

    private async Task<UpdateCheckResult> CheckGitHubAsync(UpdateTrust trust, string clientVersion, string? serverVersion, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await http.GetAsync($"https://api.github.com/repos/{trust.Repository}/releases/latest", HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await ReadSmallAsync(response.Content, 256 * 1024, deadline.Token));
        var root = document.RootElement;
        if (root.GetProperty("draft").ValueKind != JsonValueKind.False || root.GetProperty("prerelease").ValueKind != JsonValueKind.False)
            throw new InvalidDataException("GitHub 兜底仅接受正式稳定发布。");
        var tag = root.GetProperty("tag_name").GetString();
        var assets = root.GetProperty("assets").EnumerateArray().ToArray();
        async Task<byte[]> Asset(string name, int maximum)
        {
            var matches = assets.Where(x => x.GetProperty("name").GetString() == name).ToArray();
            if (matches.Length != 1) throw new InvalidDataException("GitHub 发布缺少唯一的签名清单或签名文件。");
            var url = matches[0].GetProperty("browser_download_url").GetString()!;
            UpdatePackage.ValidateAssetUrl(url, trust.Repository);
            using var asset = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            asset.EnsureSuccessStatusCode();
            return await ReadSmallAsync(asset.Content, maximum, deadline.Token);
        }
        var bytes = await Asset("release-manifest.json", 64 * 1024);
        var signature = await Asset("release-manifest.sig", 1024);
        var manifest = UpdatePackage.VerifyManifest(bytes, signature, trust, clientVersion, requireNewer: false);
        if (tag != "v" + manifest.Version) throw new InvalidDataException("GitHub 标签与签名清单版本不一致。");
        return !IsNewer(manifest, clientVersion, serverVersion)
            ? new(false, null, "github") : new(true, new(manifest, bytes, signature, "github"), "github");
    }

    private static bool IsNewer(ReleaseManifest manifest, string clientVersion, string? serverVersion)
    {
        var current = manifest.PayloadType switch
        {
            UpdatePackage.ServerPayload => serverVersion ?? clientVersion,
            UpdatePackage.ClientPayload => clientVersion,
            _ => null
        };
        return current is not null && UpdatePackage.ParseVersion(manifest.Version) > UpdatePackage.ParseVersion(current);
    }

    private static async Task<byte[]> ReadSmallAsync(HttpContent content, int maximum, CancellationToken token)
    {
        if (content.Headers.ContentLength > maximum) throw new InvalidDataException("作者端响应超过大小限制。");
        await using var stream = await content.ReadAsStreamAsync(token);
        var bytes = new byte[maximum + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token);
        if (count > maximum) throw new InvalidDataException("作者端响应超过大小限制。");
        return bytes[..count];
    }

    internal static bool IsValidEvent(UpdateEvent updateEvent) =>
        IsUuid(updateEvent.EventId) && IsUuid(updateEvent.InstallationId) && IsUuid(updateEvent.AttemptId) &&
        updateEvent.Stage is ("check" or "available" or "verified" or "installing" or "succeeded" or "failed" or "rolled-back") &&
        IsStableVersion(updateEvent.CurrentVersion) && (updateEvent.TargetVersion is null || IsStableVersion(updateEvent.TargetVersion)) &&
        (updateEvent.ErrorCode is null || Regex.IsMatch(updateEvent.ErrorCode, "^[A-Z_]{1,48}$")) &&
        updateEvent.Source is (null or "author" or "github" or "offline");

    internal static bool IsUuid(string? value) => value is not null && Regex.IsMatch(value, "^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[1-5][0-9a-fA-F]{3}-[89abAB][0-9a-fA-F]{3}-[0-9a-fA-F]{12}$");

    public async Task SendEventAsync(UpdateTrust trust, UpdateEvent updateEvent, CancellationToken token)
    {
        if (!IsValidEvent(updateEvent))
            throw new InvalidDataException("Windows 更新事件字段无效。");
        var url = UpdatePackage.AuthorEventsUri(trust.AuthorBaseUrl);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(updateEvent, options: UpdatePackage.Json) };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.IsSuccessStatusCode) return;
        throw new HttpRequestException($"作者端更新统计请求失败（HTTP {(int)response.StatusCode}）。");
    }

    public async Task DownloadSetupAsync(SetupAsset setup, string destination, IProgress<UpdateProgress> progress, CancellationToken token,
        UpdateTrust? trust = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        await DownloadFileAsync(BuildSources(setup.Url, setup.Url, false, trust), destination, setup.Size,
            path => UpdateDownloadCache.VerifySetupAsync(path, setup, deadline.Token),
            "完整安装包", progress, deadline.Token);
    }

    private static bool IsStableVersion(string? value) => value is not null && value.Length <= 32 &&
        Regex.IsMatch(value, @"^\d+\.\d+\.\d+$") && value.Split('.').All(x => int.TryParse(x, out _));

    public async Task DownloadAsync(VerifiedRelease release, string directory, IProgress<UpdateProgress> progress, CancellationToken token,
        UpdateTrust? trust = null)
    {
        await UpdateDownloadCache.SaveReleaseAsync(release, directory, token);
        var signedUrl = release.Manifest.PackageUrl;
        var selectedUrl = release.PackageDownloadUrl;
        var authorOverride = release.Source == "author" && !string.Equals(selectedUrl, signedUrl, StringComparison.OrdinalIgnoreCase);
        await DownloadFileAsync(BuildSources(selectedUrl, signedUrl, authorOverride, trust), Path.Combine(directory, "payload.zip"), release.Manifest.Size,
            path => UpdatePackage.VerifyPayloadAsync(path, release.Manifest, token), "应用更新", progress, token);
    }

    private static IReadOnlyList<DownloadSource> BuildSources(string selectedUrl, string signedUrl, bool authorOverride, UpdateTrust? trust)
    {
        UpdatePackage.ValidateDownloadUrl(selectedUrl);
        var sources = new List<DownloadSource>();
        void Add(string name, string url)
        {
            UpdatePackage.ValidateDownloadUrl(url);
            if (sources.All(item => !string.Equals(item.Url, url, StringComparison.OrdinalIgnoreCase)))
                sources.Add(new(name, url));
        }
        if (authorOverride) Add("作者网盘直链", selectedUrl);
        else Add("发行清单直链", selectedUrl);
        if (!string.Equals(selectedUrl, signedUrl, StringComparison.OrdinalIgnoreCase)) Add("发行清单直链", signedUrl);
        if (trust is not null && UpdatePackage.IsGitHubReleaseAssetUrl(signedUrl, trust.Repository))
        {
            if (!sources.Any(item => string.Equals(item.Url, signedUrl, StringComparison.OrdinalIgnoreCase))) Add("GitHub 直连", signedUrl);
            foreach (var mirror in UpdatePackage.GetGitHubMirrors(trust))
            {
                try { Add(mirror.Name, UpdatePackage.ApplyGitHubMirror(mirror, signedUrl, trust.Repository)); }
                catch (InvalidDataException) { }
            }
        }
        return sources;
    }

    private async Task DownloadFileAsync(IReadOnlyList<DownloadSource> sources, string destination, long size, Func<string, Task> verify,
        string label, IProgress<UpdateProgress> progress, CancellationToken token)
    {
        if (sources.Count == 0) throw new InvalidDataException("没有可用的更新下载源。");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        if (File.Exists(destination))
        {
            progress.Report(new("正在校验已下载的" + label));
            try { await verify(destination); progress.Report(new("下载缓存完整性校验通过", size, size, PhaseId: "download-verified", Unit: "bytes")); return; }
            catch (InvalidDataException) { File.Delete(destination); }
        }
        var ordered = await OrderSourcesAsync(sources, size, label, progress, token);
        Exception? last = null;
        foreach (var source in ordered)
        {
            try
            {
                await DownloadFileFromSourceAsync(source, destination, size, verify, label, progress, token);
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (InvalidDataException error) { last = error; DeletePartial(destination); }
            catch (HttpRequestException error) { last = error; }
            catch (IOException error) { last = error; }
        }
        if (last is InvalidDataException invalidData) throw invalidData;
        throw new IOException($"所有下载源均不可用，{label}下载未完成。", last);
    }

    private async Task<IReadOnlyList<DownloadSource>> OrderSourcesAsync(IReadOnlyList<DownloadSource> sources, long size,
        string label, IProgress<UpdateProgress> progress, CancellationToken token)
    {
        // The author-provided storage link is an explicit release choice: keep it first
        // and do not spend extra requests probing it or the signed fallback URLs.
        if (sources.Count <= 1 || sources[0].Name == "作者网盘直链") return sources;
        progress.Report(new($"正在测速{label}下载源", 0, size));
        var probes = sources.Select(async source =>
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(6));
                using var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
                request.Headers.Range = new RangeHeaderValue(0, 64 * 1024 - 1);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode || response.StatusCode is not (System.Net.HttpStatusCode.OK or System.Net.HttpStatusCode.PartialContent)) return null;
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                var buffer = new byte[64 * 1024];
                var read = await stream.ReadAsync(buffer, timeout.Token);
                if (read == 0) return null;
                watch.Stop();
                return ((DownloadSource Source, double Score)?)(source, read / Math.Max(0.001, watch.Elapsed.TotalSeconds));
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
            catch (HttpRequestException) { return null; }
            catch (IOException) { return null; }
        }).ToArray();
        var results = await Task.WhenAll(probes);
        var fastest = results.Where(value => value.HasValue).Select(value => value!.Value)
            .OrderByDescending(value => value.Score).Select(value => value.Source).ToList();
        if (fastest.Count == 0) return sources;
        fastest.AddRange(sources.Where(source => fastest.All(item => !string.Equals(item.Url, source.Url, StringComparison.OrdinalIgnoreCase))));
        progress.Report(new($"已选择 {fastest[0].Name} 下载{label}", 0, size, Source: fastest[0].Name));
        return fastest;
    }

    private static void DeletePartial(string destination)
    {
        try { if (File.Exists(destination + ".partial")) File.Delete(destination + ".partial"); }
        catch (IOException) { }
    }

    private async Task DownloadFileFromSourceAsync(DownloadSource source, string destination, long size, Func<string, Task> verify,
        string label, IProgress<UpdateProgress> progress, CancellationToken token)
    {
        UpdatePackage.ValidateDownloadUrl(source.Url);
        var partial = destination + ".partial";
        var offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        if (offset > size) { File.Delete(partial); offset = 0; }
        if (offset == size)
        {
            progress.Report(new("正在校验已下载的" + label, offset, size, Source: source.Name, PhaseId: "downloading", Unit: "bytes"));
            try
            {
                await verify(partial);
                File.Move(partial, destination, true);
                progress.Report(new("下载缓存完整性校验通过", size, size, Source: source.Name, PhaseId: "downloading", Unit: "bytes"));
                return;
            }
            catch (InvalidDataException) { File.Delete(partial); offset = 0; }
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
        if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == System.Net.HttpStatusCode.PartialContent)
        {
            if (response.Content.Headers.ContentRange?.From != offset || response.Content.Headers.ContentRange?.Length != size)
                throw new InvalidDataException("下载续传范围不匹配。");
        }
        else offset = 0; // A server without Range support safely restarts the file.
        if (response.Content.Headers.ContentLength is long length && length != size - offset)
            throw new InvalidDataException("下载长度与签名清单不符。");
        try
        {
            await using (var output = new FileStream(partial, offset > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, true))
            await using (var input = await response.Content.ReadAsStreamAsync(token))
            {
                var buffer = new byte[128 * 1024];
                var current = offset;
                int count;
                var report = System.Diagnostics.Stopwatch.StartNew();
                progress.Report(new($"正在从 {source.Name} 下载{label}", current, size, Source: source.Name, PhaseId: "downloading", Unit: "bytes"));
                var started = System.Diagnostics.Stopwatch.StartNew();
                while ((count = await input.ReadAsync(buffer, token)) > 0)
                {
                    current += count;
                    if (current > size) throw new InvalidDataException("下载超过签名清单声明的大小。");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    if (report.ElapsedMilliseconds >= 200)
                    {
                        var speed = (long)(Math.Max(0, current - offset) / Math.Max(0.001, started.Elapsed.TotalSeconds));
                        progress.Report(new($"正在从 {source.Name} 下载{label}", current, size, Source: source.Name, BytesPerSecond: speed, PhaseId: "downloading", Unit: "bytes"));
                        report.Restart();
                    }
                }
                if (current != size) throw new IOException("下载连接提前结束，已保留进度，可继续下载。");
                progress.Report(new($"正在从 {source.Name} 下载{label}", current, size, Source: source.Name,
                    BytesPerSecond: (long)(Math.Max(0, current - offset) / Math.Max(0.001, started.Elapsed.TotalSeconds)), PhaseId: "downloading", Unit: "bytes"));
            }
            progress.Report(new("正在校验" + label, size, size, Source: source.Name, PhaseId: "downloading", Unit: "bytes"));
            await verify(partial);
            File.Move(partial, destination, true);
        }
        catch (InvalidDataException) { if (File.Exists(partial)) File.Delete(partial); throw; }
        // Cancellation, network and disk errors keep the partial file for the next download.
    }

    public static async Task<VerifiedRelease> ImportAsync(string bundle, string directory, UpdateTrust trust, string currentVersion,
        IProgress<UpdateProgress> progress, CancellationToken token, string? serverVersion = null)
    {
        using var zip = ZipFile.OpenRead(bundle);
        if (zip.Entries.Count != 3) throw new InvalidDataException("离线更新包应包含清单、签名和应用压缩包。");
        ZipArchiveEntry Entry(string name, long limit)
        {
            var entries = zip.Entries.Where(x => x.FullName == name).ToArray();
            if (entries.Length != 1 || entries[0].Length > limit) throw new InvalidDataException("离线更新包结构无效。");
            return entries[0];
        }
        async Task<byte[]> Read(ZipArchiveEntry entry)
        {
            await using var stream = entry.Open();
            var limit = entry.FullName.EndsWith(".sig", StringComparison.Ordinal) ? 1024 : 64 * 1024;
            var buffer = new byte[limit + 1];
            var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, token);
            if (count > limit) throw new InvalidDataException("离线元数据解压体积超过限制。");
            return buffer[..count];
        }
        var bytes = await Read(Entry("release-manifest.json", 64 * 1024));
        var signature = await Read(Entry("release-manifest.sig", 1024));
        var manifest = UpdatePackage.VerifyManifest(bytes, signature, trust, currentVersion, requireNewer: false);
        var installedVersion = manifest.PayloadType == UpdatePackage.ClientPayload ? currentVersion : serverVersion ?? currentVersion;
        if (UpdatePackage.ParseVersion(manifest.Version) <= UpdatePackage.ParseVersion(installedVersion))
            throw new InvalidDataException("该离线包不是当前安装版本的较新版本。");
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(Path.Combine(directory, "release-manifest.json"), bytes, token);
        await File.WriteAllBytesAsync(Path.Combine(directory, "release-manifest.sig"), signature, token);
        progress.Report(new("正在导入离线更新包"));
        var payload = Entry("payload.zip", UpdatePackage.MaximumPackageBytes);
        var path = Path.Combine(directory, "payload.zip");
        await using (var input = payload.Open())
        await using (var output = File.Create(path))
        {
            var buffer = new byte[128 * 1024];
            long written = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, token)) > 0)
            {
                written += count;
                if (written > manifest.Size) throw new InvalidDataException("离线应用包超过签名清单声明的大小。");
                await output.WriteAsync(buffer.AsMemory(0, count), token);
            }
        }
        await UpdatePackage.VerifyPayloadAsync(path, manifest, token);
        return new(manifest, bytes, signature);
    }

    public void Dispose() => http.Dispose();
}
