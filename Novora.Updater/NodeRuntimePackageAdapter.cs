using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Novora.Update;

namespace Novora.Updater;

/// <summary>Validates the existing .nvu envelope for the node-runtime component.</summary>
internal static class NodeRuntimePackageAdapter
{
    private const int MaximumManifestBytes = 64 * 1024;
    private const int MaximumSignatureBytes = 1024;

    public static async Task<ReleaseManifest> VerifyPackageAsync(
        ComponentUpdatePackage package,
        UpdateTrust trust,
        string currentVersion,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(package);
        var manifestBytes = UpdatePackage.ReadBounded(package.ManifestPath, MaximumManifestBytes);
        var signature = UpdatePackage.ReadBounded(package.SignaturePath, MaximumSignatureBytes);
        var manifest = VerifyManifest(manifestBytes, signature, trust, currentVersion);
        await UpdatePackage.VerifyPayloadAsync(package.PayloadPath, manifest, token);
        return manifest;
    }

    public static ReleaseManifest VerifyManifest(
        byte[] bytes,
        byte[] signature,
        UpdateTrust trust,
        string currentVersion)
    {
        ArgumentNullException.ThrowIfNull(trust);
        UpdatePackage.ValidateTrust(trust);
        if (bytes.Length > MaximumManifestBytes || signature.Length > MaximumSignatureBytes)
            throw new InvalidDataException("Node.js 运行时清单或签名超过大小限制。");

        using var rsa = RSA.Create();
        rsa.ImportFromPem(trust.PublicKeyPem);
        if (rsa.KeySize < 2048 || !rsa.VerifyData(bytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new InvalidDataException("Node.js 运行时清单签名验证失败。");

        var manifest = JsonSerializer.Deserialize<ReleaseManifest>(bytes, UpdatePackage.Json)
            ?? throw new InvalidDataException("Node.js 运行时清单为空。");
        var target = UpdatePackage.ParseVersion(manifest.Version);
        UpdatePackage.ParseVersion(manifest.MinimumVersion);
        var minimumUpdater = UpdatePackage.ParseVersion(manifest.MinimumUpdater);
        var current = UpdatePackage.ParseVersion(currentVersion);

        if (manifest.Format != 1 || manifest.Platform != "win-x64" ||
            manifest.PayloadType != UpdatePackage.NodeRuntimePayload || target <= current)
            throw new InvalidDataException("Node.js 运行时清单版本或 payload 类型无效。");
        if (target.Major != 24 || manifest.NodeMajor != 24 || manifest.DatabaseMode != "none")
            throw new InvalidDataException("Node.js 运行时更新必须是 Node 24 且不得携带数据库模式。");
        if (minimumUpdater > UpdatePackage.ParseVersion(UpdatePackage.UpdaterVersion))
            throw new InvalidDataException("当前 Updater 版本低于 Node.js 运行时清单要求。");
        if (manifest.Size <= 0 || manifest.Size > 4L * UpdatePackage.MaximumPackageBytes ||
            !System.Text.RegularExpressions.Regex.IsMatch(manifest.Sha256 ?? "", "^[A-Fa-f0-9]{64}$"))
            throw new InvalidDataException("Node.js 运行时 payload 大小或 SHA256 无效。");
        UpdatePackage.ValidateDownloadUrl(manifest.PackageUrl);
        if (manifest.Migrations is { Length: > 0 } || manifest.Requires is { Length: > 0 })
            throw new InvalidDataException("Node.js 运行时更新不得包含数据库迁移或业务组件兼容要求。");

        return manifest;
    }

    public static async Task<string> ReadNodeVersionAsync(string nodePath, CancellationToken token = default)
    {
        if (!File.Exists(nodePath)) throw new FileNotFoundException("找不到 Node.js 运行时。", nodePath);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(nodePath, "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.Start();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            var output = (await process.StandardOutput.ReadToEndAsync(deadline.Token)).Trim();
            if (process.ExitCode != 0 || !output.StartsWith('v'))
                throw new InvalidDataException("Node.js 运行时版本探测失败。");
            var version = output[1..].Trim();
            UpdatePackage.ParseVersion(version);
            return version;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            throw;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            throw new TimeoutException("Node.js 运行时版本探测超时。");
        }
    }

    public static async Task ValidateBinaryVersionAsync(string nodePath, string expectedVersion, CancellationToken token = default)
    {
        var actual = await ReadNodeVersionAsync(nodePath, token);
        if (!string.Equals(actual, expectedVersion, StringComparison.Ordinal))
            throw new InvalidDataException($"Node.js 运行时文件版本为 {actual}，与签名清单 {expectedVersion} 不一致。");
    }
}
