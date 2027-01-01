using System.Text.RegularExpressions;

namespace Novora.Update;

/// <summary>Desktop clients have immutable directories; application-only updates retain their selected directory.</summary>
public static class ClientLayout
{
    public static string ResolveRelativeDirectory(string root)
    {
        if (!File.Exists(Path.Combine(root, "active-version.json"))) return ".";
        var active = UpdateEngine.ReadActive(root);
        if (active.ClientDirectory is not null) { ValidateDirectory(active.ClientDirectory); return active.ClientDirectory; }
        var desktop = active.Directory + "/desktop";
        // Packages predating desktop versioning keep their original flat-install contract.
        return active.Directory != "." && Directory.Exists(Path.Combine(root, desktop)) ? desktop : ".";
    }

    public static string ResolveDirectory(string root)
    {
        var directory = Path.GetFullPath(Path.Combine(root, ResolveRelativeDirectory(root)));
        EnsureNoLinks(root, directory);
        return directory;
    }

    private static void EnsureNoLinks(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        for (var current = Path.GetFullPath(path); ; current = Path.GetDirectoryName(current)!)
        {
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("客户端路径包含链接。");
            if (current.Equals(fullRoot, StringComparison.OrdinalIgnoreCase)) break;
            if (!current.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("客户端路径越界。");
        }
    }
    public static bool IsVersioned(string root) => ResolveRelativeDirectory(root) != ".";
    public static string StableLauncher(string root) => File.Exists(Path.Combine(root, "NovoraLauncher.exe"))
        ? Path.Combine(root, "NovoraLauncher.exe") : ResolveExecutable(root, "NovoraLauncher.exe");

    public static string ResolveExecutable(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Replace('\\', '/').Split('/').Any(part => part is "" or "." or ".." || part.Contains(':')))
            throw new InvalidDataException("客户端程序路径无效。");
        var path = Path.GetFullPath(Path.Combine(ResolveDirectory(root), relative.Replace('\\', Path.DirectorySeparatorChar)));
        EnsureNoLinks(root, path);
        if (!File.Exists(path)) throw new FileNotFoundException("活动版本缺少客户端程序。", path);
        return path;
    }

    internal static void ValidateDirectory(string directory)
    {
        if (directory != "." && !Regex.IsMatch(directory, @"^versions/[A-Za-z0-9][A-Za-z0-9._-]*(/desktop)?$", RegexOptions.CultureInvariant))
            throw new InvalidDataException("客户端版本目录无效。");
    }

    internal static string Prepare(string root, string version, string id, string overlay, IEnumerable<string> removed, CancellationToken token)
    {
        UpdatePackage.ParseVersion(version);
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("客户端事务 ID 无效。");
        var relative = $"versions/client-{version}-{id}";
        var destination = Path.Combine(root, relative);
        EnsureNoLinks(root, destination);
        if (Directory.Exists(destination)) throw new IOException("客户端目标版本目录已存在。");
        CopyTree(ResolveDirectory(root), destination, token);
        CopyTree(overlay, destination, token);
        foreach (var name in removed)
        {
            var file = Path.GetFullPath(Path.Combine(destination, name));
            if (!file.StartsWith(Path.GetFullPath(destination) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("客户端删除清单越界。");
            if (File.Exists(file)) File.Delete(file);
        }
        if (!File.Exists(Path.Combine(destination, "NovoraLauncher.exe")) || !File.Exists(Path.Combine(destination, "tray", "NovoraTray.exe")))
            throw new InvalidDataException("客户端版本缺少控制中心或托盘。");
        return relative;
    }

    private static void CopyTree(string source, string target, CancellationToken token)
    {
        // Reject links before traversing either a published client or an extracted payload.
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("客户端目录包含链接。");
        Directory.CreateDirectory(target);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("客户端文件包含链接。");
            var destination = Path.Combine(target, entry.Name);
            if (entry is DirectoryInfo) CopyTree(entry.FullName, destination, token);
            else File.Copy(entry.FullName, destination, true);
        }
    }

    internal static void Activate(string root, ActiveVersion previous, string directory)
    {
        ValidateDirectory(directory);
        if (UpdateEngine.ReadActive(root) != previous) throw new InvalidOperationException("活动版本已变化，未切换客户端。");
        UpdatePackage.WriteAtomic(Path.Combine(root, "active-version.json"), previous with { ClientDirectory = directory });
    }

    internal static void Restore(string root, ActiveVersion previous, string directory)
    {
        var active = UpdateEngine.ReadActive(root);
        if (active == previous) return;
        if (active != previous with { ClientDirectory = directory }) throw new InvalidOperationException("活动版本已变化，不能覆盖其他事务的指针。");
        UpdatePackage.WriteAtomic(Path.Combine(root, "active-version.json"), previous);
    }
}
