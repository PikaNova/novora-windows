using System.Text.Json;
using Novora.MaintenanceCore;

namespace Novora.Updater;

// Shared with the stable shim. The protected request is the immutable authority for retries.
internal sealed record UninstallRequest(Guid AttemptId, DateTimeOffset CreatedAt, string InstallRoot, string DataRoot,
    string DesktopPath, string StartupPath, bool PurgeData, bool Silent, string[] ProgramFiles)
{
    internal const string FileName = "uninstall-request.json";
    internal static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    internal static string BootstrapRoot => UninstallFixture.Root is { } fixture
        ? Path.Combine(fixture, "attempts")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NovoraUninstaller");

    internal static UninstallRequest Parse(string[] args)
    {
        if (args.Length < 3 || args[0] != "--offline-uninstall" || (args.Length - 1) % 2 != 0)
            throw new ArgumentException("必须使用 --offline-uninstall 和成对卸载参数。");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i += 2)
            if (!values.TryAdd(args[i], args[i + 1]) || string.IsNullOrWhiteSpace(args[i + 1])) throw new ArgumentException("卸载参数重复或为空。");
        if (values.Keys.Any(x => x is not ("--install-root" or "--data-root" or "--desktop-path" or "--startup-path" or "--purge-data" or "--silent")))
            throw new ArgumentException("卸载参数无效。");
        string Required(string name) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(values.TryGetValue(name, out var value) ? value : throw new ArgumentException("缺少参数：" + name)));
        bool Flag(string name) => values.TryGetValue(name, out var value) ? value == "true" ? true : throw new ArgumentException("无效的布尔参数：" + name) : false;
        var request = new UninstallRequest(Guid.NewGuid(), DateTimeOffset.UtcNow, Required("--install-root"), Required("--data-root"),
            Required("--desktop-path"), Required("--startup-path"), Flag("--purge-data"), Flag("--silent"), []);
        request.ValidateRoots();
        return request;
    }

    internal static bool Same(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
    internal static bool Within(string path, string root) => Same(path, root) || Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private void ValidateRoots()
    {
        if (Same(InstallRoot, Path.GetPathRoot(InstallRoot)!) || Same(DataRoot, Path.GetPathRoot(DataRoot)!) ||
            Within(InstallRoot, DataRoot) || Within(DataRoot, InstallRoot) || Within(BootstrapRoot, InstallRoot) || Within(BootstrapRoot, DataRoot) ||
            Within(InstallRoot, BootstrapRoot) || Within(DataRoot, BootstrapRoot))
            throw new InvalidDataException("安装、数据及外部卸载事务目录必须分离，且不能为磁盘根目录。");
        UninstallFixture.ValidatePath(InstallRoot);
        UninstallFixture.ValidatePath(DataRoot);
        UninstallFixture.ValidatePath(DesktopPath);
        UninstallFixture.ValidatePath(StartupPath);
    }

    internal static void ValidateDirectory(string path, bool protect = false)
    {
        if (UninstallFixture.Root is not null) { UninstallFixture.ValidatePath(path); EnsureNoLinks(path); return; }
        MaintenancePathSecurity.ValidateDirectoryTree(path, protect);
    }
    internal static void ProtectDirectory(string path)
    {
        if (UninstallFixture.Root is not null) { UninstallFixture.ValidatePath(path); Directory.CreateDirectory(path); EnsureNoLinks(path); return; }
        MaintenancePathSecurity.ProtectNewDirectory(path);
    }
    internal static void EnsureNoLinks(string path)
    {
        for (var item = Path.GetFullPath(path); item is not null; item = Path.GetDirectoryName(item))
            if ((File.Exists(item) || Directory.Exists(item)) && File.GetAttributes(item).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("卸载路径包含重解析点：" + item);
    }
    internal static string ResolveFile(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.Replace('\\', '/').Split('/').Any(x => x is "" or "." or ".."))
            throw new InvalidDataException("卸载受管文件清单包含无效路径。");
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!Within(path, root) || Same(path, root)) throw new InvalidDataException("卸载受管文件超出安装目录。");
        EnsureNoLinks(path);
        return path;
    }
    internal static void ValidateInstallationIdentity(string root)
    {
        var path = Path.Combine(root, "payload-hashes.json");
        EnsureNoLinks(path);
        if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024)
            throw new InvalidDataException("缺少有效的 Novora 安装身份清单。");
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        var identity = json.RootElement;
        if (identity.GetProperty("format").GetInt32() != 1 || identity.GetProperty("targetProduct").GetString() != "PikaNova/Novora" ||
            !System.Text.RegularExpressions.Regex.IsMatch(identity.GetProperty("version").GetString() ?? "", @"^\d+\.\d+\.\d+$") ||
            !System.Text.RegularExpressions.Regex.IsMatch(identity.GetProperty("buildId").GetString() ?? "", @"^[a-f0-9]{12}$"))
            throw new InvalidDataException("目标目录不是受支持的 Novora 安装。");
        foreach (var relative in new[] { "NovoraUninstall.exe", "NovoraRecovery.exe", "updater/NovoraUpdater.exe", "uninstall.ps1", "operation-progress.ps1" })
            if (!File.Exists(ResolveFile(root, relative))) throw new FileNotFoundException("Novora 安装缺少稳定卸载所需入口：" + relative);
    }
    internal UninstallRequest Snapshot()
    {
        ValidateDirectory(InstallRoot);
        ValidateInstallationIdentity(InstallRoot);
        if (Directory.Exists(DataRoot)) ValidateDirectory(DataRoot);
        var manifest = Path.Combine(InstallRoot, "payload-files.json");
        if (!File.Exists(manifest)) throw new FileNotFoundException("缺少受管程序文件清单，未执行卸载。", manifest);
        EnsureNoLinks(manifest);
        var names = JsonSerializer.Deserialize<string[]>(File.ReadAllText(manifest)) ?? throw new InvalidDataException("受管清单为空。");
        var files = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        // These subtrees are owned by versioned application/runtime deployment, including online updates.
        foreach (var owned in new[] { "versions", "runtime", "postgres", "node_modules", "dist", "server-build", "updater", "controlcenter" })
            Collect(Path.Combine(InstallRoot, owned));
        foreach (var name in new[] { "NovoraUninstall.exe", "NovoraRecovery.exe", "payload-files.json", "payload-hashes.json", "payload-hashes.sig", "active-version.json" })
            if (File.Exists(Path.Combine(InstallRoot, name))) files.Add(name);
        foreach (var legacy in Directory.EnumerateFiles(InstallRoot, "unins*", SearchOption.TopDirectoryOnly))
            if (System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(legacy), @"^unins\d+\.(exe|dat|msg)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) files.Add(Path.GetFileName(legacy));
        foreach (var name in files) ResolveFile(InstallRoot, name);
        return this with { ProgramFiles = files.Order(StringComparer.OrdinalIgnoreCase).ToArray() };
        void Collect(string directory)
        {
            EnsureNoLinks(directory);
            if (!Directory.Exists(directory)) return;
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                EnsureNoLinks(entry);
                if (Directory.Exists(entry)) Collect(entry);
                else files.Add(Path.GetRelativePath(InstallRoot, entry));
            }
        }
    }
    internal void Write(string attempt)
    {
        using var stream = new FileStream(Path.Combine(attempt, FileName), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, this, JsonOptions);
        stream.Flush(true);
    }
    internal static UninstallRequest Read(string attempt)
    {
        attempt = Path.GetFullPath(attempt);
        if (!Same(Path.GetDirectoryName(attempt)!, BootstrapRoot) || !Path.GetFileName(attempt).StartsWith("attempt-", StringComparison.Ordinal))
            throw new InvalidDataException("卸载 attempt 不是受支持的外部事务路径。");
        ValidateDirectory(attempt, true);
        var file = Path.Combine(attempt, FileName);
        EnsureNoLinks(file);
        if (UninstallFixture.Root is null) MaintenancePathSecurity.ValidateFile(file);
        var request = JsonSerializer.Deserialize<UninstallRequest>(File.ReadAllText(file), JsonOptions) ?? throw new InvalidDataException("卸载请求无效。");
        if (Path.GetFileName(attempt) != "attempt-" + request.AttemptId.ToString("N")) throw new InvalidDataException("卸载 attempt 身份不匹配。");
        request.ValidateRoots();
        foreach (var name in request.ProgramFiles) ResolveFile(request.InstallRoot, name);
        return request;
    }
    internal void WritePendingLocator(string attempt)
    {
        var path = Path.Combine(BootstrapRoot, "pending-uninstall.json");
        EnsureNoLinks(path);
        if (File.Exists(path) && UninstallFixture.Root is null) MaintenancePathSecurity.ValidateFile(path);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new { format = 1, attemptId = AttemptId.ToString("D"), attemptRoot = attempt,
                    journalPath = Path.Combine(attempt, "maintenance-transaction.json"), installRoot = InstallRoot, dataRoot = DataRoot }, JsonOptions);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    internal static bool IsPublished(string attempt)
    {
        var path = Path.Combine(BootstrapRoot, "pending-uninstall.json");
        EnsureNoLinks(path);
        if (!File.Exists(path)) return false;
        if (UninstallFixture.Root is null) MaintenancePathSecurity.ValidateFile(path);
        var locator = JsonSerializer.Deserialize<PendingUninstallLocator>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("卸载待办定位记录无效。");
        PendingUninstallGuard.ValidateLocator(locator, BootstrapRoot);
        if (!Same(locator.AttemptRoot, attempt)) return false;
        var request = Read(attempt);
        return locator.AttemptId == request.AttemptId.ToString("D") &&
            Same(locator.InstallRoot, request.InstallRoot) && Same(locator.DataRoot, request.DataRoot);
    }
    internal static void RequirePublishedRequest(string attempt)
    {
        if (!File.Exists(Path.Combine(attempt, "maintenance-transaction.json")) && !IsPublished(attempt))
            throw new InvalidOperationException("卸载准备未发布，不能重用旧快照；请从当前安装的卸载入口重新准备。");
    }
    internal static string? FindPending(string installRoot, string? except = null)
    {
        if (!Directory.Exists(BootstrapRoot)) return null;
        ValidateDirectory(BootstrapRoot, true);
        foreach (var attempt in Directory.EnumerateDirectories(BootstrapRoot, "attempt-*").Order(StringComparer.Ordinal))
        {
            if (except is not null && Same(attempt, except) || !File.Exists(Path.Combine(attempt, FileName))) continue;
            var journalPath = Path.Combine(attempt, "maintenance-transaction.json");
            // Before locator publication a crash can leave even a partial request, with no authority.
            if (!File.Exists(journalPath) && !IsPublished(attempt)) continue;
            var request = Read(attempt);
            if (!Same(request.InstallRoot, installRoot)) continue;
            var journal = new MaintenanceCoordinator(journalPath).ReadJournal();
            if (journal is null || MaintenanceCoordinator.NeedsRecovery(journal)) return attempt;
        }
        return null;
    }
}

// Only the dedicated smoke build defines this symbol. Release binaries have no fixture bypass.
internal static class UninstallFixture
{
    internal static string? Root
    {
        get
        {
#if NOVORA_UNINSTALL_FIXTURE
            var root = Environment.GetEnvironmentVariable("NOVORA_UNINSTALL_FIXTURE_ROOT");
            if (string.IsNullOrEmpty(root) || !File.Exists(Path.Combine(root, "fixture.marker"))) throw new InvalidOperationException("卸载 fixture 缺少隔离标记。");
            return Path.GetFullPath(root);
#else
            return null;
#endif
        }
    }
    internal static void ValidatePath(string path)
    {
        if (Root is { } root && !UninstallRequest.Within(path, root)) throw new InvalidDataException("fixture 路径越出隔离目录。");
    }
}
