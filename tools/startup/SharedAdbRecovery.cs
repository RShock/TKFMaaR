using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;

[SupportedOSPlatform("windows")]
internal static class SharedAdbRecovery
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static long lastRestart;

    private static bool CustomServer() => new[] { "ADB_SERVER_SOCKET", "ANDROID_ADB_SERVER_PORT", "ANDROID_ADB_SERVER_ADDRESS" }
        .Any(key => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)));

    // Never wait for the UI thread to decide whether the initial device refresh is stuck.
    // Only a read-only probe runs here. Restart authorization stays with the live instance.
    private static async Task ProbeStartup(Action<string> log)
    {
        try
        {
            if (CustomServer()) return;
            if (await Devices() != null) return;
            await Task.Delay(500);
            if (await Devices() != null) return;
            AdbRefreshGuard.MarkUnresponsive();
            log("启动预检：两次设备列表请求均无响应，首次刷新使用快速超时。");
        }
        catch (Exception ex) { log("启动预检跳过：" + ex.Message); }
    }

    internal static void Register(Action<string> log)
    {
        _ = Task.Run(() => ProbeStartup(log));
        AppDomain.CurrentDomain.SetData("TKFMaa.SharedAdb",
            new Func<string, string, string, Func<bool>, Task<string>>((mode, path, serial, allowed) =>
                Task.Run(async () =>
                {
                    if (!Gate.Wait(0)) return mode == "auto" ? "" : "已有 ADB 操作进行中，请稍后再试。";
                    try
                    {
                        string result = await Run(mode, path, serial, allowed);
                        if (result.Length != 0) log($"{mode}: {result}");
                        return result;
                    }
                    catch (Exception ex)
                    {
                        string message = "ADB 操作未完成：" + ex.GetBaseException().Message;
                        log(message);
                        return message;
                    }
                    finally { Gate.Release(); }
                })));
    }

    // Read the server directly. Running `adb devices` could start or replace a server.
    private static async Task<string> Request(string name)
    {
        using var timeout = new CancellationTokenSource(2500);
        var token = timeout.Token;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, 5037, token);
        using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"{name.Length:x4}{name}"), token);
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        if (Encoding.ASCII.GetString(header) != "OKAY") throw new IOException("5037 未接受 ADB 请求。");
        if (name == "host:kill") return "";
        await stream.ReadExactlyAsync(header, token);
        var data = new byte[Convert.ToInt32(Encoding.ASCII.GetString(header), 16)];
        await stream.ReadExactlyAsync(data, token);
        return Encoding.UTF8.GetString(data);
    }

    private static async Task<string?> Devices()
    {
        try
        {
            string list = await Request("host:devices");
            AdbRefreshGuard.MarkResponsive();
            return list;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { return null; }
    }

    private static string Describe(string? list, string serial)
    {
        if (list == null) return "共享 ADB 服务未启动或设备列表无响应。";
        string? state = list.Split('\n').FirstOrDefault(line => line.StartsWith(serial + "\t", StringComparison.Ordinal))?.Split('\t')[1].Trim();
        return state switch
        {
            "device" => $"ADB 正常，{serial} 已在线。",
            "offline" => "ADB 正常，目标设备离线。请检查模拟器。",
            "unauthorized" => "ADB 正常，目标设备尚未授权。",
            null => "ADB 正常，未发现当前设备。请检查模拟器是否已启动及地址是否正确。",
            _ => "ADB 正常，设备状态：" + state
        };
    }

    private static async Task<string> Run(string mode, string path, string serial, Func<bool> allowed)
    {
        if (CustomServer())
            return "检测到自定义 ADB 服务地址，已跳过共享服务操作。";
        string? list = await Devices();
        if (mode == "check") return Describe(list, serial);
        if (mode is not ("auto" or "restart")) throw new ArgumentException("未知操作");
        if (mode == "auto")
        {
            if (list != null) return "";
            await Task.Delay(1500);
            if (await Devices() != null) return "";
        }
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            !string.Equals(Path.GetFileName(path), "adb.exe", StringComparison.OrdinalIgnoreCase))
            return "请先选择有效的 adb.exe，未重启服务。";
        if (lastRestart != 0 && Stopwatch.GetElapsedTime(lastRestart).TotalMinutes < 5)
            return mode == "auto" ? "" : "共享 ADB 重启冷却中，请在上次操作 5 分钟后再试。";

        int owner = Listener();
        if (owner != 0)
        {
            using var server = Process.GetProcessById(owner);
            _ = server.Handle;
            if (!IsServer(server) || Listener() != owner || server.HasExited)
                return "无法确认 5037 监听进程为本地 ADB 服务，已停止。";
            if (!allowed()) return "已取消重启：设备选择、授权或任务状态已变化。";
            lastRestart = Stopwatch.GetTimestamp();
            try { await Request("host:kill"); }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            if (!server.WaitForExit(2000))
            {
                if (Listener() != owner || !IsServer(server) || server.HasExited)
                    return "服务进程已变化，未强制结束。";
                server.Kill(false);
                if (!server.WaitForExit(2000)) return "旧 ADB 服务仍未退出。";
            }
        }
        else
        {
            if (!allowed()) return "已取消启动：设备选择、授权或任务状态已变化。";
            lastRestart = Stopwatch.GetTimestamp();
        }
        if (Listener() != 0) return "5037 已被重新占用，未覆盖新服务。请重新检测。";
        await Execute(path, "start-server");
        var current = await Devices();
        if (current == null) return "启动后设备列表仍无响应，请检查 ADB。";
        if (IPEndPoint.TryParse(serial, out var endpoint) && endpoint.AddressFamily == AddressFamily.InterNetwork &&
            endpoint.Port > 0 && endpoint.ToString() == serial && !current.Split('\n').Contains(serial + "\tdevice"))
        {
            await Execute(path, "connect", serial);
            current = await Devices();
        }
        return "共享服务已启动。" + Describe(current, serial);
    }

    private static int Listener()
    {
        dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true)!)!;
        dynamic net = locator.ConnectServer(".", @"root\StandardCimv2");
        int owner = 0;
        foreach (dynamic row in net.ExecQuery("SELECT * FROM MSFT_NetTCPConnection WHERE LocalPort=5037 AND State=2"))
        {
            string address = (string)row.Properties_.Item("LocalAddress").Value;
            if (address != "127.0.0.1" || owner != 0) throw new IOException("5037 不是唯一的本机回环监听，已停止。");
            owner = Convert.ToInt32(row.Properties_.Item("OwningProcess").Value);
        }
        return owner;
    }

    private static bool IsServer(Process process)
    {
        if (!string.Equals(process.ProcessName, "adb", StringComparison.OrdinalIgnoreCase)) return false;
        dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true)!)!;
        dynamic row = locator.ConnectServer(".", @"root\cimv2").Get($"Win32_Process.Handle=\"{process.Id}\"");
        string? command = row.Properties_.Item("CommandLine").Value;
        return Regex.IsMatch(command ?? "", @"(?:^|\s)fork-server\s+server(?:\s|$)") &&
            string.Equals(process.MainModule?.FileName, (string?)row.Properties_.Item("ExecutablePath").Value, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task Execute(string path, params string[] args)
    {
        var info = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("无法启动 ADB 客户端。");
        using var timeout = new CancellationTokenSource(8000);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(false);
            throw new TimeoutException($"adb {args[0]} 超时，请检查设备状态。");
        }
        if (process.ExitCode != 0) throw new IOException($"adb {args[0]} 失败，请检查模拟器和 ADB 路径。");
    }
}
