using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class UserDataMigration
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly JsonDocumentOptions ReadOptions = new()
        { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private static JsonObject ReadObject(string path) =>
        JsonNode.Parse(File.ReadAllText(path), documentOptions: ReadOptions) as JsonObject
        ?? throw new IOException("配置必须为 JSON 对象：" + path);

    private static void WriteObject(string path, JsonObject value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, value.ToJsonString(WriteOptions) + "\n");
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static void PlainPath(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("自动迁移不跟随符号链接或目录联接：" + path);
    }

    private static IEnumerable<string> Files(string folder)
    {
        if (!Directory.Exists(folder)) yield break;
        PlainPath(folder);
        foreach (string path in Directory.EnumerateFileSystemEntries(folder))
        {
            PlainPath(path);
            if (Directory.Exists(path))
                foreach (string child in Files(path)) yield return child;
            else yield return path;
        }
    }

    private static bool SameFile(string left, string right)
    {
        using var a = File.OpenRead(left);
        using var b = File.OpenRead(right);
        return SHA256.HashData(a).SequenceEqual(SHA256.HashData(b));
    }

    // Snapshot before the frontend can rebuild TaskItems from the current interface.
    // Keep two distinct, parseable revisions without restoring old accounts or timers automatically.
    private static void SnapshotSettings(string root, Action<string> report)
    {
        string instances = Path.Combine(root, "config", "instances");
        CheckPath(root, instances);
        var paths = new List<string> { Path.Combine(root, "config", "config.json"), Path.Combine(root, "appsettings.json") };
        if (Directory.Exists(instances)) paths.AddRange(Directory.EnumerateFiles(instances, "*.json"));
        foreach (string path in paths)
        {
            if (!File.Exists(path)) continue;
            try
            {
                CheckPath(root, path);
                string copy = Path.Combine(root, "backup", "settings", Path.GetRelativePath(root, path));
                CheckPath(root, copy);
                CheckPath(root, copy + ".bak");
                byte[] bytes = File.ReadAllBytes(path);
                using var reader = new StreamReader(new MemoryStream(bytes));
                if (JsonNode.Parse(reader.ReadToEnd(), documentOptions: ReadOptions) is not JsonObject data
                    || data.Count == 0 || (Path.GetDirectoryName(path) == instances
                        && data["TaskItems"] is not JsonArray { Count: > 0 }))
                    throw new IOException("配置为空或缺少任务列表");
                if (File.Exists(copy) && bytes.AsSpan().SequenceEqual(File.ReadAllBytes(copy))) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                string temp = copy + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(temp, bytes);
                    if (File.Exists(copy)) File.Replace(temp, copy, copy + ".bak");
                    else File.Move(temp, copy);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            catch (Exception ex) { report($"未更新配置备份 {Path.GetRelativePath(root, path)}：{ex.Message}"); }
        }
    }

    internal static void Apply(string root, Action<string> report)
    {
        if (Environment.GetCommandLineArgs().Skip(1).Any(arg => arg is "--identify" or "--help" or "-h")) return;
        string config = Path.Combine(root, "config");
        string source = Path.Combine(root, "resource", "image", "UserStages");
        if (!Directory.Exists(config) && !Directory.Exists(source)) return;
        PlainPath(root);
        if (HasRunningFrontend()) return;

        string lockPath = Path.Combine(root, ".tkfm-userdata-migration.lock");
        CheckPath(root, lockPath);
        using var guard = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        SnapshotSettings(root, report);

        var edits = new Dictionary<string, JsonObject>();
        string definitionPath = Path.Combine(root, "interface.json");
        if (File.Exists(definitionPath))
        {
            CheckPath(root, definitionPath);
            var definition = ReadObject(definitionPath);
            PlanConfigChanges(root, definition, edits, report);
        }

        string target = Path.Combine(root, "userdata", "resource", "image", "UserStages");
        CheckPath(root, source);
        CheckPath(root, target);
        var images = new List<(string Source, string Destination)>();
        foreach (string oldImage in Files(source))
        {
            string destination = Path.Combine(target, Path.GetRelativePath(source, oldImage));
            CheckPath(root, destination);
            if (!File.Exists(destination)) images.Add((oldImage, destination));
            else if (!SameFile(oldImage, destination))
                report("保留持久目录中的同名截图及原图：" + Path.GetRelativePath(root, destination));
        }
        if (edits.Count == 0 && images.Count == 0) return;

        string backup = Path.Combine(root, "backup", $"userdata-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        CheckPath(root, backup);
        foreach (string original in edits.Keys.Concat(images.Select(image => image.Source)))
            CopyVerified(original, Path.Combine(backup, Path.GetRelativePath(root, original)));

        foreach (var edit in edits) WriteObject(edit.Key, edit.Value);
        foreach (var image in images) CopyVerified(image.Source, image.Destination);
    }

    private static bool HasRunningFrontend()
    {
        if (Environment.ProcessPath is not string executable) return false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))
        {
            using (process)
            {
                if (process.Id == Environment.ProcessId) continue;
                try
                {
                    if (string.Equals(process.MainModule?.FileName, executable, comparison)) return true;
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
        return false;
    }

    private static void CheckPath(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar))
            throw new IOException("自动迁移路径超出安装目录：" + path);
        string current = root;
        foreach (string part in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            try { PlainPath(current); }
            catch (FileNotFoundException) { break; }
            catch (DirectoryNotFoundException) { break; }
        }
    }

    private static void CopyVerified(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, temporary);
            if (!SameFile(source, temporary)) throw new IOException("迁移复制不完整：" + source);
            File.Move(temporary, destination);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void PlanConfigChanges(string root, JsonObject definition, Dictionary<string, JsonObject> edits,
        Action<string> report)
    {
        string configPath = Path.Combine(root, "config", "config.json");
        CheckPath(root, configPath);
        if (File.Exists(configPath))
        {
            var current = ReadObject(configPath);
            var defaults = new JsonObject
            {
                ["EnableCheckVersion"] = true,
                ["DownloadSourceIndex"] = 0,
                ["EnableAutoUpdateResource"] = false,
                ["EnableAutoUpdateMFA"] = false
            };
            bool changed = false;
            foreach (var option in defaults)
            {
                if (current.ContainsKey(option.Key)) continue;
                current.Add(option.Key, option.Value?.DeepClone());
                changed = true;
            }
            if (changed) edits.Add(configPath, current);
        }

        string instances = Path.Combine(root, "config", "instances");
        CheckPath(root, instances);
        if (!Directory.Exists(instances)) return;
        foreach (string path in Directory.EnumerateFiles(instances, "*.json"))
        {
            CheckPath(root, path);
            var instance = ReadObject(path);
            if (instance["TaskItems"] is not JsonArray tasks) continue;
            var original = instance.DeepClone();
            SplitDailyAffairs(instance, tasks, definition);
            MigrateChristmasStage(root, Path.GetFileNameWithoutExtension(path), instance, tasks, definition, report);
            ShopOptionsMigration.Apply(instance, tasks, definition);
            var launch = tasks.OfType<JsonObject>().FirstOrDefault(task => task["entry"]?.ToString() == "GameLoginStart");
            if (launch != null)
            {
                MigrateSchedule(instance, tasks, launch);
                SplitDailyTimes(launch, report);
                MigrateFastDispatch(instance, launch);
                MoveFastDispatchToTask(tasks, launch);
            }
            if (!JsonNode.DeepEquals(original, instance)) edits.Add(path, instance);
        }
    }

    // Run before MFA binds the new interface: after binding, the old stamina row may
    // already have lost the ticket modes. Development and release share this migration.
    private static void SplitDailyAffairs(JsonObject instance, JsonArray tasks, JsonObject definition)
    {
        const string marker = "TkfmDailyAffairsSplitV1";
        const string entry = "DailyAffairsStart";
        if (instance[marker] is JsonValue flag && flag.TryGetValue<bool>(out bool migrated) && migrated) return;
        if (tasks.Count == 0 || definition["task"] is not JsonArray catalog) return;
        var daily = catalog.OfType<JsonObject>().FirstOrDefault(t => t["entry"]?.ToString() == entry);
        var stamina = catalog.OfType<JsonObject>().FirstOrDefault(t => t["entry"]?.ToString() == "DailyStaminaStart");
        if (daily?["option"] is not JsonArray { Count: 3 } names || stamina == null) return;
        var policies = names.Select(value => value!.ToString()).ToArray();
        var rows = tasks.OfType<JsonObject>().Where(t => t["entry"]?.ToString() is "DailyStaminaStart" or "CustomStageStart").ToArray();
        if (rows.Length == 0) return;

        // CurrentTasks tracks the interface catalogue, TaskItems the ordered configured copies.
        // Never recreate a deliberately deleted daily row or overwrite an existing split choice.
        var current = instance["CurrentTasks"] as JsonArray;
        bool split = tasks.OfType<JsonObject>().Any(t => t["entry"]?.ToString() == entry)
            || current?.Any(t => t?.ToString().EndsWith("<|||>" + entry, StringComparison.Ordinal) == true) == true;
        foreach (var row in rows)
        {
            var options = row["option"] as JsonArray;
            if (!split)
            {
                var added = (JsonObject)daily.DeepClone();
                var selected = new JsonArray();
                foreach (string name in policies)
                {
                    var saved = options?.OfType<JsonObject>().FirstOrDefault(o => o["name"]?.ToString() == name);
                    selected.Add(saved?.DeepClone() ?? new JsonObject { ["name"] = name, ["index"] = 0 });
                }
                added["option"] = selected;
                if (row.ContainsKey("default_check")) added["default_check"] = row["default_check"]?.DeepClone();
                tasks.Insert(tasks.IndexOf(row), added);
            }
            // Leave the stamina row identity, recording IDs, order and spending limits intact.
            if (options != null)
                foreach (var old in options.OfType<JsonObject>().Where(o => policies.Contains(o["name"]?.ToString())).ToArray())
                    options.Remove(old);
            if (row["pipeline_override"] is JsonObject patch)
                foreach (string node in new[] { "DailyAffairsWarConfig", "DailyAffairsIntelConfig", "DailyAffairsCommerceConfig" })
                    patch.Remove(node);
            if (row["entry"]?.ToString() == "DailyStaminaStart") row["doc"] = stamina["doc"]?.DeepClone();
        }
        if (current != null && !current.Any(t => t?.ToString().EndsWith("<|||>" + entry, StringComparison.Ordinal) == true))
        {
            int index = current.TakeWhile(t => t?.ToString().EndsWith("<|||>DailyStaminaStart", StringComparison.Ordinal) != true
                && t?.ToString().EndsWith("<|||>CustomStageStart", StringComparison.Ordinal) != true).Count();
            current.Insert(index, daily["name"]?.ToString() + "<|||>" + entry);
        }
        instance[marker] = true;
    }

    private const string ChristmasV1 = "TkfmRetiredChristmas45V1";
    private const string ChristmasV2 = "TkfmRetiredChristmas45V2";

    private static bool Marked(JsonObject instance, string key) =>
        instance[key] is JsonValue flag && flag.TryGetValue<bool>(out bool done) && done;

    private static void MigrateChristmasStage(string root, string instanceId, JsonObject instance, JsonArray tasks,
        JsonObject definition, Action<string> report)
    {
        if (Marked(instance, ChristmasV2)) return;
        if (!Marked(instance, ChristmasV1))
        {
            RetireChristmasStage(root, instanceId, instance, tasks);
            if (Marked(instance, ChristmasV1)) instance[ChristmasV2] = true;
            return;
        }

        // V1 alone means 2.9.5 ran. Decide once, even if the user already replaced the row:
        // a later manual deletion must not trigger another restore.
        try
        {
            RestoreChristmasRows(root, instanceId, tasks, definition);
            instance[ChristmasV2] = true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            report($"无法读取 {instanceId} 的体力迁移备份，保留现有配置：{ex.Message}");
        }
    }

    private static IEnumerable<string?> StaminaIds(IEnumerable<JsonObject> rows)
    {
        foreach (var row in rows.Where(r => r["entry"]?.ToString() is "DailyStaminaStart" or "CustomStageStart"))
        {
            var stage = (row["option"] as JsonArray)?.OfType<JsonObject>()
                .FirstOrDefault(o => o["name"]?.ToString() == "体力消耗关卡");
            yield return (stage?["data"] as JsonObject)?["stamina_row_id"]?.ToString();
        }
    }

    private static void RestoreChristmasRows(string root, string instanceId, JsonArray tasks, JsonObject definition)
    {
        string backup = Path.Combine(root, "backup");
        CheckPath(root, backup);
        if (!Directory.Exists(backup)) return;
        foreach (string directory in Directory.EnumerateDirectories(backup, "userdata-*").OrderDescending(StringComparer.Ordinal))
        {
            // Only the timestamped migration snapshots created by Apply, not user-made copies.
            var parts = Path.GetFileName(directory).Split('-');
            if (parts.Length != 4 || parts[1].Length != 8 || parts[2].Length != 6
                || !Guid.TryParseExact(parts[3], "N", out _)) continue;
            string path = Path.Combine(directory, "config", "instances", instanceId + ".json");
            CheckPath(root, path);
            if (!File.Exists(path)) continue;
            var before = ReadObject(path);
            if (Marked(before, ChristmasV1)) continue;
            // Only the last pre-V1 snapshot is relevant. Never search older revisions for a missing task.
            if (Marked(before, ChristmasV2) || before["TaskItems"] is not JsonArray oldTasks) return;
            SplitDailyAffairs(before, oldTasks, definition);
            var removed = new HashSet<JsonObject>();
            RetireChristmasStage(root, instanceId, before, oldTasks, removed);
            if (removed.Count == 0) return;

            // Compare surviving stamina identities, not just the total count. A newly added
            // row (including one without a selection yet) takes precedence over the backup.
            var survivors = oldTasks.OfType<JsonObject>().Where(row => !removed.Contains(row));
            var ids = StaminaIds(survivors).ToArray();
            if (ids.Any(string.IsNullOrEmpty) || !ids.SequenceEqual(StaminaIds(tasks.OfType<JsonObject>()))
                || StaminaIds(removed).Any(id => id != null && ids.Contains(id))) return;

            // Restore only the lost rows, never account data, schedules or other task edits.
            foreach (var row in oldTasks.OfType<JsonObject>().Where(removed.Contains))
                tasks.Insert(Math.Min(oldTasks.IndexOf(row), tasks.Count), row.DeepClone());
            return;
        }
    }

    private static void RetireChristmasStage(string root, string instanceId, JsonObject instance, JsonArray tasks,
        HashSet<JsonObject>? affected = null)
    {
        const string id = "tkfm-christmas-45";
        const string name = "圣诞45体";
        const string folder = "CustomStage/Presets/tkfm-christmas-45/";
        var config = instance["TkfmCustomStageProfilesV1"] as JsonObject;
        var profiles = config?["profiles"] as JsonArray;
        if (config != null && (config["version"]?.ToString() != "1" || profiles == null)) return;
        var matches = profiles?.OfType<JsonObject>().Where(p => p["id"]?.ToString() == id).ToArray() ?? [];
        if (matches.Length > 1) return;
        var preset = matches.FirstOrDefault();
        static string? PathOf(JsonObject profile, string key) => profile[key]?.ToString().Replace('\\', '/');
        if (preset != null)
        {
            // Editing or overwriting a preset can keep its ID. Never retire such a user profile.
            if (preset["name"]?.ToString() != name || preset["cost"]?.ToString() != "45"
                || PathOf(preset, "entry") is not (folder + "entry.png" or "DailyStamina/ChristmasEvent720.png")
                || PathOf(preset, "intermediate") is not (folder + "intermediate.png" or "DailyStamina/ChristmasHouse720.png")
                || PathOf(preset, "stage") is not (folder + "stage.png" or "DailyStamina/ChristmasTraining03_720.png")
                || PathOf(preset, "page") is not (null or "" or "DailyStamina/ChristmasStageList720.png")) return;
            profiles!.Remove(preset);
            if (config!["selected"]?.ToString() == id) config["selected"] = "";
            instance[ChristmasV1] = true;
        }

        bool nameInUse = profiles?.OfType<JsonObject>().Any(p => p["name"]?.ToString().Trim() == name) == true;
        foreach (var row in tasks.OfType<JsonObject>().Where(t => t["entry"]?.ToString() is "DailyStaminaStart" or "CustomStageStart").ToArray())
        {
            var options = row["option"] as JsonArray;
            var stage = options?.OfType<JsonObject>().FirstOrDefault(o => o["name"]?.ToString() == "体力消耗关卡");
            var data = stage?["data"] as JsonObject;
            var child = (stage?["sub_options"] as JsonArray)?.OfType<JsonObject>()
                .FirstOrDefault(o => o["name"]?.ToString() == "自定义关卡编号");
            var patch = (row["pipeline_override"] as JsonObject)?["CustomStageConfig"] as JsonObject;
            var legacy = options?.OfType<JsonObject>().FirstOrDefault(o => o["name"]?.ToString() == "自定义关卡配置名");
            string? choice = data?["stamina_case_name"]?.ToString();
            string? oldName = (legacy?["data"] as JsonObject)?["配置名"]?.ToString().Trim();
            if (choice is not (null or "" or name or "__TKFM_CUSTOM_STAGE__" or "__TKFM_STAMINA_RESELECT__")
                || oldName is not (null or "" or name)) continue;
            var ids = new[] { data?["custom_stage_profile_id"], (child?["data"] as JsonObject)?["profile_id"],
                (patch?["attach"] as JsonObject)?["profile_id"] }
                .Select(value => value?.ToString().Trim()).Where(value => !string.IsNullOrEmpty(value)).ToArray();
            if (ids.Any(value => value != id)) continue;
            bool namedPreset = !nameInUse && (choice == name || (oldName == name && preset != null));
            if (ids.Length == 0 && !namedPreset && choice != "__TKFM_CUSTOM_STAGE__") continue;

            // Never change a selection when an independent record contradicts the transport fields.
            bool confirmed = ids.Length > 0 || namedPreset;
            string? rowId = data?["stamina_row_id"]?.ToString();
            if (!string.IsNullOrEmpty(rowId))
            {
                if (!Guid.TryParseExact(rowId, "N", out _)) continue;
                string record = Path.Combine(root, "userdata", "stamina",
                    Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(instanceId)), rowId + ".json");
                try
                {
                    CheckPath(root, record);
                    if (File.Exists(record))
                    {
                        var saved = ReadObject(record);
                        if (saved["profile_id"]?.ToString() != id || saved["case_name"]?.ToString() != "__TKFM_CUSTOM_STAGE__")
                            continue;
                        confirmed = true;
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { continue; }
            }
            if (!confirmed) continue;
            instance[ChristmasV1] = true;
            if (row["entry"]?.ToString() == "CustomStageStart")
            {
                tasks.Remove(row);
                continue;
            }

            // A preset is only an option on DailyStaminaStart. Never remove its containing task
            // or allow the frontend to interpret a blank option as the new default activity.
            if (options == null) row["option"] = options = new JsonArray();
            if (stage == null)
            {
                stage = new JsonObject { ["name"] = "体力消耗关卡" };
                options.Insert(0, stage);
            }
            if (data == null) stage["data"] = data = new JsonObject();
            stage["index"] = -1;
            data["stamina_case_name"] = "__TKFM_STAMINA_RESELECT__";
            data.Remove("custom_stage_profile_id");
            if (child != null) ((JsonArray)stage["sub_options"]!).Remove(child);
            if (legacy != null) options.Remove(legacy);
            if (row["pipeline_override"] is JsonObject overrides)
            {
                overrides.Remove("CustomStageConfig");
                overrides.Remove("DailyStaminaExpectedCase");
                overrides.Remove("DailyStaminaAppliedCase");
            }
            affected?.Add(row);
        }
    }

    // Split only the old single input before MFA binds the new options. Never replace an edited slot.
    private static void SplitDailyTimes(JsonObject launch, Action<string> report)
    {
        if (launch["option"] is not JsonArray options) return;
        var daily = options.OfType<JsonObject>().FirstOrDefault(o => o["name"]?.ToString() == "定时执行所有日常任务");
        if (daily?["sub_options"] is not JsonArray slots) return;
        var first = slots.OfType<JsonObject>().FirstOrDefault(o => o["name"]?.ToString() == "日常执行时间");
        if (first?["data"] is not JsonObject data || data["时间"]?.ToString() is not string raw
            || (!raw.Contains(',') && !raw.Contains('，'))) return;
        string[] names = { "日常执行时间", "第二次日常执行时间", "第三次日常执行时间" };
        if (slots.OfType<JsonObject>().Any(o => names.Skip(1).Contains(o["name"]?.ToString()))) return;
        var times = raw.Split(new[] { ',', '，' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct().ToArray();
        if (times.Length == 0) return;
        if (times.Length > names.Length)
        {
            daily["legacy_times"] = raw;
            report("旧版每日定时超过三个时间，仅启用前 3 个不同时间，原设置已备份。");
        }
        data["时间"] = times[0];
        for (int i = 1; i < Math.Min(times.Length, names.Length); i++)
            slots.Add(new JsonObject { ["name"] = names[i], ["index"] = 0, ["data"] = new JsonObject { ["时间"] = times[i] } });
    }

    private static void MigrateSchedule(JsonObject instance, JsonArray tasks, JsonObject launch)
    {
        const string marker = "TkfmScheduleOptionsV1";
        if (instance[marker]?.GetValue<bool>() == true) return;
        var options = launch["option"] as JsonArray ?? new JsonArray();
        static JsonObject? Find(JsonArray? options, string name) => options?.OfType<JsonObject>()
            .FirstOrDefault(option => option["name"]?.ToString() == name);
        static bool Enabled(JsonObject? option) => option?["index"]?.ToString() == "0";
        static void Remove(JsonArray? options, params string[] names)
        {
            if (options == null) return;
            for (int i = options.Count - 1; i >= 0; i--)
                if (names.Contains(options[i]?["name"]?.ToString())) options.RemoveAt(i);
        }
        var dispatchTask = tasks.OfType<JsonObject>().FirstOrDefault(task => task["entry"]?.ToString() == "DailyDispatchStart");
        var dispatchOptions = dispatchTask?["option"] as JsonArray;
        var oldDispatch = Find(dispatchOptions, "定时派遣");
        var dispatchSub = oldDispatch?["sub_options"] as JsonArray;
        var oldEmulator = Find(dispatchSub, "定时启停MuMu模拟器");
        bool hasLegacyOptions = oldDispatch != null || instance.ContainsKey("TkfmMuMuConnectionPath")
            || new[] { "启动MuMu模拟器", "自动寻找MuMu", "MuMu管理程序路径", "MuMu实例编号" }
                .Any(name => Find(options, name) != null)
            || new[] { "自动根据倒计时再后续执行派遣", "派遣成功后关闭游戏" }
                .Any(name => Find(dispatchOptions, name) != null);
        if (!hasLegacyOptions) return;
        if (launch["option"] == null) launch["option"] = options;
        if (oldDispatch != null && Find(options, "定时派遣") == null)
        {
            var moved = (JsonObject)oldDispatch.DeepClone();
            Remove(moved["sub_options"] as JsonArray, "定时启停MuMu模拟器", "派遣成功后关闭游戏");
            options.Add(moved);
        }
        void AddEnabled(string name)
        {
            if (Find(options, name) == null) options.Add(new JsonObject { ["name"] = name, ["index"] = 0 });
        }
        if (Enabled(oldEmulator)) AddEnabled("定时任务允许自动启动模拟器");
        if (Enabled(oldEmulator) && Enabled(Find(oldEmulator?["sub_options"] as JsonArray, "派遣成功后关闭MuMu模拟器")))
            AddEnabled("定时任务执行完毕后关闭模拟器");
        var manual = Find(options, "MuMu管理程序路径")?["data"];
        if (manual?["路径"]?.ToString() is string path && !string.IsNullOrWhiteSpace(path))
        {
            instance["TkfmSavedEmulatorPath"] = path;
            instance["TkfmSavedEmulatorArguments"] = manual["参数"]?.ToString() ?? "";
            instance["TkfmSavedEmulatorSerial"] = instance["AdbDevice"]?["AdbSerial"]?.ToString() ?? "";
        }
        if (instance["TkfmMuMuConnectionPath"] is JsonNode ownedPath && JsonNode.DeepEquals(instance["SoftwarePath"], ownedPath)
            && JsonNode.DeepEquals(instance["EmulatorConfig"], instance["TkfmMuMuConnectionArguments"]))
        {
            instance.Remove("SoftwarePath");
            instance.Remove("EmulatorConfig");
        }
        instance.Remove("TkfmMuMuConnectionPath");
        instance.Remove("TkfmMuMuConnectionArguments");
        foreach (var task in tasks.OfType<JsonObject>())
        {
            switch (task["entry"]?.ToString())
            {
                case "GameLoginStart":
                    Remove(task["option"] as JsonArray, "启动MuMu模拟器", "自动寻找MuMu", "MuMu管理程序路径", "MuMu实例编号");
                    (task["pipeline_override"] as JsonObject)?.Remove("GameLoginStartOptions");
                    break;
                case "DailyDispatchStart":
                    Remove(task["option"] as JsonArray, "定时派遣", "自动根据倒计时再后续执行派遣", "派遣成功后关闭游戏");
                    (task["pipeline_override"] as JsonObject)?.Remove("DailyDispatchScheduleConfig");
                    break;
            }
        }
        instance[marker] = true;
    }

    private static void MigrateFastDispatch(JsonObject instance, JsonObject launch)
    {
        const string marker = "TkfmFastDispatchV1";
        if (instance[marker]?.GetValue<bool>() == true) return;
        if (launch["option"] is not JsonArray options) return;
        var old = options.OfType<JsonObject>().FirstOrDefault(option => option["name"]?.ToString() == "定时派遣");
        if (old == null) return;
        if (!options.OfType<JsonObject>().Any(option => option["name"]?.ToString() == "自动最速派遣"))
        {
            old["name"] = "自动最速派遣";
            old.Remove("sub_options");
        }
        else options.Remove(old);
        if (instance["TkfmDispatchReservation"]?.ToString() is string raw && !string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                if (JsonNode.Parse(raw) is JsonObject reservation && reservation["state"]?.ToString() == "pending"
                    && reservation["from_countdown"]?.GetValue<bool>() != true)
                    instance.Remove("TkfmDispatchReservation");
            }
            catch (JsonException) { /* Preserve unreadable legacy data for recovery. */ }
        }
        instance.Remove("TkfmLastDispatchMinute");
        instance[marker] = true;
    }

    private static void MoveFastDispatchToTask(JsonArray tasks, JsonObject launch)
    {
        const string optionName = "自动最速派遣";
        if (launch["option"] is not JsonArray launchOptions) return;
        var old = launchOptions.OfType<JsonObject>().FirstOrDefault(option => option["name"]?.ToString() == optionName);
        if (old == null) return;
        var dispatch = tasks.OfType<JsonObject>().FirstOrDefault(task => task["entry"]?.ToString() == "DailyDispatchStart");
        if (dispatch == null) return;
        if (dispatch["option"] is not JsonArray options)
        {
            options = new JsonArray();
            dispatch["option"] = options;
        }
        if (!options.OfType<JsonObject>().Any(option => option["name"]?.ToString() == optionName))
            options.Add(old.DeepClone());
        launchOptions.Remove(old);
    }

}
