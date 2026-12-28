using System.Diagnostics;
using System.Text.RegularExpressions;

internal static class AdbRefreshGuard
{
    // Deliberately exclude server, arbitrary shell, logcat, forwarding and untargeted disconnect.
    private static readonly Regex Command = new(
        """\A\s*(?:"[^"]+"|\S+)\s+(?<op>-s\s+"?[A-Za-z0-9._:-]+"?\s+shell\s+"?(?:settings get secure android_id|getprop (?:sys\.boot_completed|ro\.product\.model))"?|devices(?:\s+-l)?|(?:connect|disconnect)\s+"?(?:[0-9]{1,3}\.){3}[0-9]{1,3}:[0-9]{1,5}"?)\s*\z""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static long unresponsiveAt;
    internal static void MarkResponsive() => Interlocked.Exchange(ref unresponsiveAt, 0);
    internal static void MarkUnresponsive() => Interlocked.Exchange(ref unresponsiveAt, Stopwatch.GetTimestamp());

    internal static void Start(Action<string> log)
    {
        if (!OperatingSystem.IsWindows()) return;
        new Thread(() => Watch(log)) { IsBackground = true, Name = "TKFMaa.AdbRefreshGuard" }.Start();
    }

    private static void Watch(Action<string> log)
    {
        using var self = Process.GetCurrentProcess();
        var firstSeen = new Dictionary<(int, long), long>();
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            bool startup = Stopwatch.GetElapsedTime(started).TotalSeconds < 60;
            Thread.Sleep(startup ? 400 : 3000);
            try
            {
                var alive = new HashSet<(int, long)>();
                foreach (var client in Process.GetProcessesByName("adb"))
                using (client)
                {
                    try
                    {
                        if (client.StartTime < self.StartTime) continue;
                        var key = (client.Id, client.StartTime.ToFileTimeUtc());
                        alive.Add(key);
                        if (firstSeen.TryAdd(key, Stopwatch.GetTimestamp())) continue;
                        long start = firstSeen[key];
                        if (start == 0) continue;
                        double age = Stopwatch.GetElapsedTime(start).TotalSeconds;
                        long failed = Interlocked.Read(ref unresponsiveAt);
                        bool fast = failed != 0 && Stopwatch.GetElapsedTime(failed).TotalSeconds < 15;
                        if (age < (startup ? (fast ? 1.2 : 4) : 20)) continue;
                        firstSeen[key] = 0;
                        Inspect(self, client, log);
                    }
                    catch (InvalidOperationException) { /* Already exited. */ }
                    catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5) { /* Other user. */ }
                    catch (Exception ex) { log($"PID={client.Id} 未能处理：{ex.Message}"); }
                }
                foreach (var key in firstSeen.Keys.Where(k => !alive.Contains(k)).ToArray()) firstSeen.Remove(key);
            }
            catch (Exception ex) { log($"进程枚举失败：{ex.Message}"); Thread.Sleep(60000); }
        }
    }

    private static void Inspect(Process self, Process client, Action<string> log)
    {
        // Pin the process identity across the WMI lookup and termination.
        _ = client.Handle;
        if (!OperatingSystem.IsWindows() || client.HasExited) return;
        dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true)!)!;
        dynamic services = locator.ConnectServer(".", @"root\cimv2");
        dynamic row = services.Get($"Win32_Process.Handle=\"{client.Id}\"");
        var match = Command.Match((string?)row.Properties_.Item("CommandLine").Value ?? "");
        if (!match.Success || client.HasExited) return;
        int parentId = Convert.ToInt32(row.Properties_.Item("ParentProcessId").Value);
        if (parentId != self.Id)
        {
            using var shell = Process.GetProcessById(parentId);
            _ = shell.Handle;
            if (shell.StartTime < self.StartTime || shell.StartTime > client.StartTime ||
                !string.Equals(shell.MainModule?.FileName, Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    StringComparison.OrdinalIgnoreCase)) return;
            dynamic parent = services.Get($"Win32_Process.Handle=\"{parentId}\"");
            if (Convert.ToInt32(parent.Properties_.Item("ParentProcessId").Value) != self.Id || shell.HasExited) return;
        }
        string? path = client.MainModule?.FileName;
        if (path == null || !string.Equals(Path.GetFileName(path), "adb.exe", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(path, (string?)row.Properties_.Item("ExecutablePath").Value, StringComparison.OrdinalIgnoreCase)) return;
        if (client.HasExited) return;
        string detail = $"PID={client.Id} parent={parentId} path={path} op={match.Groups["op"].Value} " +
            $"elapsed={(DateTime.UtcNow - client.StartTime.ToUniversalTime()).TotalSeconds:F0}s";
        client.Kill(entireProcessTree: false);
        log($"ADB 刷新超时，{(client.WaitForExit(1500) ? "客户端已退出" : "客户端退出未确认")}；{detail}。共享服务未重启，请检查设备连接。");
    }
}
