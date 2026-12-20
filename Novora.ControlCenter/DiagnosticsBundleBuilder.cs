using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Novora.ControlCenter;

internal static class DiagnosticsBundleBuilder
{
    private const int MaximumFileBytes = 5 * 1024 * 1024;
    private const int MaximumBundleBytes = 48 * 1024 * 1024;
    private const int MaximumFileCount = 48;
    private static readonly TimeSpan RecentWindow = TimeSpan.FromDays(14);
    private static readonly Regex SecretPattern = new(
        "(?i)(password|passwd|pwd|token|secret|api[_-]?key|client_secret|connection[_ -]?string)(\\s*[\\\"']?\\s*[:=]\\s*[\\\"']?)[^,;\\s\\\"']+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex DatabaseUriPattern = new("(?i)postgres(?:ql)?://[^\\s\\\"'<>]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BearerPattern = new("(?i)(authorization\\s*[:=]\\s*bearer\\s+)[^\\s,;\\\"']+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static Task CreateAsync(string outputPath, CancellationToken cancellationToken) =>
        Task.Run(() => Create(outputPath, cancellationToken), cancellationToken);

    private static void Create(string outputPath, CancellationToken cancellationToken)
    {
        var sources = CollectSources();
        var included = new List<string>();
        var skipped = new List<string>();
        var totalBytes = 0;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        using var archive = ZipFile.Open(outputPath, ZipArchiveMode.Create);
        AddJson(archive, "system.json", CreateSystemSnapshot());
        AddJson(archive, "processes.json", CreateProcessSnapshot());
        AddServiceSnapshot(archive, "services.txt");
        included.AddRange(new[] { "system.json", "processes.json", "services.txt", "windows-events/service-control-manager.xml", "windows-events/application-crashes.xml" });
        AddText(archive, "windows-events/service-control-manager.xml", ReadRelevantEvents("System", "Service Control Manager", "Novora", "NovoraPostgreSQL"));
        AddText(archive, "windows-events/application-crashes.xml", ReadRelevantEvents("Application", "Application Error", "NovoraLauncher.exe", "NovoraServiceHost.exe", "NovoraUpdater.exe"));

        foreach (var source in sources.OrderByDescending(x => File.GetLastWriteTimeUtc(x.Path)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (included.Count >= MaximumFileCount - 1 || totalBytes >= MaximumBundleBytes)
            {
                skipped.Add($"{source.Category}/{Path.GetFileName(source.Path)}: bundle limit reached");
                continue;
            }
            try
            {
                var text = ReadSanitizedTail(source.Path, out var truncated);
                if (truncated) text = $"[截取最近 {MaximumFileBytes / 1024 / 1024} MB；原文件较大，已保留尾部]\r\n{text}";
                var bytes = Encoding.UTF8.GetByteCount(text);
                var remaining = MaximumBundleBytes - totalBytes;
                if (bytes > remaining)
                {
                    text = TruncateUtf8(text, Math.Max(0, remaining - 96)) + "\r\n[诊断包总大小上限；后续内容已截断]\r\n";
                    bytes = Encoding.UTF8.GetByteCount(text);
                }
                if (bytes == 0) continue;
                var name = $"logs/{source.Category}/{SafeFileName(Path.GetFileName(source.Path))}";
                AddText(archive, name, text);
                included.Add(name);
                totalBytes += bytes;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
            {
                skipped.Add($"{source.Category}/{Path.GetFileName(source.Path)}: {error.GetType().Name}");
            }
        }

        AddJson(archive, "collection.json", new
        {
            createdAt = DateTimeOffset.Now,
            productVersion = GetProductVersion(),
            includedFiles = included,
            skippedFiles = skipped,
            limits = new { maximumFileBytes = MaximumFileBytes, maximumLogBytes = MaximumBundleBytes, maximumFileCount = MaximumFileCount },
            privacy = new[] { "No .env, database files, backups, or full user profile contents are collected.", "Common password, token, bearer, connection string, and PostgreSQL URI patterns are redacted from text logs.", "Application logs may contain request or business error content; inspect before sharing.", "Windows user names and local paths may appear in logs and process paths." },
        });
    }

    private static List<SourceFile> CollectSources()
    {
        var result = new List<SourceFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string category, string path)
        {
            if (File.Exists(path) && seen.Add(Path.GetFullPath(path))) result.Add(new(category, path));
        }
        void AddLogs(string category, string directory)
        {
            if (!Directory.Exists(directory)) return;
            foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
                if (Path.GetFileName(path).Contains(".log", StringComparison.OrdinalIgnoreCase)) Add(category, path);
        }
        void AddRecentMatches(string category, string directory, string pattern, DateTime cutoff, int maximum)
        {
            if (!Directory.Exists(directory)) return;
            foreach (var path in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly)
                         .Where(path => File.GetLastWriteTimeUtc(path) >= cutoff)
                         .OrderByDescending(File.GetLastWriteTimeUtc).Take(maximum)) Add(category, path);
        }

        AddLogs("programdata", Path.Combine(Runtime.Data, "logs"));
        AddLogs("control-center", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Novora", "logs"));
        foreach (var name in new[] { "windows-install-state.json", "windows-install-recovery.json", "maintenance-transaction.json", "windows-initialized.json" })
            Add("install-state", Path.Combine(Runtime.Data, "config", name));
        foreach (var name in new[] { "result.json", "progress.json", "components.json", "history.json" })
            Add("updater", Path.Combine(Runtime.Root, "updater", name));

        var stageRoot = Path.Combine(Runtime.Root, ".novora-staging");
        if (Directory.Exists(stageRoot))
        {
            foreach (var stage in Directory.EnumerateDirectories(stageRoot).OrderByDescending(Directory.GetLastWriteTimeUtc).Take(4))
            {
                var label = SafeFileName(Path.GetFileName(stage));
                foreach (var name in new[] { "build-info.json", "updater\\result.json", "updater\\progress.json" })
                    Add($"staging-{label}", Path.Combine(stage, name));
            }
        }

        var cutoff = DateTime.UtcNow - RecentWindow;
        AddRecentMatches("inno-desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Novora-inno-*.log", cutoff, 6);
        AddRecentMatches("inno-temp", Path.GetTempPath(), "*Setup Log*.txt", cutoff, 6);
        return result;
    }

    private static string ReadSanitizedTail(string path, out bool truncated)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        truncated = stream.Length > MaximumFileBytes;
        if (truncated) stream.Seek(stream.Length - MaximumFileBytes, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024, leaveOpen: false);
        var text = reader.ReadToEnd();
        if (truncated)
        {
            var lineBreak = text.IndexOfAny(new[] { '\r', '\n' });
            if (lineBreak >= 0) text = text[(lineBreak + 1)..];
        }
        return SanitizeText(text);
    }

    private static object CreateSystemSnapshot() => new
    {
        capturedAt = DateTimeOffset.Now,
        productVersion = GetProductVersion(),
        windows = Environment.OSVersion.VersionString,
        windowsBuild = Environment.OSVersion.Version.Build,
        architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(),
        processArchitecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
        timeZone = TimeZoneInfo.Local.Id,
        installRoot = Runtime.Root,
        dataRoot = Runtime.Data,
        controlCenterPath = Environment.ProcessPath,
        controlCenterFileVersion = Environment.ProcessPath is { } path && File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).ProductVersion : null,
    };

    private static object CreateProcessSnapshot()
    {
        var items = new List<object>();
        foreach (var name in new[] { "NovoraLauncher", "NovoraTray", "NovoraServiceHost", "NovoraUpdater", "node" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    string? path = null;
                    DateTimeOffset? started = null;
                    string? error = null;
                    try { path = process.MainModule?.FileName; } catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or System.Security.SecurityException) { error = exception.GetType().Name; }
                    try { started = process.StartTime; } catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or System.Security.SecurityException) { error ??= exception.GetType().Name; }
                    items.Add(new { name = process.ProcessName, processId = process.Id, path, startedAt = started, inspectionError = error });
                }
            }
        }
        return new { capturedAt = DateTimeOffset.Now, processes = items };
    }

    private static void AddServiceSnapshot(ZipArchive archive, string entryName)
    {
        var text = new StringBuilder();
        foreach (var service in new[] { "Novora", "NovoraPostgreSQL" })
        {
            try
            {
                using var process = new Process();
                process.StartInfo = new ProcessStartInfo("sc.exe", $"query {service}") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                process.Start();
                var output = process.StandardOutput.ReadToEnd();
                var error = process.StandardError.ReadToEnd();
                if (!process.WaitForExit(5000)) { process.Kill(entireProcessTree: true); text.AppendLine($"{service}: query timed out"); continue; }
                text.AppendLine($"[{service}] exit={process.ExitCode}");
                text.AppendLine(string.IsNullOrWhiteSpace(output) ? error.TrimEnd() : output.TrimEnd());
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                text.AppendLine($"[{service}] query failed: {error.GetType().Name}");
            }
        }
        AddText(archive, entryName, text.ToString());
    }

    private static string ReadRelevantEvents(string logName, string provider, params string[] terms)
    {
        try
        {
            var providerQuery = provider == "Service Control Manager"
                ? "Provider[@Name='Service Control Manager']"
                : "(Provider[@Name='Application Error'] or Provider[@Name='.NET Runtime'])";
            var query = $"*[System[{providerQuery} and TimeCreated[timediff(@SystemTime) <= 1209600000]]]";
            using var process = new Process();
            process.StartInfo = new ProcessStartInfo("wevtutil.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var argument in new[] { "qe", logName, "/q:" + query, "/rd:true", "/c:300", "/f:xml" })
                process.StartInfo.ArgumentList.Add(argument);
            process.Start();
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(8000))
            {
                process.Kill(entireProcessTree: true);
                return "Windows event query timed out after 8 seconds.";
            }
            var output = outputTask.GetAwaiter().GetResult();
            var error = errorTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0) return $"Windows event query unavailable ({process.ExitCode}): {SanitizeText(error)}";
            var selected = new StringBuilder();
            foreach (Match match in Regex.Matches(output, "(?s)<Event\\b.*?</Event>"))
            {
                if (terms.Any(term => match.Value.Contains(term, StringComparison.OrdinalIgnoreCase)))
                    selected.AppendLine(SanitizeText(match.Value));
            }
            if (selected.Length > 2 * 1024 * 1024) return TruncateUtf8(selected.ToString(), 2 * 1024 * 1024) + "\r\n[Windows event output truncated]";
            return selected.Length > 0 ? selected.ToString() : "No matching Novora events in the recent 14-day window.";
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        {
            return $"Windows event query unavailable: {error.GetType().Name}";
        }
    }

    private static string SanitizeText(string text)
    {
        var safe = DatabaseUriPattern.Replace(text, "[已脱敏的数据库连接串]");
        safe = BearerPattern.Replace(safe, "$1[已脱敏]");
        return SecretPattern.Replace(safe, "$1$2[已脱敏]");
    }
    private static void AddJson(ZipArchive archive, string name, object value) =>
        AddText(archive, name, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));

    private static void AddText(ZipArchive archive, string name, string value)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(value);
    }

    private static string GetProductVersion() =>
        FileVersionInfo.GetVersionInfo(Environment.ProcessPath ?? typeof(DiagnosticsBundleBuilder).Assembly.Location).ProductVersion ?? "unknown";

    private static string SafeFileName(string value)
    {
        foreach (var invalid in Path.GetInvalidFileNameChars()) value = value.Replace(invalid, '_');
        return value.Replace('/', '_').Replace('\\', '_');
    }

    private static string TruncateUtf8(string value, int maximumBytes)
    {
        if (maximumBytes <= 0) return "";
        var builder = new StringBuilder();
        var bytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > maximumBytes) break;
            builder.Append(rune.ToString());
            bytes += rune.Utf8SequenceLength;
        }
        return builder.ToString();
    }

    private sealed record SourceFile(string Category, string Path);
}