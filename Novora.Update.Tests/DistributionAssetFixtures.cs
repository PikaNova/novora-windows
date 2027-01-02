using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Novora.Update;

internal static class DistributionAssetFixtures
{
    public static async Task RunAsync(string directory, string trustPath, string minimumVersion)
    {
        var trust = JsonSerializer.Deserialize<UpdateTrust>(File.ReadAllText(trustPath), UpdatePackage.Json)!;
        using var index = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "distribution-index.json")));
        var version = index.RootElement.GetProperty("version").GetString()!;
        Check(index.RootElement.GetProperty("complete").GetBoolean(), "completion marker");
        var listed = index.RootElement.GetProperty("files").EnumerateArray().ToArray();
        var actual = Directory.GetFiles(directory).Select(Path.GetFileName).Where(x => x != "distribution-index.json").Order().ToArray();
        Check(listed.Select(x => x.GetProperty("name").GetString()).Order().SequenceEqual(actual), "exact artifact inventory");
        foreach (var item in listed)
            Check(new FileInfo(Path.Combine(directory, item.GetProperty("name").GetString()!)).Length == item.GetProperty("size").GetInt64(), "recorded asset length");
        Check(!Directory.GetFiles(directory).Any(x => x.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)), "no private key output");
        using var rsa = RSA.Create();
        rsa.ImportFromPem(trust.PublicKeyPem);
        var setup = Path.Combine(directory, $"Novora-Setup-{version}.exe");
        using var setupStream = File.OpenRead(setup);
        var setupHash = Convert.ToHexString(SHA256.HashData(setupStream));
        foreach (var (type, label) in new[] { ("server", "App"), ("client", "Client"), ("web-api", "WebApi"), ("web", "Web"), ("api", "Api") })
        {
            var stem = type == "server" ? "release-manifest" : type + "-payload-manifest";
            var manifestBytes = File.ReadAllBytes(Path.Combine(directory, stem + ".json"));
            var signatureBytes = File.ReadAllBytes(Path.Combine(directory, stem + ".sig"));
            var manifest = UpdatePackage.VerifyManifest(manifestBytes, signatureBytes, trust, minimumVersion);
            Check(manifest.PayloadType == type && manifest.Version == version, type + " manifest type/version");
            Check(manifest.Setup is { } bound && bound.Size == setupStream.Length && bound.Sha256 == setupHash &&
                Path.GetFileName(new Uri(bound.Url).AbsolutePath) == Path.GetFileName(setup), type + " bound to the same full installer");
            var payload = Path.Combine(directory, $"Novora-{label}-{version}-win-x64.zip");
            Check(Path.GetFileName(new Uri(manifest.PackageUrl).AbsolutePath) == Path.GetFileName(payload), type + " package URL");
            await UpdatePackage.VerifyPayloadAsync(payload, manifest, CancellationToken.None);
            using var offline = ZipFile.OpenRead(Path.Combine(directory, $"Novora-{label}-{version}-win-x64.nvu"));
            Check(offline.Entries.Select(x => x.FullName).Order().SequenceEqual(new[] { "payload.zip", "release-manifest.json", "release-manifest.sig" }.Order()), type + " offline container entries");
            Check(Read(offline, "release-manifest.json").SequenceEqual(manifestBytes) && Read(offline, "release-manifest.sig").SequenceEqual(signatureBytes), type + " same online/offline signatures");
            using var nestedPayload = offline.GetEntry("payload.zip")!.Open();
            Check(Convert.ToHexString(SHA256.HashData(nestedPayload)) == manifest.Sha256, type + " offline payload matches online payload");
            using var archive = ZipFile.OpenRead(payload);
            var entries = archive.Entries.Select(x => x.FullName).ToArray();
            foreach (var entry in entries) UpdatePackage.ValidatePayloadBoundary(type, entry);
            if (type == "web") Check(entries.All(x => x.StartsWith("dist/")), "Web only contains dist");
            if (type == "api") Check(!entries.Any(x => x.StartsWith("dist/")), "API excludes Web");
            if (type == "web-api") Check(entries.Contains("dist/index.html") && entries.Contains("server-build/index.js"), "combined business payload complete");
            if (type == "client") Check(entries.All(x => UpdatePackage.IsDesktopPayloadFile(x, true)) &&
                entries.Contains("Novora.Ui.dll") && entries.Contains("runtimes/win-x64/native/WebView2Loader.dll"), "complete permitted desktop dependencies");
            if (type is "web" or "api")
                Check(manifest.Requires is [{ MinimumVersion: var min, MaximumVersion: var max }] && min == version && max == version, "safe single-component compatibility");
        }
        var expectedComponents = new[] { "web", "api", "web-api", "control-center", "launcher", "service-host", "updater", "node-runtime" };
        var components = index.RootElement.GetProperty("components").EnumerateArray().ToArray();
        Check(components.Select(x => x.GetProperty("component").GetString()).Order().SequenceEqual(expectedComponents.Order()), "all eight component discovery assets");
        foreach (var item in components)
        {
            var component = item.GetProperty("component").GetString()!;
            var release = UpdatePackage.VerifyComponentReleaseManifest(
                File.ReadAllBytes(Path.Combine(directory, item.GetProperty("manifest").GetString()!)),
                File.ReadAllBytes(Path.Combine(directory, item.GetProperty("signature").GetString()!)), trust);
            var artifactPath = Path.Combine(directory, item.GetProperty("artifact").GetString()!);
            Check(release.Component == component && release.Version == item.GetProperty("version").GetString(), component + " discovery contract");
            using var stream = File.OpenRead(artifactPath);
            Check(stream.Length == release.Artifact.Size && Convert.ToHexString(SHA256.HashData(stream)) == release.Artifact.Sha256 &&
                Path.GetFileName(new Uri(release.Artifact.Url).AbsolutePath) == Path.GetFileName(artifactPath), component + " discovery binds exact artifact");
            using var archive = ZipFile.OpenRead(artifactPath);
            if (component is "web" or "api" or "web-api")
            {
                var inner = UpdatePackage.VerifyManifest(Read(archive, "release-manifest.json"), Read(archive, "release-manifest.sig"), trust, minimumVersion);
                Check(inner.PayloadType == component && inner.Version == release.Version, component + " inner/outer business identity");
                continue;
            }
            if (component == "node-runtime")
            {
                var manifestBytes = Read(archive, "release-manifest.json");
                Check(rsa.VerifyData(manifestBytes, Read(archive, "release-manifest.sig"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), "Node inner signature");
                using var manifest = JsonDocument.Parse(manifestBytes);
                Check(manifest.RootElement.GetProperty("version").GetString() == release.Version, "Node uses runtime version");
                var nodePayload = Read(archive, "payload.zip");
                Check(Convert.ToHexString(SHA256.HashData(nodePayload)) == manifest.RootElement.GetProperty("sha256").GetString(), "Node payload integrity");
                using var zip = new ZipArchive(new MemoryStream(nodePayload));
                Check(zip.Entries.Select(x => x.FullName).SequenceEqual(new[] { "runtime/node.exe" }), "Node excludes PostgreSQL and machine data");
                continue;
            }
            var bytes = Read(archive, "manifest.json");
            Check(rsa.VerifyData(bytes, Read(archive, "manifest.sig"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), component + " payload signature");
            var payloadManifest = JsonSerializer.Deserialize<WindowsComponentPayloadManifest>(bytes, UpdatePackage.Json)!;
            Check(payloadManifest.Component == component && payloadManifest.Version == release.Version, component + " inner/outer Windows identity");
            Check(archive.Entries.Where(x => x.FullName.StartsWith("files/")).Select(x => x.FullName[6..]).Order().SequenceEqual(payloadManifest.Files.Select(x => x.Path).Order()), component + " exact payload inventory");
            foreach (var file in payloadManifest.Files)
            {
                var content = Read(archive, "files/" + file.Path);
                Check(content.LongLength == file.Size && Convert.ToHexString(SHA256.HashData(content)) == file.Sha256, component + " signed file integrity");
            }
            if (component is "control-center" or "launcher") Check(payloadManifest.Files.All(x => UpdatePackage.IsDesktopPayloadFile(x.Path, component == "launcher")) &&
                payloadManifest.Files.Any(x => x.Path == "runtimes/win-x64/native/WebView2Loader.dll"), component + " accepted desktop files and native dependencies");
            if (component == "control-center") Check(!payloadManifest.Files.Any(x => x.Path.StartsWith("tray/")), "control-center excludes tray");
            if (component == "launcher") Check(payloadManifest.Files.Any(x => x.Path == "tray/NovoraTray.exe"), "launcher includes tray");
            if (component == "updater") Check(payloadManifest.Files.Select(x => x.Path).Order().SequenceEqual(new[] { "NovoraUpdater.exe", "NovoraUpdateHelper.exe" }.Order()), "Updater excludes trust and transaction state");
        }
        Console.WriteLine("PASS: complete distribution accepted by update manifest consumers, signatures, offline containers, component discovery and payload inventories.");
    }

    private static byte[] Read(ZipArchive archive, string name)
    {
        using var input = (archive.GetEntry(name) ?? throw new Exception("Missing archive entry: " + name)).Open();
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL: distribution " + message);
    }
}
