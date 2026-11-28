using System.Diagnostics;
using System.IO.Compression;
using System.Text;

internal static class ErrorLogExport
{
    private const long MiB = 1024 * 1024;
    private const long LogTailLimit = 4 * MiB;
    private const long FrontendBudget = 16 * MiB;
    private const long TraceBudget = 8 * MiB;
    private const long ScreenshotBudget = 32 * MiB;
    private const int ScreenshotLimit = 20;

    internal static string Create(string logsDirectory, string installRoot)
    {
        // Keep snapshots and automatic removal of rotations from racing each other.
        lock (NativeTraceRetention.FileGate)
        {
            return CreateArchive(logsDirectory, installRoot);
        }
    }

    private static string CreateArchive(string logsDirectory, string installRoot)
    {
        DateTime cutoff = DateTime.UtcNow.AddDays(-3);
        string debug = Path.Combine(installRoot, "debug");
        string output = Path.Combine(logsDirectory, "exports");
        string name = $"TKFMaaR-error-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.zip";
        string archivePath = Path.Combine(output, name);
        string pending = archivePath + ".tmp";
        var frontend = Collect(logsDirectory, "logs", IsLog, cutoff);
        var trace = Collect(debug, "debug", IsTrace, cutoff);
        var screenshots = Collect(Path.Combine(debug, "on_error"), "debug/on_error", IsImage, cutoff)
            .Concat(Collect(Path.Combine(installRoot, "on_error"), "on_error", IsImage, cutoff));

        Directory.CreateDirectory(output);
        try
        {
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
            {
                var notes = new StringBuilder("按文件修改时间选取最近 72 小时的诊断资料。\n"
                    + "前端日志最多 12 份、合计 16 MiB，原生追踪最多 8 份、合计 8 MiB。单份文本最多保留末尾 4 MiB。\n"
                    + "故障截图总限额 32 MiB，最多选取 20 张。各类资料优先选取最新文件。\n");
                int count = AddRecent(archive, frontend, FrontendBudget, LogTailLimit, 12, true, notes)
                    + AddRecent(archive, trace, TraceBudget, LogTailLimit, 8, true, notes)
                    + AddRecent(archive, screenshots, ScreenshotBudget, ScreenshotBudget, ScreenshotLimit, false, notes);
                if (count == 0) throw new InvalidOperationException("最近三天没有可导出的日志或故障截图。");
                using var manifest = new StreamWriter(archive.CreateEntry("导出说明.txt").Open(), Encoding.UTF8);
                manifest.Write(notes.ToString());
            }
            File.Move(pending, archivePath);
            return archivePath;
        }
        finally
        {
            if (File.Exists(pending)) File.Delete(pending);
        }
    }

    private sealed record Candidate(string Path, string Name, DateTime Updated);

    private static IEnumerable<Candidate> Collect(string directory, string prefix,
        Func<string, bool> matches, DateTime cutoff)
    {
        var root = new DirectoryInfo(directory);
        if (!root.Exists || (root.Attributes & FileAttributes.ReparsePoint) != 0) yield break;
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in root.EnumerateFiles("*", options))
        {
            if (!matches(file.Name) || file.LastWriteTimeUtc < cutoff) continue;
            yield return new Candidate(file.FullName, prefix + "/" + file.Name, file.LastWriteTimeUtc);
        }
    }

    private static bool IsLog(string name) => name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
        || name.Contains(".log.", StringComparison.OrdinalIgnoreCase);

    private static bool IsTrace(string name) => name.Equals("maafw.log", StringComparison.OrdinalIgnoreCase)
        || NativeTraceRetention.IsRotation(name);

    private static bool IsImage(string name) => Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp";

    private static int AddRecent(ZipArchive archive, IEnumerable<Candidate> entries, long remaining,
        long fileLimit, int countLimit, bool allowTail, StringBuilder notes)
    {
        int count = 0;
        foreach (var entry in entries.OrderByDescending(entry => entry.Updated))
        {
            if (remaining <= 0 || count >= countLimit) break;
            using var source = OpenSnapshot(entry.Path);
            if (source == null) continue;
            long length = source.Length;
            long budget = Math.Min(remaining, fileLimit);
            if (length == 0 || (!allowTail && length > budget)) continue;
            if (length > budget)
            {
                source.Position = length - budget;
                // Skip a partial UTF-8 line at the start of a truncated snapshot.
                int current;
                do { current = source.ReadByte(); }
                while (current != -1 && current != '\n' && source.Position < length);
                if (source.Position >= length || current == -1) continue;
                notes.AppendLine($"仅保留文件尾部：{entry.Name}");
            }
            long bytes = length - source.Position;
            using var target = archive.CreateEntry(entry.Name, CompressionLevel.Fastest).Open();
            CopySnapshot(source, target, bytes);
            remaining -= bytes;
            count++;
        }
        return count;
    }

    private static FileStream? OpenSnapshot(string path)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static void CopySnapshot(FileStream source, Stream target, long remaining)
    {
        var buffer = new byte[128 * 1024];
        while (remaining > 0)
        {
            int count = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (count == 0) throw new IOException("导出期间日志已被截断，请重新导出。");
            target.Write(buffer, 0, count);
            remaining -= count;
        }
    }

    internal static void Reveal(string archivePath)
    {
        var start = new ProcessStartInfo { UseShellExecute = false };
        if (OperatingSystem.IsWindows())
        {
            start.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            start.Arguments = "/select,\"" + archivePath + "\"";
        }
        else if (OperatingSystem.IsMacOS())
        {
            start.FileName = "open";
            start.ArgumentList.Add("-R");
            start.ArgumentList.Add(archivePath);
        }
        else
        {
            start.FileName = "xdg-open";
            start.ArgumentList.Add(Path.GetDirectoryName(archivePath)!);
        }
        using var process = Process.Start(start) ?? throw new IOException("无法打开日志文件夹。");
    }
}
