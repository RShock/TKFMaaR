using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MaaFramework.Binding;
using MaaFramework.Binding.Custom;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.ViewModels.Pages;
using MFAAvalonia.Views.Pages;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SkiaSharp;

public sealed class TkfmDailyCompletion : IMaaCustomAction
{
    internal const string TrainingNoticeKey = "TkfmTrainingNoItemsV1";
    private const string ServiceKey = "TKFMaa.DailyCompletion.Service";
    public string Name { get; set; } = "TkfmDailyCompletion";

    public TkfmDailyCompletion()
    {
        Dispatcher.UIThread.Post(() =>
        {
            (AppDomain.CurrentDomain.GetData(ServiceKey) as IDisposable)?.Dispose();
            AppDomain.CurrentDomain.SetData(ServiceKey, new TkfmDailyCompletionService());
        });
    }

    private static void RecordRecruitmentNotice(IMaaContext context, in RunArgs args)
    {
        // Read the approved decision only. The notice never takes over navigation or failure handling.
        try
        {
            var detail = JObject.Parse(args.RecognitionDetail.Detail)["best"]?["detail"];
            if (detail?.Type == JTokenType.String) detail = JObject.Parse((string)detail!);
            if ((string?)detail?["action"] is not ("skip_leader" or "recruit_leader")) return;
            var owner = MaaProcessor.Processors.ToArray().FirstOrDefault(p => context.Tasker.Equals(p.MaaTasker));
            if (owner == null || context.IsCancellationRequested) return;
            DispatcherHelper.RunOnMainThread(() =>
            {
                if (AppDomain.CurrentDomain.GetData(ServiceKey) is TkfmDailyCompletionService service)
                    service.RecordLeader(owner);
                return true;
            });
        }
        catch (Exception ex) { LoggerHelper.Warning("TKFMaa 征才领袖提示：" + ex.Message); }
    }

    public bool Run<T>(T context, in RunArgs args, in RunResults results) where T : IMaaContext
    {
        if (args.NodeName is "DailyRecruitmentSlot1Decision" or "DailyRecruitmentSlot2Decision"
            or "DailyRecruitmentSlot3Decision" or "DailyRecruitmentSlot4Decision")
        {
            RecordRecruitmentNotice(context, in args);
            return true;
        }
        bool noItems = args.NodeName == "DailyTrainingNoItemsNotice";
        bool trainingNotice = noItems || args.NodeName == "DailyTrainingClearItemsNotice";
        if (!trainingNotice && args.NodeName != "DailyGuildRewardStart") return true;
        var processor = MaaProcessor.Processors.ToArray().FirstOrDefault(p => context.Tasker.Equals(p.MaaTasker));
        if (context.IsCancellationRequested) return false;
        if (processor == null) return trainingNotice;
        if (trainingNotice)
        {
            // Inventory exhaustion is advisory, never a queue or recovery failure.
            try
            {
                if (noItems) processor.AddLog("[调教] 无调教道具，已返回主页，继续下一项。", Brushes.Red);
                var config = processor.InstanceConfiguration;
                if (config.GetValue(TrainingNoticeKey, false) != noItems) config.SetValue(TrainingNoticeKey, noItems);
            }
            catch (Exception ex) { LoggerHelper.Error("TKFMaa 调教道具提醒：" + ex.Message); }
            return true;
        }
        try
        {
            if (!context.GetNodeData(args.NodeName, out var raw)) return false;
            bool weekendsOnly = !JToken.DeepEquals(JObject.Parse(raw)["attach"]?["weekends_only"], new JValue(false));
            bool weekdaySkip = weekendsOnly && DateTime.Today.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
            bool accountSkip = (AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.SkipGuildReward")
                as Func<MaaProcessor, bool>)?.Invoke(processor) == true;
            string? skipReason = DispatcherHelper.RunOnMainThread(() =>
            {
                if (AppDomain.CurrentDomain.GetData(ServiceKey) is not TkfmDailyCompletionService service)
                    throw new InvalidOperationException("任务状态扩展尚未就绪");
                return service.RecordGuildRewardDecision(processor, accountSkip, weekdaySkip);
            });
            if (context.IsCancellationRequested) return false;
            if (skipReason != null)
            {
                processor.AddLog("[领取协会奖励] " + skipReason + "，本轮跳过。", changeColor: false);
                return true; // Keep the queue running. The status service maps this result to Skipped.
            }
            var result = context.RunTask("DailyGuildRewardRun", "{}");
            return !context.IsCancellationRequested && result?.Status == MaaJobStatus.Succeeded;
        }
        catch (Exception ex)
        {
            processor.AddLog("[领取协会奖励] 无法执行任务：" + ex.Message, "OrangeRed");
            return false;
        }
    }
}

internal sealed class TkfmDailyCompletionService : IDisposable
{
    private static bool TaskListBusy() =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.TaskListGuard.IsBusy") as Func<bool>)?.Invoke() == true;

    private const string GuildRewardTask = "领取协会奖励";
    private const string GuildSkipKey = "TKFMaa.DailyCompletion.GuildSkipped";
    private const string CanContinueKey = "TKFMaa.DailyCompletion.CanContinue";
    private const string ContinueKey = "TKFMaa.DailyCompletion.Continue";
    private const string Setting = "TkfmTaskRunHistoryV2";
    private const string LegacySetting = "TkfmDailyCompletionV1";
    private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly Dictionary<MaaProcessor, JObject> records = new Dictionary<MaaProcessor, JObject>();
    private readonly Dictionary<DragItemViewModel, MaaProcessor> tasks = new Dictionary<DragItemViewModel, MaaProcessor>();
    private readonly Dictionary<INotifyCollectionChanged, MaaProcessor> collections =
        new Dictionary<INotifyCollectionChanged, MaaProcessor>();
    private readonly Dictionary<DragItemViewModel, (long RunId, string Reason)> guildRewardSkips = new();
    private readonly Dictionary<DragItemViewModel, long> leaderRuns = new();
    private readonly TkfmFailureAlerts failureAlerts = new();
    private readonly Dictionary<Grid, (ColumnDefinition Column, TextBlock Text, StatusBadge? Badge)> labels = new();
    private readonly record struct StatusBadge(string Text, string? NonTodayDate = null, string Prefix = "",
        IBrush? Color = null, string? Warning = null);
    private readonly Dictionary<Grid, (ColumnDefinition Column, TextBlock Text, string Value, bool Failed)> accountLabels = new();
    private bool reportedError;

    internal TkfmDailyCompletionService()
    {
        AppDomain.CurrentDomain.SetData(CanContinueKey, (Func<MaaProcessor, bool>)(processor => RemainingForToday(processor).Count > 0));
        AppDomain.CurrentDomain.SetData(ContinueKey, (Action<MaaProcessor>)ContinueToday);
        AppDomain.CurrentDomain.SetData(GuildSkipKey, (Func<DragItemViewModel, bool>)(task => GuildSkipReason(task) != null));
        timer.Tick += Refresh;
        timer.Start();
        Refresh(null, EventArgs.Empty);
    }

    // InterfaceItem.Name is MFA's task ID, independent of its optional display-name override.
    private static string? TaskKey(DragItemViewModel task) => task.IsResourceOptionItem
        ? null
        : task.InterfaceItem?.Name;

    private static string? HistoryKey(TaskQueueViewModel vm, DragItemViewModel task)
    {
        if (TaskKey(task) is not { Length: > 0 } name) return null;
        var sameName = vm.TaskItemViewModels.Where(item => TaskKey(item) == name).ToArray();
        if (sameName.Length < 2) return name;

        // Different configured copies of one Interface task must not share a completion.
        var signature = TaskSignature(task);
        int occurrence = sameName.TakeWhile(item => !ReferenceEquals(item, task))
            .Count(item => TaskSignature(item) == signature);
        return name + "\n" + signature + ":" + occurrence.ToString(CultureInfo.InvariantCulture);
    }

    private static string TaskSignature(DragItemViewModel task)
    {
        var item = task.InterfaceItem!;
        var serialized = JsonConvert.SerializeObject(new { item.DisplayNameOverride, item.Option });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialized)));
    }

    private static string AccountHistoryKey(MaaProcessor processor, string taskKey)
    {
        var activeAccount = AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.ActiveAccount") as Func<MaaProcessor, string>;
        var id = activeAccount?.Invoke(processor);
        return id == null ? taskKey : $"account:{id}:{taskKey}";
    }

    private static bool AccountSwitchSelected(MaaProcessor processor) =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.IsSelected") as Func<MaaProcessor, bool>)?.Invoke(processor) == true;

    // Shift only the local calendar comparison. Keep recorded and displayed timestamps unchanged.
    private static DateTime TaskDay(DateTime localTime) => localTime.AddHours(-5).Date;

    private List<DragItemViewModel> RemainingForToday(MaaProcessor processor)
    {
        var pending = new List<DragItemViewModel>();
        if (TaskListBusy() || AccountSwitchSelected(processor) || processor.ViewModel is not { } vm || processor.IsClosed || processor.IsConnecting
            || processor.IsTaskRunActive || processor.TaskQueue.Count != 0 || processor.MaaTasker?.IsRunning == true
            || vm.IsRunning || !vm.ToggleEnable) return pending;

        var now = DateTime.Now;
        var taskDay = TaskDay(now);
        var controller = vm.GetCurrentControllerName();
        var history = RecordFor(processor);
        bool hasCompleted = false;
        foreach (var item in vm.TaskItemViewModels)
        {
            if ((!item.IsChecked && item.IsCheckedWithNull.HasValue) || !item.SupportsResource(vm.CurrentResource)
                || !item.SupportsController(controller) || HistoryKey(vm, item) is not { } key) continue;
            if (TaskKey(item) == GuildRewardTask && (!item.IsChecked
                || (now.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
                    && item.InterfaceItem?.Option?.FirstOrDefault(option => option.Name == "仅在周六周日开启")?.Index != 1)))
                continue;

            var record = history[key] as JObject;
            if (record != null && ReadSuccessTime(record) is { } success && TaskDay(success.LocalDateTime) == taskDay)
                hasCompleted = true;
            else
                pending.Add(item);
        }
        if (!hasCompleted) pending.Clear();
        return pending;
    }

    private void ContinueToday(MaaProcessor processor)
    {
        try
        {
            // Re-evaluate at click time because the selection, day, or queue may have changed.
            var pending = RemainingForToday(processor);
            if (pending.Count == 0) return;
            processor.AddLog($"[继续任务] 按当前顺序执行本任务日剩余的 {pending.Count} 项任务（每日 05:00 换日）。", changeColor: false);
            processor.Start(pending);
        }
        catch (Exception ex) { processor.AddLog("[继续任务] " + ex.Message, "OrangeRed"); }
    }

    private JObject RecordFor(MaaProcessor processor)
    {
        if (records.TryGetValue(processor, out var record)) return record;
        record = ReadRecord(processor.InstanceConfiguration.GetValue(Setting, ""))
            ?? ImportLegacy(processor.InstanceConfiguration.GetValue(LegacySetting, ""));
        records.Add(processor, record);
        return record;
    }

    private JObject? ReadRecord(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            using var reader = new JsonTextReader(new StringReader(raw)) { DateParseHandling = DateParseHandling.None };
            return JObject.Load(reader);
        }
        catch (JsonException ex)
        {
            Report(ex);
            return null;
        }
    }

    private JObject ImportLegacy(string raw)
    {
        var legacy = ReadRecord(raw);
        var record = new JObject();
        if (legacy?["tasks"] is not JObject tasks) return record;
        var date = (string?)legacy["date"];
        foreach (var task in tasks.Properties())
        {
            var separator = task.Name.IndexOf('\n');
            if (separator < 0 || separator == task.Name.Length - 1 || task.Value.Type != JTokenType.String) continue;
            var key = task.Name.Substring(separator + 1);
            var time = (string)task.Value!;
            DateTimeOffset? completedAt = null;
            if (DateTime.TryParseExact(date + " " + time, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var legacyTime))
                completedAt = new DateTimeOffset(legacyTime);
            else if (time.Contains("T") && DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var timestamp))
                completedAt = timestamp;

            // Two old keys can map to the same task ID if its entry changed.
            if (record[key] is JObject existing && ReadTime(existing) is { } previous
                && (completedAt == null || previous >= completedAt.Value)) continue;
            record[key] = MakeRecord(TaskRunState.Succeeded, completedAt);
        }
        return record;
    }

    private static JObject MakeRecord(TaskRunState state, DateTimeOffset? at) => new JObject
    {
        ["state"] = state.ToString(),
        ["at"] = at?.ToString("O", CultureInfo.InvariantCulture),
    };

    private static DateTimeOffset? ReadTime(JObject record, string field = "at") => record[field]?.Type == JTokenType.String
        && DateTimeOffset.TryParse((string?)record[field], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
        ? at
        : null;

    private static DateTimeOffset? ReadSuccessTime(JObject record) => ReadTime(record, "succeeded_at")
        ?? ((string?)record["state"] == nameof(TaskRunState.Succeeded) ? ReadTime(record) : null);

    private void OnTaskChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(DragItemViewModel.RunState) || sender is not DragItemViewModel task
            || !tasks.TryGetValue(task, out var processor) || TaskKey(task) is not { Length: > 0 } key) return;
        var state = task.RunState;
        failureAlerts.Observe(processor, task.RunId, state);
        if (key == GuildRewardTask)
        {
            // Wait for the schedule decision before replacing the last actual run.
            if (state is TaskRunState.Running or TaskRunState.Queued)
            {
                guildRewardSkips.Remove(task);
                return;
            }
            if ((state is TaskRunState.Succeeded or TaskRunState.Failed or TaskRunState.Stopped)
                && GuildSkipReason(task) != null)
            {
                if (state == TaskRunState.Succeeded) task.RunState = TaskRunState.Skipped;
                else guildRewardSkips.Remove(task);
                return;
            }
        }
        // Queued and Skipped describe the queue, not an actual attempt at this task.
        if (state is not (TaskRunState.Running or TaskRunState.Succeeded or TaskRunState.Failed or TaskRunState.Stopped))
            return;
        if (processor.ViewModel is { } vm && HistoryKey(vm, task) is { } historyKey)
        {
            // Repeats and account copies in one queue must not erase an earlier sighting.
            bool clearLeader = state == TaskRunState.Running && task.InterfaceItem?.Entry == "DailyRecruitmentStart"
                && (!leaderRuns.TryGetValue(task, out var run) || run != task.RunId);
            SaveRun(processor, historyKey, state, clearLeader);
        }
    }

    private static string LeaderKey(string key) => "notice:leader:" + key;

    internal void RecordLeader(MaaProcessor processor)
    {
        if (processor.ViewModel is not { } vm) return;
        var active = AppDomain.CurrentDomain.GetData("TKFMaa.Runtime.ActiveItem.v1") as Func<MaaProcessor, DragItemViewModel?>;
        var row = active?.Invoke(processor) ?? vm.TaskItemViewModels.FirstOrDefault(item =>
            item.RunState == TaskRunState.Running && item.InterfaceItem?.Entry == "DailyRecruitmentStart");
        if (row?.InterfaceItem?.Entry != "DailyRecruitmentStart" || HistoryKey(vm, row) is not { } key) return;
        leaderRuns[row] = row.RunId;
        var record = RecordFor(processor);
        var notice = LeaderKey(key);
        if ((bool?)record[notice] == true) return;
        record[notice] = true;
        processor.InstanceConfiguration.SetValue(Setting, record.ToString(Formatting.None));
    }

    private string? GuildSkipReason(DragItemViewModel task) =>
        guildRewardSkips.TryGetValue(task, out var skip) && skip.RunId == task.RunId ? skip.Reason : null;

    internal string? RecordGuildRewardDecision(MaaProcessor processor, bool accountSkip, bool weekdaySkip)
    {
        TrackTasks();
        var task = processor.ViewModel?.TaskItemViewModels.FirstOrDefault(item =>
            item.RunState == TaskRunState.Running && TaskKey(item) == GuildRewardTask);
        // A switch-account subtask can run while the switch row owns the running state.
        bool? scheduled = (AppDomain.CurrentDomain.GetData("TKFMaa.Dispatch.Schedule.GuildIncluded")
            as Func<MaaProcessor, bool?>)?.Invoke(processor);
        bool selected = scheduled ?? task?.IsChecked ?? (processor.ViewModel?.TaskItemViewModels.Any(item =>
            TaskKey(item) == GuildRewardTask && item.IsChecked) == true);
        string? reason = !selected ? "任务未勾选" : accountSkip ? "当前账号设置了“不要协会奖励”"
            : weekdaySkip ? "仅在周末执行" : null;
        if (task == null) return reason;
        if (reason != null)
            guildRewardSkips[task] = (task.RunId, reason);
        else
        {
            guildRewardSkips.Remove(task);
            if (processor.ViewModel is { } vm && HistoryKey(vm, task) is { } key)
                SaveRun(processor, key, TaskRunState.Running);
        }
        return reason;
    }

    private void SaveRun(MaaProcessor processor, string key, TaskRunState state, bool clearLeader = false)
    {
        try
        {
            var record = RecordFor(processor);
            if (clearLeader) record.Remove(LeaderKey(key));
            key = AccountHistoryKey(processor, key);
            var now = DateTimeOffset.Now;
            var entry = MakeRecord(state, now);
            var succeededAt = state == TaskRunState.Succeeded ? now
                : record[key] is JObject previous ? ReadSuccessTime(previous) : null;
            if (succeededAt is { } success && TaskDay(success.LocalDateTime) == TaskDay(now.LocalDateTime))
                entry["succeeded_at"] = success.ToString("O", CultureInfo.InvariantCulture);
            record[key] = entry;
            processor.InstanceConfiguration.SetValue(Setting, record.ToString(Formatting.None));
        }
        catch (Exception ex) { Report(ex); }
    }

    private void Track(DragItemViewModel task, MaaProcessor processor)
    {
        if (tasks.ContainsKey(task)) return;
        tasks.Add(task, processor);
        task.PropertyChanged += OnTaskChanged;
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        // New items can run before the visual guard allows the next layout refresh.
        if (sender is not INotifyCollectionChanged collection || !collections.TryGetValue(collection, out var processor)
            || args.NewItems == null) return;
        foreach (var task in args.NewItems.OfType<DragItemViewModel>()) Track(task, processor);
    }

    private void TrackTasks()
    {
        var processors = MaaProcessor.Processors.ToArray();
        var currentTasks = new HashSet<DragItemViewModel>();
        var currentCollections = new HashSet<INotifyCollectionChanged>();
        foreach (var processor in processors)
        {
            if (processor.ViewModel == null) continue;
            var collection = processor.ViewModel.TaskItemViewModels;
            currentCollections.Add(collection);
            if (!collections.ContainsKey(collection))
            {
                collections.Add(collection, processor);
                collection.CollectionChanged += OnCollectionChanged;
            }
            foreach (var task in collection)
            {
                currentTasks.Add(task);
                Track(task, processor);
            }
        }
        foreach (var collection in collections.Keys.Where(collection => !currentCollections.Contains(collection)).ToArray())
        {
            collection.CollectionChanged -= OnCollectionChanged;
            collections.Remove(collection);
        }
        foreach (var task in tasks.Keys.Where(task => !currentTasks.Contains(task)).ToArray())
        {
            task.PropertyChanged -= OnTaskChanged;
            tasks.Remove(task);
            guildRewardSkips.Remove(task);
            leaderRuns.Remove(task);
        }
        foreach (var processor in records.Keys.Where(processor => !processors.Contains(processor)).ToArray())
            records.Remove(processor);
    }

    private void Refresh(object? sender, EventArgs args)
    {
        try
        {
            TrackTasks();
            failureAlerts.Refresh();
            if (TaskListBusy()) return;

            var shown = new HashSet<Grid>();
            var shownAccountLabels = new HashSet<Grid>();
            var accountProgress = AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.Progress.v1")
                as Func<MaaProcessor, (string Text, int Failed)>;
            if (Instances.TopLevel is { } root)
            {
                foreach (var view in root.GetVisualDescendants().OfType<TaskQueueView>().ToArray())
                {
                    if (view.DataContext is not TaskQueueViewModel vm) continue;
                    var record = RecordFor(vm.Processor);
                    bool failurePaused = (AppDomain.CurrentDomain.GetData("TKFMaa.TaskPause.IsFailurePaused")
                        as Func<MaaProcessor, bool>)?.Invoke(vm.Processor) == true;
                    var rows = view.GetVisualDescendants().OfType<Grid>().Where(grid => grid.Name == "ListGrid").ToArray();
                    foreach (var row in rows)
                    {
                        if (row.DataContext is not DragItemViewModel task) continue;
                        var title = row.Children.OfType<Grid>().FirstOrDefault(grid => Grid.GetColumn(grid) == 1);
                        if (title != null && task.InterfaceItem?.Entry == "AccountSwitchStart"
                            && accountProgress?.Invoke(vm.Processor) is { } progress && !string.IsNullOrWhiteSpace(progress.Text))
                        {
                            shownAccountLabels.Add(title);
                            ShowAccountProgress(title, progress.Text, progress.Failed > 0);
                        }
                        var key = HistoryKey(vm, task);
                        var lastRun = key == null ? null : record[key] as JObject;
                        bool taskFailurePaused = failurePaused && task.RunState == TaskRunState.Running;
                        var text = RowStatus(task.RunState, taskFailurePaused, lastRun, GuildSkipReason(task));
                        var hasBadge = title != null && text != null;
                        var status = row.Children.OfType<Grid>().FirstOrDefault(grid => Grid.GetColumn(grid) == 5);
                        var spinner = status?.Children.OfType<Control>()
                            .FirstOrDefault(icon => icon.Classes.Contains("TaskRunSpinner"));
                        bool showSpinner = task.IsRunRunning && !taskFailurePaused;
                        if (spinner != null && spinner.IsVisible != showSpinner)
                            spinner.SetCurrentValue(Visual.IsVisibleProperty, showSpinner);
                        var elapsed = row.Children.OfType<TextBlock>().FirstOrDefault(block => Grid.GetColumn(block) == 2);
                        var showElapsed = !hasBadge && task.IsRunElapsedVisible;
                        if (elapsed != null && elapsed.IsVisible != showElapsed)
                            elapsed.SetCurrentValue(Visual.IsVisibleProperty, showElapsed);
                        // Add the notice after deciding timer visibility; it is not a task state.
                        var config = vm.Processor.InstanceConfiguration;
                        var notice = task.InterfaceItem?.Entry switch
                        {
                            "DailyDispatchStart" when config.GetValue("TkfmDispatchSpreadWarningV2", false) => "需要人工干预",
                            "DailyTrainingStart" when config.GetValue(TkfmDailyCompletion.TrainingNoticeKey, false) => "无调教道具",
                            "DailyRecruitmentStart" when key != null && (bool?)record[LeaderKey(key)] == true => "检测到领袖",
                            _ => null
                        };
                        if (notice != null) text = (text ?? new StatusBadge("")) with { Warning = notice };
                        if (title == null || text == null) continue;
                        shown.Add(title);
                        Show(title, text.Value);
                    }
                }
            }
            foreach (var title in labels.Keys.Where(title => !shown.Contains(title)).ToArray()) Hide(title);
            foreach (var title in accountLabels.Keys.Where(title => !shownAccountLabels.Contains(title)).ToArray())
                HideAccountProgress(title);
        }
        catch (Exception ex) { Report(ex); }
    }

    private static StatusBadge? RowStatus(TaskRunState state, bool failurePaused, JObject? lastRun,
        string? skipReason)
    {
        switch (state)
        {
            case TaskRunState.Running:
                return failurePaused ? new StatusBadge("故障暂停") : null;
            case TaskRunState.Queued:
                return new StatusBadge("排队中");
            case TaskRunState.Skipped:
                return new StatusBadge(skipReason ?? "本轮未执行");
            case TaskRunState.Succeeded:
            case TaskRunState.Failed:
            case TaskRunState.Stopped:
                return (string?)lastRun?["state"] == state.ToString()
                    ? HistoryText(lastRun!) : new StatusBadge(StatusText(state.ToString())!);
            default:
                return lastRun == null ? null : HistoryText(lastRun, "上次 ");
        }
    }

    private static string? StatusText(string? state) => state switch
    {
        nameof(TaskRunState.Succeeded) => "已完成",
        nameof(TaskRunState.Failed) => "失败",
        nameof(TaskRunState.Stopped) => "已停止",
        nameof(TaskRunState.Running) => "运行中断（开始时间）",
        _ => null,
    };

    private static StatusBadge? HistoryText(JObject record, string prefix = "")
    {
        var state = (string?)record["state"];
        var status = StatusText(state);
        if (status == null) return null;
        if (ReadTime(record) is not { } at) return new StatusBadge(status, Prefix: prefix);
        var local = at.ToLocalTime();
        var now = DateTime.Now;
        var date = local.ToString(local.Year == now.Year ? "M月d日" : "yyyy年M月d日", CultureInfo.InvariantCulture);
        var timeAndStatus = local.ToString("HH:mm", CultureInfo.InvariantCulture) + " " + status;
        if (TaskDay(local.DateTime) != TaskDay(now)) return new StatusBadge(" " + timeAndStatus, date, prefix);
        var color = state == nameof(TaskRunState.Succeeded) ? Brushes.SeaGreen : null;
        return new StatusBadge(date + " " + timeAndStatus, Prefix: prefix, Color: color);
    }

    private void Show(Grid title, StatusBadge badge)
    {
        if (!labels.TryGetValue(title, out var label))
        {
            var column = new ColumnDefinition { Width = GridLength.Auto };
            var text = new TextBlock
            {
                FontSize = 11,
                Margin = new Thickness(6, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            Grid.SetColumn(text, title.ColumnDefinitions.Count);
            title.ColumnDefinitions.Add(column);
            title.Children.Add(text);
            label = (column, text, null);
        }
        if (label.Badge == badge) return;
        var inlines = label.Text.Inlines!;
        inlines.Clear();
        if (badge.NonTodayDate is { } date)
        {
            if (badge.Prefix.Length > 0) inlines.Add(new Run(badge.Prefix));
            inlines.Add(new Run(date) { Foreground = Brushes.IndianRed });
            inlines.Add(new Run(badge.Text));
        }
        else
        {
            var run = new Run(badge.Prefix + badge.Text);
            if (badge.Color != null) run.Foreground = badge.Color;
            inlines.Add(run);
        }
        if (badge.Warning is { } warning)
            inlines.Add(new Run("  " + warning) { Foreground = Brushes.Red });
        labels[title] = (label.Column, label.Text, badge);
    }

    private void Hide(Grid title)
    {
        var (column, text, _) = labels[title];
        title.Children.Remove(text);
        title.ColumnDefinitions.Remove(column);
        labels.Remove(title);
    }

    private void ShowAccountProgress(Grid title, string value, bool failed)
    {
        if (!accountLabels.TryGetValue(title, out var label))
        {
            var column = new ColumnDefinition { Width = GridLength.Auto };
            var text = new TextBlock
            {
                FontSize = 11,
                Margin = new Thickness(8, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            Grid.SetColumn(text, title.ColumnDefinitions.Count);
            title.ColumnDefinitions.Add(column);
            title.Children.Add(text);
            label = (column, text, "", false);
        }
        if (label.Value != value) label.Text.Text = value;
        label.Text.Foreground = failed ? Brushes.Red : Brushes.Gray;
        label.Text.IsVisible = true;
        accountLabels[title] = (label.Column, label.Text, value, failed);
    }

    private void HideAccountProgress(Grid title)
    {
        if (!accountLabels.TryGetValue(title, out var label)) return;
        label.Text.Text = "";
        label.Text.IsVisible = false;
        accountLabels[title] = (label.Column, label.Text, "", false);
        if (title.GetVisualRoot() != null) return;
        title.Children.Remove(label.Text);
        title.ColumnDefinitions.Remove(label.Column);
        accountLabels.Remove(title);
    }

    private void Report(Exception ex)
    {
        if (reportedError) return;
        reportedError = true;
        LoggerHelper.Error("TKFMaa 任务运行记录：" + ex.Message);
    }

    public void Dispose()
    {
        AppDomain.CurrentDomain.SetData(CanContinueKey, null);
        AppDomain.CurrentDomain.SetData(ContinueKey, null);
        AppDomain.CurrentDomain.SetData(GuildSkipKey, null);
        timer.Stop();
        timer.Tick -= Refresh;
        failureAlerts.Dispose();
        foreach (var collection in collections.Keys) collection.CollectionChanged -= OnCollectionChanged;
        collections.Clear();
        foreach (var task in tasks.Keys) task.PropertyChanged -= OnTaskChanged;
        tasks.Clear();
        guildRewardSkips.Clear();
        leaderRuns.Clear();
        foreach (var title in labels.Keys.ToArray()) Hide(title);
        foreach (var title in accountLabels.Keys.ToArray())
        {
            var label = accountLabels[title];
            title.Children.Remove(label.Text);
            title.ColumnDefinitions.Remove(label.Column);
        }
        accountLabels.Clear();
        records.Clear();
    }
}

// Observe the same task transitions as history, including when the main window is hidden.
internal sealed class TkfmFailureAlerts : IDisposable
{
    // A row id can repeat across queues and two pauses may occur between UI refreshes.
    // Acknowledgements refer to a single occurrence, never to the processor or row alone.
    private readonly Dictionary<MaaProcessor, (long Id, object? Queue, object Occurrence)> failures = new();
    private readonly record struct Incident(MaaProcessor Processor, bool Paused, object Occurrence);
    private readonly HashSet<Incident> acknowledged = new();
    private HashSet<Incident> previousActive = new();
    private readonly TkfmFailureIcon icons = new();
    private readonly TkfmFailureReminder reminder = new();
    private bool reported;

    internal void Observe(MaaProcessor processor, long runId, TaskRunState state)
    {
        if (state == TaskRunState.Failed)
            failures[processor] = (runId, processor.CancellationTokenSource, new object());
        else if (state == TaskRunState.Running && failures.TryGetValue(processor, out var previous))
        {
            var queue = processor.CancellationTokenSource;
            if (previous.Queue != null && queue != null
                ? !ReferenceEquals(previous.Queue, queue) : previous.Id != runId)
                failures.Remove(processor);
        }
    }

    private HashSet<Incident> ActiveIncidents()
    {
        var processors = MaaProcessor.Processors.Where(p => !p.IsClosed).ToHashSet();
        foreach (var processor in failures.Keys.Where(p => !processors.Contains(p)).ToArray())
            failures.Remove(processor);
        var paused = AppDomain.CurrentDomain.GetData("TKFMaa.TaskPause.FailureIncident.v1") as Func<MaaProcessor, object?>;
        var active = failures.Select(pair => new Incident(pair.Key, false, pair.Value.Occurrence)).ToHashSet();
        foreach (var processor in processors)
            if (paused?.Invoke(processor) is { } occurrence) active.Add(new Incident(processor, true, occurrence));
        return active;
    }

    internal void Refresh()
    {
        try
        {
            var active = ActiveIncidents();
            bool newIncident = !active.IsSubsetOf(previousActive);
            previousActive = active;
            acknowledged.IntersectWith(active);
            var pending = active.Except(acknowledged).ToArray();
            long now = Environment.TickCount64;
            bool pulse = pending.Length > 0 && now / 700 % 2 != 0;
            icons.Refresh(active.Count > 0, pulse);
            if (pending.Length == 0 || AppDomain.CurrentDomain.GetData("TKFMaa.Popups.Disabled.v1") is true)
            {
                reminder.Reset();
                return;
            }
            int paused = pending.Count(i => i.Paused);
            int failed = pending.Length - paused;
            reminder.Refresh(now, pulse, newIncident, paused, failed, () => acknowledged.UnionWith(pending));
        }
        catch (Exception ex)
        {
            if (reported) return;
            reported = true;
            LoggerHelper.Warning("TKFMaa 任务提醒异常：" + ex.Message);
        }
    }

    public void Dispose()
    {
        failures.Clear();
        acknowledged.Clear();
        previousActive.Clear();
        try { reminder.Reset(); }
        finally { icons.Dispose(); }
    }
}

// One non-modal window across instances. Acknowledgement never calls queue or pause controls.
internal sealed class TkfmFailureReminder
{
    private const long RepeatMs = 60_000;
    private const long VisibleMs = 20_000;
    private Window? popup;
    private TextBlock? summary;
    private TextBlock? badge;
    private Action? acknowledge;
    private long nextAt;
    private long hideAt;

    internal void Refresh(long now, bool pulse, bool newIncident, int paused, int failed, Action onAcknowledge)
    {
        acknowledge = onAcknowledge;
        if (popup != null && now >= hideAt) popup.Close();
        if (newIncident || (popup == null && now >= nextAt))
        {
            nextAt = now + RepeatMs;
            hideAt = now + VisibleMs;
            if (popup == null) Show();
        }
        if (popup == null) return;
        badge!.Foreground = pulse ? Brushes.DarkOrange : Brushes.Crimson;
        summary!.Text = $"故障暂停 {paused} 个实例  ·  任务失败 {failed} 个实例";
    }

    private void Show()
    {
        badge = new TextBlock { Text = "!", FontSize = 44, FontWeight = FontWeight.Bold, Foreground = Brushes.Crimson };
        summary = new TextBlock { FontSize = 16, FontWeight = FontWeight.SemiBold };
        var view = new Button { Content = "查看任务", Padding = new Thickness(18, 8) };
        var done = new Button { Content = "本次不再提醒", Padding = new Thickness(12, 8) };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10, Children = { done, view }
        };
        if (AppDomain.CurrentDomain.GetData("TKFMaa.Popups.CreateMuteButton.v1") is Func<Button> createMute)
            actions.Children.Insert(0, createMute());
        var notice = new Window
        {
            Title = "TKFMaa · 任务需要处理", Width = 468, SizeToContent = SizeToContent.Height,
            CanResize = false, ShowInTaskbar = false, Topmost = true, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new StackPanel
            {
                Margin = new Thickness(24, 16, 24, 22), Spacing = 14,
                Children =
                {
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children =
                    {
                        badge,
                        new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4, Children =
                        {
                            new TextBlock { Text = "任务需要处理", FontSize = 21, FontWeight = FontWeight.Bold },
                            summary
                        }}
                    }},
                    new TextBlock { Text = "请检查任务日志，避免体力满溢。直接关闭后每分钟再次提醒。关闭提醒不会改变任务状态。",
                        TextWrapping = TextWrapping.Wrap, FontSize = 14 },
                    actions
                }
            }
        };
        done.Click += (_, _) => { acknowledge?.Invoke(); notice.Close(); };
        view.Click += (_, _) =>
        {
            notice.Close();
            if (Instances.TopLevel is not Window main) return;
            if (!main.IsVisible) Instances.RootViewModel.IsWindowVisible = true;
            if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
            main.Activate();
        };
        notice.Closed += (_, _) => { popup = null; badge = summary = null; };
        notice.Show();
        popup = notice;
    }

    internal void Reset()
    {
        nextAt = 0;
        acknowledge = null;
        popup?.Close();
    }
}

internal sealed class TkfmFailureIcon : IDisposable
{
    private WindowIcon? alert;
    private WindowIcon? alternate;
    private Window? window;
    private WindowIcon? windowIcon;
    private TrayIcon? tray;
    private WindowIcon? trayIcon;
    private bool reported;

    internal void Refresh(bool active, bool pulse)
    {
        try
        {
            if (!active) { Restore(); return; }
            alert ??= CreateIcon(new SKColor(220, 28, 43));
            alternate ??= CreateIcon(new SKColor(255, 143, 0));
            var icon = pulse ? alternate : alert;
            var main = Instances.TopLevel as Window;
            var currentTray = Application.Current is { } app ? TrayIcon.GetIcons(app)?.FirstOrDefault() : null;
            if (!ReferenceEquals(window, main) || !ReferenceEquals(tray, currentTray)) Restore();
            if (main != null && !ReferenceEquals(main.Icon, icon))
            {
                window = main;
                if (!IsAlert(main.Icon)) windowIcon = main.Icon;
                main.SetCurrentValue(Window.IconProperty, icon);
            }
            if (currentTray != null && !ReferenceEquals(currentTray.Icon, icon))
            {
                tray = currentTray;
                if (!IsAlert(currentTray.Icon)) trayIcon = currentTray.Icon;
                currentTray.SetCurrentValue(TrayIcon.IconProperty, icon);
            }
        }
        catch (Exception ex) { Report(ex); }
    }

    private bool IsAlert(WindowIcon? icon) => icon != null && (ReferenceEquals(icon, alert) || ReferenceEquals(icon, alternate));

    private static WindowIcon CreateIcon(SKColor color)
    {
        using var bitmap = new SKBitmap(64, 64);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White };
        canvas.Clear(SKColors.Transparent);
        canvas.DrawCircle(32, 32, 31, paint);
        paint.Color = color;
        canvas.DrawCircle(32, 32, 29, paint);
        paint.Color = SKColors.White;
        canvas.DrawRoundRect(new SKRect(27, 12, 37, 38), 4, 4, paint);
        canvas.DrawCircle(32, 47, 5, paint);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = new MemoryStream(data.ToArray());
        using var source = new Avalonia.Media.Imaging.Bitmap(stream);
        return new WindowIcon(source);
    }

    private void Restore()
    {
        if (window != null && IsAlert(window.Icon))
            window.SetCurrentValue(Window.IconProperty, windowIcon);
        if (tray != null && IsAlert(tray.Icon))
            tray.SetCurrentValue(TrayIcon.IconProperty, trayIcon);
        window = null;
        tray = null;
        windowIcon = trayIcon = null;
    }

    private void Report(Exception ex)
    {
        if (reported) return;
        reported = true;
        LoggerHelper.Warning("TKFMaa 更新任务故障图标失败：" + ex.Message);
    }

    public void Dispose()
    {
        try { Restore(); }
        catch (Exception ex) { Report(ex); }
    }
}
