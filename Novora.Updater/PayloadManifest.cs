using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Novora.Updater;

public sealed record PayloadManifestIdentity(string BuildId, string ManifestSha256);

public static class PayloadManifest
{
    internal const string SignatureName = "payload-hashes.sig";
    private const string Product = "PikaNova/Novora";

    public static void ValidateReleaseSignature(byte[] manifest, byte[] signature, string publicKeyPem)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(publicKeyPem);
        if (rsa.KeySize < 2048 || !rsa.VerifyData(manifest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new InvalidDataException("完整安装清单发行签名无效。");
    }

    public static PayloadManifestIdentity? Validate(string attemptRoot, IReadOnlyCollection<string> payloadFiles, string? targetVersion = null, bool allowDatabaseMigration = true, Action<string, int, int>? progress = null)
    {
        var root = Path.GetFullPath(attemptRoot).TrimEnd(Path.DirectorySeparatorChar);
        var manifestPath = Path.Combine(root, "payload-hashes.json");
        if (!File.Exists(manifestPath) || (File.GetAttributes(manifestPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("完整安装缺少有效的 payload 哈希清单。");
        var bytes = Novora.Update.UpdatePackage.ReadBounded(manifestPath, 16 * 1024 * 1024);
        var signaturePath = Path.Combine(root, SignatureName);
        var signed = File.Exists(signaturePath);
#if REQUIRE_FULL_INSTALL_SIGNATURE
        if (!signed) throw new InvalidDataException("发行安装包缺少签名。");
#endif
        if (signed)
        {
            if ((File.GetAttributes(signaturePath) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("完整安装签名路径无效。");
            using var key = typeof(PayloadManifest).Assembly.GetManifestResourceStream("Novora.FullInstallReleasePublicKey")
                ?? throw new InvalidDataException("完整安装缺少发行公钥。");
            using var reader = new StreamReader(key);
            ValidateReleaseSignature(bytes, Novora.Update.UpdatePackage.ReadBounded(signaturePath, 1024), reader.ReadToEnd());
        }
        using var document = JsonDocument.Parse(bytes);
        if (targetVersion is not null &&
            (document.RootElement.ValueKind != JsonValueKind.Object ||
             !document.RootElement.TryGetProperty("targetProduct", out var product) || product.ValueKind != JsonValueKind.String || product.GetString() != Product ||
             !document.RootElement.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String || version.GetString() != targetVersion ||
             !document.RootElement.TryGetProperty("buildId", out var buildId) || buildId.ValueKind != JsonValueKind.String ||
             !System.Text.RegularExpressions.Regex.IsMatch(buildId.GetString()!, "^[a-f0-9]{12}$")))
            throw new InvalidDataException("完整安装清单的产品、版本或 build ID 不匹配。");
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.Number || format.GetInt32() != 1 ||
            !document.RootElement.TryGetProperty("files", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("完整安装 payload 哈希清单格式无效。");

        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String ||
                !entry.TryGetProperty("sha256", out var hashValue) || hashValue.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("完整安装 payload 哈希条目无效。");
            var relative = Normalize(pathValue.GetString()!);
            var hash = hashValue.GetString()!;
            if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Any(x => x is "" or "." or "..") ||
                !System.Text.RegularExpressions.Regex.IsMatch(hash, "^[A-Fa-f0-9]{64}$") || !expected.Add(relative))
                throw new InvalidDataException("完整安装 payload 哈希条目包含无效路径、摘要或重复项。");
            var source = Path.GetFullPath(Path.Combine(root, relative));
            EnsureParentsAreNotReparsePoint(root, source);
            if (!source.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(source) || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("完整安装 payload 文件缺失或无效：" + relative);
            using var stream = File.OpenRead(source);
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("完整安装 payload SHA256 不匹配：" + relative);
            progress?.Invoke(relative, expected.Count, entries.GetArrayLength());
        }
        var listed = new HashSet<string>(payloadFiles.Select(Normalize), StringComparer.OrdinalIgnoreCase);
        if (!expected.SetEquals(listed) || !expected.Contains("payload-files.json"))
            throw new InvalidDataException("完整安装 payload 哈希清单与文件清单不一致。");
        ValidateDatabaseMigration(document.RootElement, expected, root, allowDatabaseMigration);

        var actual = EnumerateFilesWithoutReparsePoints(root).Select(path => Normalize(Path.GetRelativePath(root, path))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Transaction output survives revalidation and same-attempt continuation.
        // Only these exact paths are exempt from payload inventory; checkpoint/evidence
        // readers still validate their attempt and build bindings before using them.
        var allowedDynamic = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "payload-hashes.json", SignatureName,
            Normalize("updater\\progress.json"), Normalize("updater\\result.json"),
            Normalize("updater\\confirmation.json"), Normalize("updater\\package-verification.json"),
            Normalize("updater\\client-launch-request.json"), Normalize("updater\\client-launch-failed.json"),
            Normalize("updater\\client-launch-verified.json")
        };
        actual.ExceptWith(expected);
        actual.ExceptWith(allowedDynamic);
        if (actual.Count != 0) throw new InvalidDataException("完整安装 attempt 包含未清单声明的文件：" + actual.First());
        if (!expected.All(path => File.Exists(Path.Combine(root, path)))) throw new InvalidDataException("完整安装 payload 文件清单不完整。");
        return targetVersion is null ? null : new(
            document.RootElement.GetProperty("buildId").GetString()!,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    private static void ValidateDatabaseMigration(JsonElement manifest, HashSet<string> expected, string root, bool allowDatabaseMigration)
    {
        if (manifest.EnumerateObject().Count(p => p.NameEquals("databaseMigration")) != 1 ||
            !manifest.TryGetProperty("databaseMigration", out var migration) || migration.ValueKind != JsonValueKind.Object ||
            migration.EnumerateObject().Count() != 2 ||
            !migration.TryGetProperty("mode", out var mode) || mode.ValueKind != JsonValueKind.String ||
            !migration.TryGetProperty("scripts", out var scripts) || scripts.ValueKind != JsonValueKind.Array ||
            mode.GetString() is not ("none" or "compatible"))
            throw new InvalidDataException("完整安装必须声明无数据库迁移或受支持的兼容迁移；不支持不兼容迁移。");

        var count = scripts.GetArrayLength();
        if (mode.GetString() == "none" ? count != 0 : count is < 1 or > 16)
            throw new InvalidDataException("完整安装数据库迁移 SQL 数量与声明不匹配。");
        if (!allowDatabaseMigration && mode.GetString() != "none")
            throw new InvalidDataException("此安装包声明了已有数据库迁移；新装或未建立数据库的安装不支持该包。");

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? lastId = null;
        foreach (var script in scripts.EnumerateArray())
        {
            if (script.ValueKind != JsonValueKind.Object || script.EnumerateObject().Count() != 2 ||
                !script.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String ||
                !script.TryGetProperty("path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("数据库迁移 SQL 声明格式无效。");
            var id = idValue.GetString()!;
            var relative = Normalize($"database-migrations/{id}.sql");
            if (!Regex.IsMatch(id, @"\A[0-9]{4}_[a-z][a-z0-9_]{0,47}\z") ||
                pathValue.GetString() != $"database-migrations/{id}.sql" ||
                string.CompareOrdinal(lastId, id) >= 0 || !expected.Contains(relative) || !paths.Add(relative))
                throw new InvalidDataException("数据库迁移 SQL 路径、顺序或 payload 文件绑定无效：" + id);
            ValidateMigrationSql(Novora.Update.UpdatePackage.ReadBounded(Path.Combine(root, relative), 8192));
            lastId = id;
        }
        if (!paths.SetEquals(expected.Where(p => p.StartsWith("database-migrations" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("完整安装 payload 包含未声明的数据库迁移文件。");
    }

    private static void ValidateMigrationSql(byte[] bytes)
    {
        // Keep aligned with ConvertFrom-NovoraMigrationSql; no raw transaction
        // control, procedural SQL, psql metacommands, or writable expressions.
        const string pattern = @"\A[ \t\r\n]*ALTER[ \t\r\n]+TABLE[ \t\r\n]+public\.(?<table>[a-z_][a-z0-9_]{0,62})[ \t\r\n]+ADD[ \t\r\n]+COLUMN[ \t\r\n]+(?:IF[ \t\r\n]+NOT[ \t\r\n]+EXISTS[ \t\r\n]+)?[a-z_][a-z0-9_]{0,62}[ \t\r\n]+(?:smallint|integer|bigint|boolean|text|jsonb|uuid|bytea|date|timestamptz)[ \t\r\n]*\z";
        var sql = Regex.Replace(new UTF8Encoding(false, true).GetString(bytes), @"(?m)^[ \t]*--[^\r\n]*", "");
        var statements = sql.Split(';');
        if (statements.Length is < 2 or > 17 || Regex.IsMatch(statements[^1], @"[^ \t\r\n]"))
            throw new InvalidDataException("迁移文件必须包含 1 到 16 条以分号结束的兼容 SQL。");

        foreach (var statement in statements.AsSpan(0, statements.Length - 1))
        {
            var match = Regex.Match(statement, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (statement.Any(c => c > 127) || !match.Success ||
                string.Equals(match.Groups["table"].Value, "schema_migrations", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("完整包数据库 SQL 仅允许添加无默认值、可空的业务列。");
        }
    }

    private static IEnumerable<string> EnumerateFilesWithoutReparsePoints(string root)
    {
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.TryPop(out var directory))
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("完整安装 attempt 包含重解析点。");
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry); else yield return entry;
            }
    }

    private static void EnsureParentsAreNotReparsePoint(string root, string path)
    {
        var parent = Path.GetDirectoryName(path);
        var prefix = root + Path.DirectorySeparatorChar;
        while (parent is not null && parent.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("完整安装 payload 路径经过重解析点。");
            if (parent.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
            parent = Path.GetDirectoryName(parent);
        }
    }

    private static string Normalize(string path) => path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
}
