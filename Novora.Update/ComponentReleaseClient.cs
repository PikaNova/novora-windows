using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Novora.Update;

public sealed record ComponentArtifact(string Url, long Size, string Sha256);
public sealed record ComponentReleaseManifest(int Format, string Component, string Version, string Platform,
    string Channel, string MinimumUpdater, ComponentArtifact Artifact, Dictionary<string, string>? Requires = null,
    string? Notes = null);
public sealed record VerifiedComponentRelease(ComponentReleaseManifest Manifest, byte[] ManifestBytes,
    byte[] SignatureBytes, bool IsCompatible, string? CompatibilityIssue);

/// <summary>Reads and verifies signed component release metadata and downloads only hash-verified artifacts.</summary>
public sealed class ComponentReleaseClient : IDisposable
{
    private static readonly HashSet<string> Components = new(StringComparer.Ordinal)
    {
        "web", "api", "web-api", "control-center", "launcher", "service-host", "updater", "node-runtime"
    };
    private static readonly Regex StableVersion = new(@"^\d+\.\d+\.\d+$", RegexOptions.CultureInvariant);
    private static readonly Regex Sha256 = new(@"^[A-Fa-f0-9]{64}$", RegexOptions.CultureInvariant);
    private static bool IsStableVersion(string? value) => value is not null && StableVersion.IsMatch(value);
    private readonly HttpClient http;

    public ComponentReleaseClient(HttpMessageHandler? handler = null)
    {
        http = handler is null ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) : new HttpClient(handler);
        http.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task<VerifiedComponentRelease?> QueryAsync(UpdateTrust trust, string component, string channel,
        string? currentComponentVersion, string updaterVersion,
        IReadOnlyDictionary<string, string>? installedComponentVersions = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(trust);
        if (!Components.Contains(component)) throw new InvalidDataException("组件名称无效。");
        if (channel is not ("stable" or "beta")) throw new InvalidDataException("组件更新渠道无效。");
        var current = currentComponentVersion is null ? null : UpdatePackage.ParseVersion(currentComponentVersion);
        var updater = UpdatePackage.ParseVersion(updaterVersion);
        UpdatePackage.ValidateTrust(trust);

        var baseUri = UpdatePackage.ValidateAuthorBaseUrl(trust.AuthorBaseUrl);
        var query = $"component={Uri.EscapeDataString(component)}&platform=win-x64&channel={Uri.EscapeDataString(channel)}";
        var uri = new Uri($"{baseUri.Scheme}://{baseUri.Host}/api/component-release-manifest?{query}");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        response.EnsureSuccessStatusCode();
        var bodyBytes = await ReadBoundedAsync(response.Content, 128 * 1024, deadline.Token);
        using var document = JsonDocument.Parse(bodyBytes);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            throw new InvalidDataException("组件发布查询响应无效。");
        if (!root.TryGetProperty("available", out var available) || available.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("组件发布查询未返回可用状态。");
        RequireEcho(root, "component", component);
        RequireEcho(root, "platform", "win-x64");
        RequireEcho(root, "channel", channel);
        if (available.ValueKind == JsonValueKind.False) return null;

        var manifestBytes = RequiredBase64(root, "manifestBase64", 64 * 1024, "签名清单");
        var signatureBytes = RequiredBase64(root, "signatureBase64", 1024, "签名");
        ComponentReleaseManifest manifest;
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(trust.PublicKeyPem);
            if (rsa.KeySize < 2048 || !rsa.VerifyData(manifestBytes, signatureBytes,
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                throw new InvalidDataException("组件清单签名验证失败。");
        }
        catch (CryptographicException error)
        {
            throw new InvalidDataException("组件清单签名验证失败。", error);
        }

        try
        {
            manifest = JsonSerializer.Deserialize<ComponentReleaseManifest>(manifestBytes, UpdatePackage.Json)
                ?? throw new InvalidDataException("组件清单为空。");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("组件清单 JSON 无效。", error);
        }
        ValidateManifest(manifest, component, channel);
        RequireEcho(root, "version", manifest.Version);
        if (!root.TryGetProperty("manifest", out var echoedManifest) || echoedManifest.ValueKind != JsonValueKind.Object ||
            !echoedManifest.TryGetProperty("version", out var echoedVersion) || echoedVersion.ValueKind != JsonValueKind.String || echoedVersion.GetString() != manifest.Version)
            throw new InvalidDataException("响应清单与签名清单版本不一致。");

        string? issue = null;
        if (current is null) issue = "未提供当前组件版本。";
        else if (UpdatePackage.ParseVersion(manifest.Version) <= current) issue = "目标版本不高于当前组件版本。";
        else if (updater < UpdatePackage.ParseVersion(manifest.MinimumUpdater)) issue = "当前 Updater 版本低于清单要求。";
        else if (manifest.Requires is not null)
        {
            foreach (var (requiredComponent, requiredVersion) in manifest.Requires)
            {
                if (installedComponentVersions is null || !installedComponentVersions.TryGetValue(requiredComponent, out var installed) ||
                    !IsStableVersion(installed) || installed != requiredVersion)
                {
                    issue = $"组件 {requiredComponent} 必须为版本 {requiredVersion}。";
                    break;
                }
            }
        }
        return new(manifest, manifestBytes, signatureBytes, issue is null, issue);
    }

    private static void ValidateManifest(ComponentReleaseManifest manifest, string component, string channel)
    {
        if (manifest.Format != 1 || !Components.Contains(manifest.Component) || manifest.Component != component ||
            !StableVersion.IsMatch(manifest.Version) || manifest.Platform != "win-x64" || manifest.Channel != channel ||
            !StableVersion.IsMatch(manifest.MinimumUpdater))
            throw new InvalidDataException("组件清单版本、组件、平台或渠道字段无效。");
        UpdatePackage.ParseVersion(manifest.Version);
        UpdatePackage.ParseVersion(manifest.MinimumUpdater);
        var artifact = manifest.Artifact;
        if (artifact is null || artifact.Size <= 0 || artifact.Size > 4L * 1024 * 1024 * 1024 ||
            artifact.Sha256 is null || artifact.Url is null || !Sha256.IsMatch(artifact.Sha256) || artifact.Url.Length > 8192 ||
            !Uri.TryCreate(artifact.Url, UriKind.Absolute, out var artifactUri) ||
            artifactUri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(artifactUri.Host) ||
            artifactUri.UserInfo.Length != 0 || artifactUri.Fragment.Length != 0)
            throw new InvalidDataException("组件 artifact 地址、大小或 SHA256 无效。");
        if (manifest.Requires is { } requirements)
        {
            foreach (var (name, version) in requirements)
            {
                if (!Components.Contains(name) || !IsStableVersion(version))
                    throw new InvalidDataException("组件 requires 字段无效。");
                UpdatePackage.ParseVersion(version);
            }
        }
        if (manifest.Notes is { Length: > 16000 }) throw new InvalidDataException("组件说明超过长度限制。");
    }

    private static void RequireEcho(JsonElement root, string name, string expected)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String || value.GetString() != expected)
            throw new InvalidDataException($"组件发布响应的 {name} 与请求或签名清单不一致。");
    }

    private static byte[] RequiredBase64(JsonElement root, string name, int maximum, string label)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"组件发布响应缺少{label}。");
        return UpdatePackage.DecodeBase64(value.GetString()!, maximum, label);
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maximum, CancellationToken token)
    {
        if (content.Headers.ContentLength > maximum) throw new InvalidDataException("组件发布响应超过大小限制。");
        await using var stream = await content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, token);
            if (read == 0) return output.ToArray();
            if (output.Length + read > maximum) throw new InvalidDataException("组件发布响应超过大小限制。");
            output.Write(buffer, 0, read);
        }
    }

    public async Task DownloadAsync(VerifiedComponentRelease release, string destination,
        IProgress<UpdateProgress> progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var artifact = release.Manifest.Artifact;
        if (artifact is null || artifact.Size <= 0 || artifact.Size > 4L * 1024 * 1024 * 1024 ||
            !Sha256.IsMatch(artifact.Sha256) || !Uri.TryCreate(artifact.Url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("组件 artifact 地址、大小或 SHA256 无效。");

        var target = Path.GetFullPath(destination);
        var directory = Path.GetDirectoryName(target) ?? throw new InvalidDataException("下载目标路径无效。");
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.download");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(30));
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("组件 artifact 下载发生了非 HTTPS 重定向。");
            if (response.Content.Headers.ContentLength is long contentLength && contentLength != artifact.Size)
                throw new InvalidDataException("组件 artifact 长度与签名清单不一致。");

            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long total = 0;
            while (true)
            {
                var read = await input.ReadAsync(buffer, deadline.Token);
                if (read == 0) break;
                total += read;
                if (total > artifact.Size) throw new InvalidDataException("组件 artifact 超过签名清单声明的大小。");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), deadline.Token);
                progress.Report(new UpdateProgress("下载组件", total, artifact.Size, PhaseId: "downloading", Unit: "bytes"));
            }
            await output.FlushAsync(deadline.Token);
            if (total != artifact.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(artifact.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("组件 artifact 长度或 SHA256 与签名清单不一致。");
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
    public void Dispose() => http.Dispose();
}
