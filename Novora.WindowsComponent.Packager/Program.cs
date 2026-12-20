using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

const string Platform = "win-x64";
const string NodeRuntimeComponent = "node-runtime";
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

if (args.Length == 1 && args[0] is "--help" or "-h")
{
    PrintUsage();
    return 0;
}

try
{
    if (args.Length < 5)
        throw new ArgumentException("需要提供组件、版本、源目录、私钥和输出目录。");

    var component = args[0];
    var version = args[1];
    var source = Path.GetFullPath(args[2]);
    var keyPath = Path.GetFullPath(args[3]);
    var output = Path.GetFullPath(args[4]);
    ValidateVersion(version, "版本");
    if (!Directory.Exists(source)) throw new DirectoryNotFoundException("源目录不存在：" + source);
    if (!File.Exists(keyPath)) throw new FileNotFoundException("RSA 私钥文件不存在。", keyPath);

    var options = ParseOptions(args.Skip(5).ToArray());
    if (component == NodeRuntimeComponent)
        return PackageNodeRuntime(version, source, keyPath, output, options, json);
    if (options.Keys.Any(key => key != "--remove-files")) throw new ArgumentException("普通组件包仅接受 --remove-files。");
    if (!Regex.IsMatch(component, "^[a-z][a-z0-9-]*$", RegexOptions.CultureInvariant))
        throw new ArgumentException("组件名必须使用小写字母、数字和连字符。");

    var sourceFiles = EnumerateSafeFiles(source);
    if (sourceFiles.Count == 0) throw new InvalidDataException("源目录没有可打包文件。");
    EnsureOutputOutsideSource(source, output);
    Directory.CreateDirectory(output);
    var artifactPath = Path.Combine(output, $"{component}-{version}-{Platform}.zip");
    if (File.Exists(artifactPath)) throw new IOException("输出包已存在，请选择新版本或输出目录：" + artifactPath);

    using var rsa = RSA.Create();
    rsa.ImportFromPem(File.ReadAllText(keyPath));
    if (rsa.KeySize < 2048) throw new InvalidDataException("发布签名至少需要 RSA 2048 位。");

    var entries = sourceFiles.Select(file =>
    {
        var relative = NormalizeRelativePath(Path.GetRelativePath(source, file));
        var info = new FileInfo(file);
        return new ComponentFile(relative, info.Length, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
    }).ToArray();
    var removalList = options.GetValueOrDefault("--remove-files", "");
    var removalEntries = removalList.Split(",", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    var removedFiles = removalEntries.Select(NormalizeRelativePath).ToArray();
    if (removedFiles.Distinct(StringComparer.OrdinalIgnoreCase).Count() != removedFiles.Length ||
        removedFiles.Any(path => entries.Any(file => file.Path.Equals(path, StringComparison.OrdinalIgnoreCase))))
        throw new ArgumentException("删除清单包含重复路径或与新文件重叠。");
    var manifest = new ComponentManifest(1, component, version, Platform, entries, removedFiles);
    var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, json);
    var signature = rsa.SignData(manifestBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

    using (var archive = ZipFile.Open(artifactPath, ZipArchiveMode.Create))
    {
        AddBytes(archive, "manifest.json", manifestBytes);
        AddBytes(archive, "manifest.sig", signature);
        foreach (var file in sourceFiles)
        {
            var relative = NormalizeRelativePath(Path.GetRelativePath(source, file));
            archive.CreateEntryFromFile(file, "files/" + relative, CompressionLevel.Optimal);
        }
    }
    Console.WriteLine($"Created signed {component} package: {artifactPath}");
    Console.WriteLine($"Files: {entries.Length}; removed: {removedFiles.Length}; version: {version}; platform: {Platform}");
    return 0;
}
catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or CryptographicException or JsonException or OverflowException)
{
    Console.Error.WriteLine("Packaging failed: " + error.Message);
    Console.Error.WriteLine("Run with --help for usage.");
    return 2;
}

static int PackageNodeRuntime(string version, string source, string keyPath, string output,
    IReadOnlyDictionary<string, string> options, JsonSerializerOptions json)
{
    ValidateVersion(version, "版本");
    if (!options.TryGetValue("--package-url", out var packageUrl) ||
        !options.TryGetValue("--minimum-version", out var minimumVersion))
        throw new ArgumentException("node-runtime 必须指定 --package-url 和 --minimum-version。");
    ValidateVersion(minimumVersion, "最低可升级版本");
    var minimumUpdater = options.GetValueOrDefault("--minimum-updater", "1.1.0");
    ValidateVersion(minimumUpdater, "最低 Updater 版本");
    if (options.Keys.Any(key => key is not ("--package-url" or "--minimum-version" or "--minimum-updater")))
        throw new ArgumentException("node-runtime 包含未知选项。");
    if (!Uri.TryCreate(packageUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        throw new ArgumentException("--package-url 必须是 HTTPS URL，且应指向最终生成的 .nvu 文件。");

    var sourceFiles = EnumerateSafeFiles(source);
    if (!sourceFiles.Any(file => NormalizeRelativePath(Path.GetRelativePath(source, file)) == "runtime/node.exe"))
        throw new InvalidDataException("node-runtime 源目录必须包含 runtime/node.exe；其他相对路径会原样放入 payload.zip。");
    EnsureOutputOutsideSource(source, output);
    Directory.CreateDirectory(output);
    var artifactPath = Path.Combine(output, $"Novora-NodeRuntime-{version}-{Platform}.nvu");
    if (File.Exists(artifactPath)) throw new IOException("输出包已存在，请选择新版本或输出目录：" + artifactPath);
    var payloadPath = Path.Combine(output, $".node-runtime-{Guid.NewGuid():N}.payload.zip");

    try
    {
        using (var payload = ZipFile.Open(payloadPath, ZipArchiveMode.Create))
        {
            foreach (var file in sourceFiles)
                payload.CreateEntryFromFile(file,
                    NormalizeRelativePath(Path.GetRelativePath(source, file)), CompressionLevel.Optimal);
        }

        using var rsa = RSA.Create();
        rsa.ImportFromPem(File.ReadAllText(keyPath));
        if (rsa.KeySize < 2048) throw new InvalidDataException("发布签名至少需要 RSA 2048 位。");
        using var payloadStream = File.OpenRead(payloadPath);
        var size = payloadStream.Length;
        var digest = Convert.ToHexString(SHA256.HashData(payloadStream));
        var manifest = new NodeReleaseManifest(1, version, minimumVersion, minimumUpdater, Platform,
            24, "none", "Node.js runtime update", packageUrl, size, digest, PayloadType: NodeRuntimeComponent);
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, json);
        var signature = rsa.SignData(manifestBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        using var bundle = ZipFile.Open(artifactPath, ZipArchiveMode.Create);
        AddBytes(bundle, "release-manifest.json", manifestBytes);
        AddBytes(bundle, "release-manifest.sig", signature);
        bundle.CreateEntryFromFile(payloadPath, "payload.zip", CompressionLevel.NoCompression);
        Console.WriteLine($"Created signed node-runtime bundle: {artifactPath}");
        Console.WriteLine($"Files: {sourceFiles.Count}; version: {version}; platform: {Platform}");
        return 0;
    }
    finally
    {
        if (File.Exists(payloadPath)) File.Delete(payloadPath);
    }
}

static Dictionary<string, string> ParseOptions(string[] args)
{
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var index = 0; index < args.Length; index += 2)
    {
        if (index + 1 >= args.Length || !args[index].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException("选项必须按 --name value 成对提供。");
        if (!result.TryAdd(args[index], args[index + 1]))
            throw new ArgumentException("选项重复：" + args[index]);
    }
    return result;
}

static List<string> EnumerateSafeFiles(string source)
{
    var root = new DirectoryInfo(source);
    if ((root.Attributes & FileAttributes.ReparsePoint) != 0)
        throw new InvalidDataException("源目录不能是 reparse point。");

    var files = new List<string>();
    var pending = new Stack<string>();
    pending.Push(source);
    while (pending.TryPop(out var directory))
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("源目录包含 reparse point，拒绝打包：" + path);
            if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
            else files.Add(path);
        }
    }
    files.Sort(StringComparer.OrdinalIgnoreCase);
    return files;
}

static string NormalizeRelativePath(string relative)
{
    var normalized = relative.Replace('\\', '/');
    var parts = normalized.Split('/');
    if (normalized.Length == 0 || normalized.StartsWith("/", StringComparison.Ordinal) ||
        parts.Any(part => part.Length == 0 || part is "." or ".." || part.Contains(':') ||
            part.TrimEnd(' ', '.') != part))
        throw new InvalidDataException("源目录包含不安全的相对路径：" + relative);
    return normalized;
}

static void EnsureOutputOutsideSource(string source, string output)
{
    var sourcePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
    var outputPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
    if (outputPath.Equals(sourcePath, StringComparison.OrdinalIgnoreCase) ||
        outputPath.StartsWith(sourcePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        throw new ArgumentException("输出目录不能位于源目录内部。");
}

static void ValidateVersion(string value, string label)
{
    if (!Regex.IsMatch(value, "^\\d+\\.\\d+\\.\\d+$", RegexOptions.CultureInvariant))
        throw new ArgumentException($"{label}必须使用 major.minor.patch 格式。");
}

static void AddBytes(ZipArchive archive, string path, byte[] bytes)
{
    var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
    using var stream = entry.Open();
    stream.Write(bytes);
}

static void PrintUsage()
{
    Console.WriteLine("Novora.WindowsComponent.Packager");
    Console.WriteLine("普通组件：<component> <version> <source-dir> <private-key.pem> <output-dir> [--remove-files path1,path2]");
    Console.WriteLine("Node runtime：node-runtime <version> <source-dir> <private-key.pem> <output-dir> --package-url <final-https-url> --minimum-version <current-version> [--minimum-updater <version>]");
    Console.WriteLine("普通组件 ZIP 包含 manifest.json、manifest.sig 和 files/<source-relative-path>。");
    Console.WriteLine("Node runtime 生成 .nvu，包含 release-manifest.json、release-manifest.sig 和 payload.zip；源目录须含 runtime/node.exe。");
}

sealed record ComponentFile(string Path, long Size, string Sha256);
sealed record ComponentManifest(int Format, string Component, string Version, string Platform, ComponentFile[] Files, string[]? RemovedFiles = null);
sealed record NodeReleaseManifest(int Format, string Version, string MinimumVersion, string MinimumUpdater,
    string Platform, int NodeMajor, string DatabaseMode, string Notes, string PackageUrl, long Size, string Sha256,
    string[]? Migrations = null, object? Setup = null, string PayloadType = "node-runtime", object[]? Requires = null);
