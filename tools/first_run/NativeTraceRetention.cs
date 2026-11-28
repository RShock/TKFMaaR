using System.Text.RegularExpressions;

internal static class NativeTraceRetention
{
    private const long ArchiveBudget = 256L * 1024 * 1024;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);
    private static readonly Regex RotationName = new(
        @"\Amaafw\.bak\.[0-9]{4}\.[0-9]{2}\.[0-9]{2}-[0-9]{2}\.[0-9]{2}\.[0-9]{2}\.[0-9]+\.log\z",
        RegexOptions.CultureInvariant);

    internal static readonly object FileGate = new();
    private static Timer? timer;

    internal static void Start(string root)
    {
        string debug = Path.Combine(root, "debug");
        Trim(debug);
        timer ??= new Timer(_ => Trim(debug), null, Interval, Interval);
    }

    internal static bool IsRotation(string name) => RotationName.IsMatch(name);

    private static void Trim(string debug)
    {
        if (!Monitor.TryEnter(FileGate)) return;
        try
        {
            var directory = new DirectoryInfo(debug);
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0) return;
            var files = directory.EnumerateFiles("maafw.bak.*.log", new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint,
                RecurseSubdirectories = false
            }).Where(file => IsRotation(file.Name)).OrderByDescending(file => file.LastWriteTimeUtc);
            DateTime cutoff = DateTime.UtcNow - Lifetime;
            long remaining = ArchiveBudget;
            foreach (var file in files)
            {
                try
                {
                    long length = file.Length;
                    if (file.LastWriteTimeUtc < cutoff || length > remaining)
                    {
                        // Permit deletion while denying new reads/writes. An existing
                        // reader or writer keeps the file for a later pass on Windows.
                        using var probe = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Delete);
                        File.Delete(file.FullName);
                    }
                    else remaining -= length;
                }
                catch (IOException) { /* Rotated, in use, or unavailable. Retry on the next pass. */ }
                catch (UnauthorizedAccessException) { /* Leave inaccessible files alone. */ }
            }
        }
        catch (IOException) { /* Log retention must not block the application. */ }
        catch (UnauthorizedAccessException) { }
        finally { Monitor.Exit(FileGate); }
    }
}
