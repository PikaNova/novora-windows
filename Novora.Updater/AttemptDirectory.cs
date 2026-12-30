namespace Novora.Updater;

internal static class AttemptDirectory
{
    public static string Validate(string dataRoot, string attemptRoot)
    {
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
        var updates = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(data, "Updates")));
        var attempt = Path.TrimEndingDirectorySeparator(Path.GetFullPath(attemptRoot));
        if (!string.Equals(Path.GetDirectoryName(attempt), updates, StringComparison.OrdinalIgnoreCase) ||
            !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(attempt), @"^attempt-[A-Za-z0-9][A-Za-z0-9._-]*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new InvalidDataException("安装 attempt 目录必须是数据目录 Updates 下的直接子目录。");
        foreach (var path in new[] { data, updates, attempt })
        {
            if (!Directory.Exists(path)) throw new InvalidDataException("安装 attempt 目录不存在。");
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("安装 attempt 路径不能是重解析点。");
        }
        return attempt;
    }
}
