using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

internal static class EmulatorInventory
{
    private const string MuMu = "MuMuManager.exe";
    private const string LD = "ldconsole.exe";
    private const string Dn = "dnconsole.exe";

    private sealed record Instance(string Manager, string Vendor, int Index, string Name, string Adb,
        string Root, string Serial, bool? Running, int Pid = 0, string? LaunchError = null);

    internal static string[] FindManagers()
    {
        var managers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows()) return [];
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall == null) continue;
                foreach (string key in uninstall.GetSubKeyNames())
                {
                    using var app = uninstall.OpenSubKey(key);
                    string name = (app?.GetValue("DisplayName") as string ?? "") + " " + key;
                    bool muMu = name.Contains("mumu", StringComparison.OrdinalIgnoreCase);
                    if (!muMu && !name.Contains("ldplayer", StringComparison.OrdinalIgnoreCase)
                              && !name.Contains("leidian", StringComparison.OrdinalIgnoreCase) && !name.Contains("雷电")) continue;
                    string? install = app?.GetValue("InstallLocation") as string;
                    string? icon = app?.GetValue("DisplayIcon") as string;
                    string? executable = icon == null ? null : Regex.Replace(icon, @",\s*-?\d+$", "").Trim().Trim('"');
                    foreach (string? folder in new[] { install?.Trim().Trim('"'), Path.GetDirectoryName(executable) })
                    {
                        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)) continue;
                        string[] candidates = muMu ? [Path.Combine(folder, MuMu), Path.Combine(folder, "nx_main", MuMu)]
                            : [Path.Combine(folder, LD), Path.Combine(folder, Dn)];
                        string? found = candidates.FirstOrDefault(File.Exists);
                        if (found != null) managers.Add(Path.GetFullPath(found));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return managers.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static async Task<string> Read(string manager, int? index, CancellationToken token)
    {
        string name = Path.GetFileName(manager);
        bool muMu = name.Equals(MuMu, StringComparison.OrdinalIgnoreCase);
        if ((!muMu && !name.Equals(LD, StringComparison.OrdinalIgnoreCase) && !name.Equals(Dn, StringComparison.OrdinalIgnoreCase))
            || !Path.IsPathFullyQualified(manager) || !File.Exists(manager))
            throw new InvalidOperationException("找不到模拟器管理程序，请重新选择安装位置");
        string folder = Path.GetDirectoryName(manager)!;
        string adb = Path.Combine(folder, "adb.exe");
        if (!File.Exists(adb)) throw new InvalidOperationException("管理程序所在目录缺少 adb.exe");
        Instance[] instances;
        if (muMu)
        {
            string argument = index?.ToString(CultureInfo.InvariantCulture) ?? "all";
            string root = Path.GetFileName(folder).Equals("nx_main", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(folder)! : folder;
            var rows = MuMuRows(await Run(manager, ["info", "--vmindex", argument], Encoding.UTF8, token));
            var found = new List<Instance>();
            foreach (var row in rows)
            {
                if (!int.TryParse(row["index"]?.ToString(), out int id) || id < 0 || (index != null && index != id)) continue;
                bool? running = bool.TryParse(row["is_process_started"]?.ToString(), out bool started) ? started : null;
                string serial = Endpoint(row);
                if (index != null && running == true && serial.Length == 0)
                {
                    var endpoints = ParseMuMu(await Run(manager, ["adb", "--vmindex", argument], Encoding.UTF8, token));
                    var address = endpoints is JsonObject endpointsObject && endpointsObject[argument] is JsonObject child
                        ? child : endpoints as JsonObject;
                    // Some versions return a single row, others a map keyed by instance number.
                    if (address != null && (address["index"] == null || address["index"]!.ToString() == argument))
                        serial = Endpoint(address);
                }
                string? error = int.TryParse(row["launch_err_code"]?.ToString(), out int errorCode) && errorCode != 0
                    ? row["launch_err_msg"]?.ToString() ?? errorCode.ToString(CultureInfo.InvariantCulture) : null;
                found.Add(new Instance(manager, "mumu", id, row["name"]?.ToString() ?? "MuMu 模拟器", adb, root, serial, running, LaunchError: error));
            }
            instances = found.ToArray();
        }
        else
        {
            // list2 emits GBK on Windows. Match its numeric tail so commas in an instance name are preserved.
            string output = await Run(manager, ["list2"], CodePagesEncodingProvider.Instance.GetEncoding(936)!, token);
            var found = new List<Instance>();
            foreach (string line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var row = Regex.Match(line, @"^(\d+),(.*?),-?\d+,-?\d+,([01]),(-?\d+),(-?\d+)(?:,-?\d+)*,?$");
                if (!row.Success || !int.TryParse(row.Groups[1].Value, out int id) || id > (65534 - 5554) / 2
                    || (index != null && index != id) || !int.TryParse(row.Groups[4].Value, out int playerPid)
                    || !int.TryParse(row.Groups[5].Value, out int vmPid)) continue;
                bool running = playerPid > 0 || vmPid > 0 || row.Groups[3].Value == "1";
                // MaaFramework 5.14.3 uses the same LDPlayer index-to-ADB mapping.
                string serial = "emulator-" + (5554 + id * 2).ToString(CultureInfo.InvariantCulture);
                found.Add(new Instance(manager, "ld", id, row.Groups[2].Value, adb, folder, serial, running, vmPid));
            }
            if (index == null && found.Count == 0 && !string.IsNullOrWhiteSpace(output))
                throw new InvalidOperationException("无法读取雷电实例列表，请确认管理程序版本");
            instances = found.ToArray();
        }
        return JsonSerializer.Serialize(instances, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }

    private static string Endpoint(JsonObject row)
    {
        if (!int.TryParse(row["adb_port"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            || port is <= 0 or > 65535) return "";

        // MuMu reports the guest's LAN address in bridge mode instead of a loopback port.
        // Accept only literal private IPv4 addresses from this instance, never arbitrary DNS names.
        foreach (var field in new[] { "adb_host_ip", "adb_host" })
        {
            string? host = row[field]?.ToString().Trim();
            if (string.IsNullOrEmpty(host)) continue;
            if (host is "::1" or "[::1]") host = "[::1]";
            else if (host is not ("127.0.0.1" or "localhost"))
            {
                if (!IPAddress.TryParse(host, out var ip) || ip.ToString() != host) continue;
                var bytes = ip.GetAddressBytes();
                if (bytes.Length != 4 || !(bytes[0] == 10
                    || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                    || (bytes[0] == 192 && bytes[1] == 168))) continue;
            }
            return $"{host}:{port.ToString(CultureInfo.InvariantCulture)}";
        }
        return "";
    }

    private static IEnumerable<JsonObject> MuMuRows(string output) => ParseMuMu(output) switch
    {
        JsonObject obj when obj["index"] != null => [obj],
        JsonObject map => map.Select(pair => pair.Value).OfType<JsonObject>(),
        JsonArray list => list.OfType<JsonObject>(),
        _ => throw new InvalidOperationException("无法读取 MuMu 实例列表")
    };

    private static JsonNode ParseMuMu(string output)
    {
        var result = JsonNode.Parse(output) ?? throw new InvalidOperationException("MuMu 管理程序没有返回实例信息");
        if (result is JsonObject obj)
        {
            foreach (string key in new[] { "error_code", "errcode" })
                if (int.TryParse(obj[key]?.ToString(), out int code) && code != 0)
                    throw new InvalidOperationException(obj["error_msg"]?.ToString() ?? obj["errmsg"]?.ToString() ?? "MuMu 查询失败");
        }
        return result;
    }

    private static async Task<string> Run(string manager, string[] args, Encoding encoding, CancellationToken token)
    {
        var info = new ProcessStartInfo(manager)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = encoding, StandardErrorEncoding = encoding, WorkingDirectory = Path.GetDirectoryName(manager)!
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法运行模拟器管理程序");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            string output = await stdout;
            string error = await stderr;
            if (process.ExitCode != 0)
                throw new InvalidOperationException(error.Trim().Length == 0 ? $"管理程序退出码 {process.ExitCode}" : error.Trim());
            return output;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { }
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("模拟器管理程序查询超时");
        }
    }
}
