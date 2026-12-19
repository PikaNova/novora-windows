using System.Text.Json;

namespace Novora.Update;

/// <summary>The active Node.js runtime directory, independent from application versions.</summary>
public sealed record RuntimeVersionState(string Version, string Directory)
{
    public static string PathFor(string root) => Path.Combine(root, "runtime", "active.json");

    public static RuntimeVersionState? Read(string root)
    {
        var path = PathFor(root);
        if (!File.Exists(path)) return null;
        var state = JsonSerializer.Deserialize<RuntimeVersionState>(File.ReadAllText(path), UpdatePackage.Json)
            ?? throw new InvalidDataException("Node.js 运行时版本指针为空。");
        ValidateForUpdate(state);
        return state;
    }

    public static string ResolveNodePath(string root)
    {
        var installRoot = Path.GetFullPath(root);
        var state = Read(installRoot);
        var relative = state is null ? Path.Combine("runtime", "node.exe") : Path.Combine("runtime", state.Directory, "node.exe");
        var path = Path.GetFullPath(Path.Combine(installRoot, relative));
        var prefix = installRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Node.js 运行时路径超出安装目录。");
        return path;
    }

    public void Write(string root)
    {
        ValidateForUpdate(this);
        UpdatePackage.WriteAtomic(PathFor(root), this);
    }

    internal static void ValidateForUpdate(RuntimeVersionState state)
    {
        var version = UpdatePackage.ParseVersion(state.Version);
        if (!string.Equals(version.ToString(3), state.Version, StringComparison.Ordinal) ||
            !string.Equals(state.Directory, $"versions/{state.Version}", StringComparison.Ordinal))
            throw new InvalidDataException("Node.js 运行时指针路径无效；仅允许 versions/<stable-version>。");
    }
}