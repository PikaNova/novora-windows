using System.Security.Cryptography;
using System.Text.Json;

namespace Novora.Update;

public sealed record CachedUpdate(VerifiedRelease Release, string Directory, bool PayloadReady, bool SetupReady);

public static class UpdateDownloadCache
{
    private sealed record DownloadMetadata(string Source, ReleaseDownloads? Downloads);

    public static async Task SaveReleaseAsync(VerifiedRelease release, string directory, CancellationToken token)
    {
        System.IO.Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(Path.Combine(directory, "release-manifest.json"), release.ManifestBytes, token);
        await File.WriteAllBytesAsync(Path.Combine(directory, "release-manifest.sig"), release.Signature, token);
        UpdatePackage.WriteAtomic(Path.Combine(directory, "download.json"), new DownloadMetadata(release.Source, release.Downloads));
    }

    public static async Task<CachedUpdate> ReadAsync(string directory, UpdateTrust trust, string clientVersion,
        string serverVersion, CancellationToken token)
    {
        UpdatePackage.ValidateTrust(trust);
        var bytes = UpdatePackage.ReadBounded(Path.Combine(directory, "release-manifest.json"), 64 * 1024);
        var signature = UpdatePackage.ReadBounded(Path.Combine(directory, "release-manifest.sig"), 1024);
        var manifest = UpdatePackage.VerifyManifest(bytes, signature, trust, clientVersion, requireNewer: false);
        var current = manifest.PayloadType == UpdatePackage.ClientPayload ? clientVersion : serverVersion;
        if (manifest.PayloadType is not (UpdatePackage.ClientPayload or UpdatePackage.ServerPayload) ||
            UpdatePackage.ParseVersion(manifest.Version) <= UpdatePackage.ParseVersion(current))
            throw new InvalidDataException("缓存版本已安装或不属于当前更新类型。");
        var metadataPath = Path.Combine(directory, "download.json");
        var metadata = File.Exists(metadataPath)
            ? JsonSerializer.Deserialize<DownloadMetadata>(UpdatePackage.ReadBounded(metadataPath, 16 * 1024), UpdatePackage.Json) : null;
        var source = metadata?.Source is "author" or "github" or "offline" ? metadata.Source : "offline";
        var downloads = metadata?.Downloads;
        if (downloads?.PackageUrl is { } packageUrl) UpdatePackage.ValidateDownloadUrl(packageUrl);
        if (downloads?.SetupUrl is { } setupUrl) UpdatePackage.ValidateDownloadUrl(setupUrl);
        var release = new VerifiedRelease(manifest, bytes, signature, source, downloads);
        var payload = Path.Combine(directory, "payload.zip");
        var payloadReady = false;
        if (File.Exists(payload))
        {
            await UpdatePackage.VerifyPayloadAsync(payload, manifest, token);
            payloadReady = true;
        }
        var setupReady = false;
        var setup = Path.Combine(directory, "setup.exe");
        if (manifest.Setup is { } asset && File.Exists(setup))
        {
            await VerifySetupAsync(setup, asset, token);
            setupReady = true;
        }
        return new(release, directory, payloadReady, setupReady);
    }

    public static async Task VerifySetupAsync(string path, SetupAsset setup, CancellationToken token)
    {
        if (new FileInfo(path).Length != setup.Size) throw new InvalidDataException("完整安装包长度与签名清单不符。");
        await using var file = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token));
        if (!hash.Equals(setup.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("完整安装包 SHA256 校验失败。");
    }
}
