using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Novora.Update;

static class ClientLayoutFixtures
{
    public static async Task RunAsync()
    {
        var fixture = Directory.CreateTempSubdirectory("novora-client-layout-").FullName;
        try
        {
            var root = Path.Combine(fixture, "install with spaces");
            var previous = new ActiveVersion("2.8.5", "versions/2.8.5-111111111111", "111111111111", "versions/2.8.5-111111111111/desktop");
            var desktop = Path.GetFullPath(Path.Combine(root, previous.Directory, "desktop"));
            Directory.CreateDirectory(Path.Combine(desktop, "tray"));
            Directory.CreateDirectory(Path.Combine(desktop, "Web"));
            File.WriteAllText(Path.Combine(desktop, "NovoraLauncher.exe"), "previous launcher");
            File.WriteAllText(Path.Combine(desktop, "tray", "NovoraTray.exe"), "previous tray");
            File.WriteAllText(Path.Combine(desktop, "Web", "index.html"), "previous ui");
            File.WriteAllText(Path.Combine(desktop, "shared.dll"), "previous runtime");
            UpdatePackage.WriteAtomic(Path.Combine(root, "active-version.json"), previous);
            Check(ClientLayout.ResolveDirectory(root) == desktop, "full install resolves its immutable desktop directory");
            using var key = RSA.Create(2048);
            var trust = new UpdateTrust("PikaNova/Novora", key.ExportSubjectPublicKeyInfoPem(), "https://update.novorahub.top");
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var platform = new FakeWindowsComponentPlatform();
            var engine = new WindowsComponentUpdateEngine(root, platform);
            var artifact = Path.Combine(fixture, "client-component.zip");
            var content = Encoding.UTF8.GetBytes("new launcher");
            var manifest = new WindowsComponentPayloadManifest(1, "launcher", "2.8.6", "win-x64",
                [new("NovoraLauncher.exe", content.Length, Convert.ToHexString(SHA256.HashData(content)))]);
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, json);
            using (var zip = ZipFile.Open(artifact, ZipArchiveMode.Create))
            {
                void Entry(string name, byte[] bytes) { using var stream = zip.CreateEntry(name).Open(); stream.Write(bytes); }
                Entry("manifest.json", manifestBytes);
                Entry("manifest.sig", key.SignData(manifestBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                Entry("files/NovoraLauncher.exe", content);
            }
            var result = await engine.InstallAsync("launcher", root, artifact, trust, parentProcessId: 123);
            var selected = ClientLayout.ResolveDirectory(root);
            Check(result.Status == "Succeeded" && selected != desktop && File.ReadAllText(Path.Combine(selected, "NovoraLauncher.exe")) == "new launcher",
                "signed launcher component activates a new client directory");
            Check(File.ReadAllText(Path.Combine(desktop, "NovoraLauncher.exe")) == "previous launcher" &&
                File.ReadAllText(Path.Combine(selected, "tray", "NovoraTray.exe")) == "previous tray" && File.Exists(Path.Combine(selected, "shared.dll")),
                "partial client update preserves old directory and carries tray/runtime dependencies");
            Check(UpdateEngine.ReadActive(root).Directory == previous.Directory, "client component does not change the server pointer");
            var journal = JsonSerializer.Deserialize<WindowsComponentUpdateJournal>(File.ReadAllText(result.JournalPath!), json)!;
            File.WriteAllText(result.JournalPath!, JsonSerializer.Serialize(journal with { Phase = "deploying" }, json));
            await engine.RecoverPendingAsync();
            Check(UpdateEngine.ReadActive(root) == previous && Directory.Exists(selected), "interrupted client activation restores the exact prior pointer without deleting either version");
            result = await engine.InstallAsync("launcher", root, artifact, trust, parentProcessId: 123);
            var clientPointer = UpdateEngine.ReadActive(root).ClientDirectory!;
            await engine.RollbackCommittedAsync(result.JournalPath!);
            Check(UpdateEngine.ReadActive(root) == previous, "combined component failure can compensate a committed client switch");

            // Application-only payloads contain no desktop; their new app pointer must retain the selected client.
            result = await engine.InstallAsync("launcher", root, artifact, trust, parentProcessId: 123);
            clientPointer = UpdateEngine.ReadActive(root).ClientDirectory!;
            var source = Path.Combine(fixture, "server-update");
            Directory.CreateDirectory(source);
            var payload = Path.Combine(source, "payload.zip");
            using (var zip = ZipFile.Open(payload, ZipArchiveMode.Create))
            {
                void Entry(string name, string value) { using var writer = new StreamWriter(zip.CreateEntry(name).Open()); writer.Write(value); }
                Entry("package.json", "{\"version\":\"2.8.6\"}"); Entry("package-lock.json", "{}");
                Entry("dist/index.html", "new web"); Entry("server-build/server/serve.js", "new api"); Entry("node_modules/module/index.js", "dependency");
            }
            var bytes = File.ReadAllBytes(payload);
            var release = new ReleaseManifest(1, "2.8.6", "2.8.5", "1.0.0", "win-x64", 24, "backward-compatible", "fixture",
                "https://github.com/PikaNova/Novora/releases/download/v2.8.6/server.zip", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
            var releaseBytes = JsonSerializer.SerializeToUtf8Bytes(release, json);
            File.WriteAllBytes(Path.Combine(source, "release-manifest.json"), releaseBytes);
            File.WriteAllBytes(Path.Combine(source, "release-manifest.sig"), key.SignData(releaseBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            await new UpdateEngine(root, new HealthyPlatform()).InstallAsync(source, trust, CancellationToken.None);
            Check(UpdateEngine.ReadActive(root).Version == "2.8.6" && UpdateEngine.ReadActive(root).ClientDirectory == clientPointer &&
                ClientLayout.ResolveExecutable(root, "tray/NovoraTray.exe") == Path.GetFullPath(Path.Combine(root, clientPointer, "tray", "NovoraTray.exe")),
                "application-only update preserves selected launcher/tray instead of selecting an app directory with no clients");

            // Recovery of the traditional client package uses the durable original app+client pointer.
            var active = UpdateEngine.ReadActive(root);
            var attempt = Guid.NewGuid();
            var target = $"versions/client-2.8.7-{attempt:N}";
            UpdatePackage.WriteAtomic(Path.Combine(root, "updater", "client-state.json"), new UpdateState("switching", "2.8.7", active,
                "power loss", DateTimeOffset.Now, AttemptId: attempt.ToString("D"), ClientTargetDirectory: target));
            UpdatePackage.WriteAtomic(Path.Combine(root, "active-version.json"), active with { ClientDirectory = target });
            await new ClientUpdateEngine(root).RecoverAsync(null, CancellationToken.None);
            Check(UpdateEngine.ReadActive(root) == active && new ClientUpdateEngine(root).ReadState()?.Phase == "rolled-back",
                "client-package crash recovery restores the original app and desktop identity");
            // Exercise the signed traditional client package, including its UI acknowledgment gate.
            // Real managed PE files provide version resources without launching any installed application.
            var clientRoot = Path.Combine(fixture, "client package install");
            var oldDesktop = Path.Combine(clientRoot, "versions", "1.0.0", "desktop");
            Directory.CreateDirectory(Path.Combine(oldDesktop, "tray"));
            File.Copy(typeof(ClientLayoutFixtures).Assembly.Location, Path.Combine(oldDesktop, "NovoraLauncher.exe"));
            File.WriteAllText(Path.Combine(oldDesktop, "tray", "NovoraTray.exe"), "retained tray");
            var oldVersion = UpdatePackage.ReadClientVersion(Path.Combine(oldDesktop, "NovoraLauncher.exe"));
            var newExecutable = typeof(object).Assembly.Location;
            var newVersion = UpdatePackage.ReadClientVersion(newExecutable);
            var clientActive = new ActiveVersion(oldVersion, "versions/" + oldVersion, ClientDirectory: "versions/" + oldVersion + "/desktop");
            UpdatePackage.WriteAtomic(Path.Combine(clientRoot, "active-version.json"), clientActive);
            var clientSource = Path.Combine(fixture, "client-package");
            Directory.CreateDirectory(clientSource);
            using (var zip = ZipFile.Open(Path.Combine(clientSource, "payload.zip"), ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(newExecutable, "NovoraLauncher.exe");
                using var writer = new StreamWriter(zip.CreateEntry("tray/NovoraTray.exe").Open());
                writer.Write("updated tray");
            }
            var clientBytes = File.ReadAllBytes(Path.Combine(clientSource, "payload.zip"));
            var clientRelease = new ReleaseManifest(1, newVersion, oldVersion, "1.0.0", "win-x64", 0, "none", "fixture",
                "https://github.com/PikaNova/Novora/releases/download/v" + newVersion + "/client.zip", clientBytes.Length,
                Convert.ToHexString(SHA256.HashData(clientBytes)), PayloadType: UpdatePackage.ClientPayload);
            var clientManifest = JsonSerializer.SerializeToUtf8Bytes(clientRelease, json);
            File.WriteAllBytes(Path.Combine(clientSource, "release-manifest.json"), clientManifest);
            File.WriteAllBytes(Path.Combine(clientSource, "release-manifest.sig"), key.SignData(clientManifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            var ackRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Novora", "updates");
            Directory.CreateDirectory(ackRoot);
            async Task ApplyClient(bool validAcknowledgment)
            {
                var id = Guid.NewGuid();
                var ack = Path.Combine(ackRoot, $"client-ack-{id:N}.json");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var applying = new ClientUpdateEngine(clientRoot).ApplyAsync(clientSource, trust, null, null, null, id.ToString("D"), ack, timeout.Token);
                try
                {
                    while (!applying.IsCompleted && UpdateEngine.ReadActive(clientRoot) == clientActive)
                        await Task.Delay(20, timeout.Token);
                    if (!applying.IsCompleted)
                        UpdatePackage.WriteAtomic(ack, new { Version = newVersion, AttemptId = validAcknowledgment ? id.ToString("D") : Guid.NewGuid().ToString("D") });
                    await applying;
                }
                finally { if (File.Exists(ack)) File.Delete(ack); }
            }
            await ApplyClient(true);
            var updatedClient = ClientLayout.ResolveDirectory(clientRoot);
            Check(new ClientUpdateEngine(clientRoot).ReadState()?.Phase == "succeeded" && updatedClient != oldDesktop &&
                UpdatePackage.ReadClientVersion(Path.Combine(updatedClient, "NovoraLauncher.exe")) == newVersion &&
                File.ReadAllText(Path.Combine(updatedClient, "tray", "NovoraTray.exe")) == "updated tray" && Directory.Exists(oldDesktop),
                "traditional signed client package switches a complete directory and commits only after matching UI acknowledgment");
            UpdatePackage.WriteAtomic(Path.Combine(clientRoot, "active-version.json"), clientActive);
            try { await ApplyClient(false); throw new Exception("FAIL: mismatched client acknowledgment accepted"); }
            catch (InvalidDataException) { }
            Check(UpdateEngine.ReadActive(clientRoot) == clientActive && new ClientUpdateEngine(clientRoot).ReadState()?.Phase == "rolled-back",
                "traditional client package restores the previous pointer when UI acknowledgment belongs to another attempt");
            var legacy = Path.Combine(fixture, "legacy"); Directory.CreateDirectory(legacy);
            File.WriteAllText(Path.Combine(legacy, "NovoraLauncher.exe"), "legacy");
            Check(ClientLayout.ResolveExecutable(legacy, "NovoraLauncher.exe") == Path.Combine(legacy, "NovoraLauncher.exe"),
                "legacy flat callers do not acquire a new active-pointer or package.json prerequisite");
        }
        finally { Directory.Delete(fixture, true); }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception("FAIL: " + message); Console.WriteLine("PASS: " + message); }
    private sealed class HealthyPlatform : IUpdatePlatform
    {
        public Task PreflightAsync() => Task.CompletedTask;
        public Task BackupAsync() => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public Task MigrateAsync(string directory, ReleaseManifest manifest) => Task.CompletedTask;
        public Task StartAsync() => Task.CompletedTask;
        public Task<bool> HealthyAsync(string expectedVersion) => Task.FromResult(true);
    }
}
