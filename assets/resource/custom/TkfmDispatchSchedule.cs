using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MaaFramework.Binding;
using MaaFramework.Binding.Custom;
using MaaFramework.Binding.Buffers;
using Markdown.Avalonia.Full;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.Converters;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.ViewModels.Other;
using MFAAvalonia.ViewModels.Pages;
using MFAAvalonia.Views.Pages;
using MFAAvalonia.Views.UserControls.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

// Each source file is compiled separately by MFA. Keep the scheduler and its action together.
public sealed class TkfmDispatchSchedule : IMaaCustomAction
{
    public string Name { get; set; } = "TkfmDispatchSchedule";
    private const string ServiceKey = "TKFMaa.Dispatch.Schedule.Service";
    private static readonly object ServiceLock = new object();

    public TkfmDispatchSchedule() { Service(); }

    private static DispatchClock Service()
    {
        lock (ServiceLock)
        {
            var clock = AppDomain.CurrentDomain.GetData(ServiceKey) as DispatchClock;
            if (clock != null) return clock;
            (AppDomain.CurrentDomain.GetData(ServiceKey) as IDisposable)?.Dispose();
            clock = new DispatchClock();
            AppDomain.CurrentDomain.SetData(ServiceKey, clock);
            return clock;
        }
    }

    public bool Run<T>(T context, in RunArgs args, in RunResults results) where T : IMaaContext
    {
        MaaProcessor processor = null;
        DispatchClock clock = null;
        JObject job = null;
        bool timed = false;
        try
        {
            processor = MaaProcessor.Processors.ToArray()
                .FirstOrDefault(p => context.Tasker.Equals(p.MaaTasker));
            if (processor == null) return false;

            clock = Service();
            var mode = ParseObject(args.ActionParam, "动作参数");
            if ((string)mode["mode"] == "countdown")
                return CaptureCountdown(context, processor, clock, (string)mode["source"] == "drawer");
            clock.ClearCountdown(processor);

            var existing = clock.Read(processor);
            timed = (string)existing?["state"] == "queued";
            JObject overrides;
            if (timed)
            {
                job = existing;
                clock.Change(processor, (string)job["id"], j => j["state"] = "running");
                overrides = (JObject)job["overrides"].DeepClone();
                var login = LoginOverrides(processor);
                processor.AddLog("[定时派遣] 到点执行：重新启动游戏，处理已出现的遮挡，识别到无遮挡出征后进入派遣；不等待广告。", changeColor: false);
                if (!Succeeded(context, "TkfmRecoveryRestartGame", login))
                    throw new InvalidOperationException("游戏启动或登录失败，保留现场，不自动重复预约");
            }
            else
            {
                overrides = new JObject();
            }
            // The shared main-page exit uses StopTask for top-level tasks. Inside this
            // wrapper it must end the child naturally so success cleanup can still run.
            overrides["CommonStopOnMain"] = new JObject
            {
                ["action"] = new JObject { ["type"] = "DoNothing" }, ["next"] = new JArray()
            };
            bool success = Succeeded(context, "DailyDispatchRunNow", overrides);
            bool completed = success && !context.IsCancellationRequested;
            var countdown = clock.TakeCountdown(processor);
            if (timed)
                clock.Change(processor, (string)job["id"], j =>
                {
                    j["state"] = completed ? "succeeded" : "failed";
                    j["result"] = completed ? "派遣执行完成" : "派遣失败或被停止，保留现场";
                    if (completed && countdown != null) j["next_due"] = countdown;
                });
            else if (completed && countdown != null && !DispatchClock.HasActiveAccount(processor))
            {
                try { clock.SaveCountdown(processor, new JObject(), new JObject(), countdown, deferUntilCleanup: true); }
                catch (Exception ex) { processor.AddLog("[自动最速派遣] 未能保存下次派遣时间：" + ex.Message, "OrangeRed"); }
            }
            return completed;
        }
        catch (Exception ex)
        {
            if (processor != null)
                processor.AddLog("[定时派遣] " + ex.Message, "OrangeRed");
            else
                LoggerHelper.Error("TKFMaa 定时派遣：" + ex);
            if (timed && job != null && clock != null)
            {
                try
                {
                    clock.Change(processor, (string)job["id"], j =>
                    {
                        j["state"] = "failed";
                        j["result"] = ex.Message;
                    });
                }
                catch (Exception updateError)
                {
                    LoggerHelper.Error("TKFMaa 定时派遣状态更新失败：" + updateError.Message);
                }
            }
            return false;
        }
    }

    private static JObject ParseObject(string raw, string label)
    {
        if (string.IsNullOrWhiteSpace(raw)
            || raw.Trim().Equals("null", StringComparison.OrdinalIgnoreCase))
            return new JObject();
        try
        {
            return JObject.Parse(raw);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(label + "不是有效 JSON 对象：" + ex.Message, ex);
        }
    }

    private static bool CaptureCountdown(IMaaContext context, MaaProcessor processor, DispatchClock clock, bool fromDrawer)
    {
        clock.ClearCountdown(processor);
        if (context.IsCancellationRequested) return false;
        string countdownNode = fromDrawer ? "DailyDispatchDrawerCountdownSlot" : "DailyDispatchCountdownSlot";
        try
        {
            using (var image = new MaaImageBuffer())
            {
                // The all-busy recognition just captured this frame. Read all slots from
                // that same normalized device image before navigation leaves the page.
                if (!context.Tasker.Controller.GetCachedImage(image))
                    throw new InvalidOperationException("无法取得派遣截图");
                var observedAt = DateTimeOffset.Now;
                var seconds = new List<int>();
                for (int slot = 1; slot <= 3; slot++)
                {
                    if (context.IsCancellationRequested) return false;
                    using (var result = context.RunRecognition(countdownNode + slot, image))
                    {
                        var detail = result == null ? new JObject() : JObject.Parse(result.Detail);
                        var candidates = new List<string>();
                        if (detail["best"]?["text"] != null) candidates.Add((string)detail["best"]["text"]);
                        else if (detail["filtered"] is JArray filtered)
                            candidates.AddRange(filtered.OfType<JObject>().Select(item => (string)item["text"] ?? ""));
                        processor.AddLog("[智能派遣] 第" + slot + "队倒计时 OCR："
                            + (candidates.Count == 0 ? "未读到" : string.Join(" / ", candidates)), changeColor: false);
                        var values = new HashSet<int>();
                        foreach (string text in candidates)
                        {
                            var match = Regex.Match(Regex.Replace(text.Replace('：', ':'), @"\s+", ""),
                                @"^(\d{2}):([0-5]\d):([0-5]\d)$");
                            if (match.Success) values.Add(int.Parse(match.Groups[1].Value) * 3600
                                + int.Parse(match.Groups[2].Value) * 60 + int.Parse(match.Groups[3].Value));
                        }
                        seconds.Add(result?.Hit == true && values.Count == 1 ? values.Single() : -1);
                    }
                }
                if (seconds.Any(value => value < 0 || (fromDrawer && value == 0)))
                    throw new InvalidOperationException("三队倒计时未全部完整识别");
                int longest = seconds.Max();
                var due = observedAt.AddSeconds(longest + 5);
                clock.RecordCountdown(processor, due.ToString("O"));
                ReportDispatchSpread(processor, seconds, longest);
                if (fromDrawer)
                    processor.AddLog("[智能派遣] 左侧三队均在派遣中，本轮已完成。", changeColor: false);
            }
        }
        catch (Exception ex)
        {
            processor.AddLog("[智能派遣] 未能计算下次派遣时间：" + ex.Message, "OrangeRed");
            if (fromDrawer) return false;
        }
        return !context.IsCancellationRequested;
    }

    // Advisory only: never change the reservation, task result or recovery path.
    private static void ReportDispatchSpread(MaaProcessor processor, List<int> seconds, int longest)
    {
        // The old three-minute flag has no duration and cannot be reclassified.
        const string key = "TkfmDispatchSpreadWarningV2";
        const int warningSeconds = 2 * 60 * 60;
        try
        {
            int shortest = seconds.Min();
            int spread = longest - shortest;
            bool warn = spread > warningSeconds;
            if (warn)
            {
                string gap = TimeSpan.FromSeconds(spread).ToString("c", CultureInfo.InvariantCulture);
                processor.AddLog($"[每日派遣] 需要人工干预：第{seconds.IndexOf(shortest) + 1}队最早完成，"
                    + $"与最晚完成的队伍相差 {gap}。请留意提前完成的队伍，任务继续执行。", Brushes.Red);
            }
            var config = processor.InstanceConfiguration;
            if (config.GetValue(key, false) != warn) config.SetValue(key, warn);
        }
        catch (Exception ex) { LoggerHelper.Error("TKFMaa 派遣时间差提醒：" + ex.Message); }
    }

    private static bool Succeeded(IMaaContext context, string entry, JObject overrides) =>
        !context.IsCancellationRequested
        && context.RunTask(entry, overrides.ToString(Formatting.None))?.Status == MaaJobStatus.Succeeded
        && !context.IsCancellationRequested;

    private static JObject LoginOverrides(MaaProcessor processor)
    {
        string resource = (AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.ActiveResource")
            as Func<MaaProcessor, string>)?.Invoke(processor) ?? processor.ViewModel?.CurrentResource;
        string package = resource == "官服" ? "com.pinkcore.tkfm"
            : resource == "erolab服务器" ? "com.pinkcore.tkfm.erolabs"
            : throw new InvalidOperationException("资源类型对应的服务器配置无效：" + resource);
        var overrides = new JObject();
        overrides["TkfmRecoveryRestartGame"] = new JObject
        {
            ["action"] = new JObject { ["type"] = "StopApp", ["param"] = new JObject { ["package"] = package } }
        };
        overrides["GameMainReady"] = new JObject
        {
            ["action"] = new JObject { ["type"] = "DoNothing" }, ["next"] = new JArray()
        };
        return overrides;
    }
}

internal sealed class DispatchClock : IDisposable
{
    private static bool TaskListBusy() =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.TaskListGuard.IsBusy") as Func<bool>)?.Invoke() == true;

    private const string Setting = "TkfmDispatchReservation";
    private readonly object sync = new object();
    private readonly Dictionary<string, string> countdowns = new Dictionary<string, string>();

    internal void ClearCountdown(MaaProcessor processor) { lock (sync) countdowns.Remove(processor.InstanceId); }
    internal void RecordCountdown(MaaProcessor processor, string due) { lock (sync) countdowns[processor.InstanceId] = due; }
    internal string TakeCountdown(MaaProcessor processor)
    {
        lock (sync)
        {
            countdowns.TryGetValue(processor.InstanceId, out var due);
            countdowns.Remove(processor.InstanceId);
            return due;
        }
    }

    internal void SaveCountdown(MaaProcessor processor, JObject config, JObject overrides, string due,
        bool deferUntilCleanup = false, string expectedJobId = null)
    {
        ArmAt(processor, config, overrides, DateTimeOffset.Parse(due), true, deferUntilCleanup, expectedJobId);
    }
    private readonly string session = Guid.NewGuid().ToString("N");
    private readonly HashSet<string> working = new HashSet<string>();
    private readonly Dictionary<string, string> busyLogged = new Dictionary<string, string>();
    private readonly Dictionary<string, CancellationTokenSource> operations = new Dictionary<string, CancellationTokenSource>();
    private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
    private bool disposed;
    private const string PrepareForQueueKey = "TKFMaa.Emulator.PrepareForQueue";
    private const string AutoStartForQueueKey = "TKFMaa.Emulator.AutoStartForQueue";
    private readonly Func<MaaProcessor, string, CancellationToken, Action, Task> prepareForQueue;
    private readonly Func<MaaProcessor, bool> autoStartForQueue;
    private const string AutoStart = DispatchDevice.AutoStartOption;
    private const string AutoClose = "定时任务执行完毕后关闭模拟器";
    private const string Dispatch = "自动最速派遣";
    private const string DispatchEntry = "DailyDispatchStart";
    private const string Daily = "定时执行所有日常任务";
    private static readonly string[] DailySlots = { "日常执行时间", "第二次日常执行时间", "第三次日常执行时间" };
    private const string AccountSwitchEntry = "AccountSwitchStart";
    private const string GuildRewardEntry = "DailyGuildRewardStart";

    private const string DailyScope = "定时任务执行范围";
    private const string ScheduledGuildKey = "TKFMaa.Dispatch.Schedule.GuildIncluded";

    // Filter the live rows, never the interface defaults. Account switching is always opt-in.
    private static bool IncludedInDailyRun(DragItemViewModel task, bool checkedOnly) =>
        task.IsChecked || (!checkedOnly && task.InterfaceItem?.Entry != AccountSwitchEntry);

    private const string DailyPolicy = "TkfmDailyQueuePolicy";
    private const string LastDailyMinute = "TkfmLastDailyMinute";
    private readonly Dictionary<string, (DateTime Date, bool NativeTimer)> pendingDaily = new();
    private readonly Dictionary<DockPanel, IDisposable> hiddenTimerRows = new();
    private DispatcherTimer nativeTimer;
    private EventHandler nativeTimerHandler;
    private Action<TimerModel.TimerProperties, DateTime> triggerNativeTimer;
    private readonly Dictionary<string, (MaaProcessor Owner, bool Guild, Action Finish)> dailyRuns = new();
    private readonly Func<MaaProcessor, bool?> scheduledGuild;
    private readonly HashSet<string> migratedTimers = new HashSet<string>();
    private readonly HashSet<string> invalidTimes = new HashSet<string>();
    private readonly Dictionary<StackPanel, EmulatorLaunchPanel> testPanels = new();
    private readonly Dictionary<ToggleSwitch, EventHandler<RoutedEventArgs>> dispatchToggles = new();
    private readonly Dictionary<Grid, (DockPanel Host, TextBlock Title, Border Clock)> dispatchClocks = new();
    private readonly HashSet<Button> dispatchCancelButtons = new();
    private readonly Dictionary<StackPanel, TextBlock> dispatchSettingsTimes = new();
    private readonly Dictionary<ComboBox, (string Text, IDisposable Placeholder, IDisposable Tip)> controllerLabels = new();
    private const string DispatchTimePrefix = "下次派遣时间：";
    private static readonly Regex DispatchStatusLine = new Regex($"(?m)^{DispatchTimePrefix}[^\r\n]*");
    private readonly HashSet<DragItemViewModel> startupTasks = new HashSet<DragItemViewModel>();
    private readonly Dictionary<CheckBox, (IDisposable Enabled, IDisposable Template)> startupCheckboxes = new();
    private static readonly FuncControlTemplate<CheckBox> LockedStartupTemplate = new((_, _) => new Border
    {
        Width = 16,
        Height = 16,
        CornerRadius = new CornerRadius(3),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(Color.FromRgb(112, 112, 112)),
        Child = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M 1,5 L 4,8 L 10,2"),
            Stroke = Brushes.White,
            StrokeThickness = 1.8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        }
    });

    internal static bool HasActiveAccount(MaaProcessor processor) =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.ActiveAccount") as Func<MaaProcessor, string>)?.Invoke(processor) != null;

    private static bool AccountSwitchSelected(MaaProcessor processor) =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.IsSelected") as Func<MaaProcessor, bool>)?.Invoke(processor) == true;

    internal static bool AutoDispatchEnabled(MaaProcessor processor) =>
        !HasActiveAccount(processor) && !AccountSwitchSelected(processor) && Enabled(processor, Dispatch);

    private static DragItemViewModel DispatchTask(MaaProcessor processor) =>
        processor.ViewModel?.TaskItemViewModels.FirstOrDefault(row => row.InterfaceItem?.Entry == DispatchEntry);

    private static MaaInterface.MaaInterfaceSelectOption Option(MaaProcessor processor, string name)
    {
        var task = name == Dispatch ? DispatchTask(processor) : processor.ViewModel?.TaskItemViewModels
            .FirstOrDefault(row => row.InterfaceItem?.Entry == "GameLoginStart");
        return task?.InterfaceItem?.Option?.FirstOrDefault(option => option.Name == name);
    }

    private static bool Enabled(MaaProcessor processor, string name) => Option(processor, name)?.Index == 0;

    private static IEnumerable<string> DailyTimes(MaaProcessor processor)
    {
        var slots = Option(processor, Daily)?.SubOptions;
        foreach (string name in DailySlots)
        {
            var data = slots?.FirstOrDefault(slot => slot.Name == name)?.Data;
            string time = data != null && data.TryGetValue("时间", out var value)
                ? value?.Trim() ?? "" : name == DailySlots[0] ? "17:30" : "";
            if (time.Length != 0) yield return time;
        }
    }

    internal DispatchClock()
    {
        prepareForQueue = async (processor, label, token, startQueue) =>
        {
            if (!working.Add(processor.InstanceId)) throw new InvalidOperationException("当前配置正在准备模拟器");
            try
            {
                var device = DispatchDevice.Snapshot(processor);
                if (SharedBusy(processor, device)) throw new InvalidOperationException("设备正在执行其他任务");
                await PrepareDevice(processor, device, token, label);
                if (disposed || processor.IsClosed || processor.IsConnecting || Busy(processor) || SharedBusy(processor, device))
                    throw new InvalidOperationException("助手或设备正在处理其他任务");
                token.ThrowIfCancellationRequested();
                DispatchDevice.RebindSavedDevice(processor, device, updateSelection: true);
                bool explicitTarget = device["manager"] != null;
                if (explicitTarget) SuspendDailyPolicy(processor);
                try { startQueue(); }
                catch
                {
                    if (explicitTarget) RestoreDailyPolicy(processor);
                    throw;
                }
            }
            finally { working.Remove(processor.InstanceId); }
        };
        autoStartForQueue = processor => DispatchDevice.AutoStartEnabled(processor) || DispatchDevice.HasExplicitTarget(processor);
        // Guild entry can run under the switch-account row. Use the same queue snapshot in both cases.
        scheduledGuild = processor => !disposed && dailyRuns.TryGetValue(processor.InstanceId, out var run)
            && ReferenceEquals(run.Owner, processor) ? run.Guild : (bool?)null;
        AppDomain.CurrentDomain.SetData(ScheduledGuildKey, scheduledGuild);
        AppDomain.CurrentDomain.SetData(PrepareForQueueKey, prepareForQueue);
        AppDomain.CurrentDomain.SetData(AutoStartForQueueKey, autoStartForQueue);
        AppDomain.CurrentDomain.SetData("TKFMaa.Dispatch.Schedule.IsBusy",
            (Func<bool>)(() => !disposed && (working.Count > 0 || dailyRuns.Count > 0)));
        Dispatcher.UIThread.Post(() =>
        {
            if (disposed) return;
            AttachNativeTimer();
            timer.Tick += Tick;
            timer.Start();
        });
    }

    internal JObject Read(MaaProcessor processor)
    {
        lock (sync)
        {
            string raw = processor.InstanceConfiguration.GetValue(Setting, "");
            return string.IsNullOrWhiteSpace(raw) ? null : JObject.Parse(raw);
        }
    }

    private void Save(MaaProcessor processor, JObject job) =>
        processor.InstanceConfiguration.SetValue(Setting, job.ToString(Formatting.None));

    internal void Change(MaaProcessor processor, string id, Action<JObject> change)
    {
        lock (sync)
        {
            var current = Read(processor);
            if (current == null || (string)current["id"] != id) return;
            change(current);
            Save(processor, current);
        }
    }

    private void ArmAt(MaaProcessor processor, JObject config, JObject overrides, DateTimeOffset due, bool countdown,
        bool deferUntilCleanup = false, string expectedJobId = null)
    {
        bool calculatedOnly = countdown && !AutoDispatchEnabled(processor);
        var job = new JObject
        {
            ["id"] = Guid.NewGuid().ToString("N"), ["session"] = session,
            ["state"] = calculatedOnly ? "calculated" : "pending",
            ["due"] = due.ToString("O"), ["from_countdown"] = countdown,
            ["config"] = config.DeepClone(), ["overrides"] = overrides.DeepClone(),
            ["handled"] = calculatedOnly
        };
        if (!calculatedOnly) job.Merge(DispatchDevice.Snapshot(processor));
        bool deferred = false;
        lock (sync)
        {
            var old = Read(processor);
            if (expectedJobId != null && (string)old?["id"] != expectedJobId) return;
            string state = (string)old?["state"];
            if (state is "launching" or "queued" or "running")
                throw new InvalidOperationException("已有定时派遣正在启动或执行，请先停止当前任务");
            if ((state is "succeeded" or "failed" or "cancelled") && (bool?)old["handled"] != true)
            {
                if (!deferUntilCleanup)
                    throw new InvalidOperationException("上一轮正在收尾，请稍后重新预约");
                old["next_reservation"] = job;
                Save(processor, old);
                deferred = true;
            }
            else
            {
                if ((bool?)old?["policy_saved"] == true)
                    throw new InvalidOperationException("上一轮正在收尾，请稍后重新预约");
                Save(processor, job);
            }
        }
        if (deferred)
        {
            string time = due.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            processor.AddLog("[智能派遣] 已保存下次派遣时间 " + time + "，上一轮收尾后生效。", changeColor: false);
        }
        else LogReservation(processor, job);
    }

    private static void LogReservation(MaaProcessor processor, JObject job)
    {
        string time = DateTimeOffset.Parse((string)job["due"]).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        if ((string)job["state"] == "calculated")
        {
            processor.AddLog("[智能派遣] 已计算下次派遣时间 " + time + "。开启自动最速派遣后才会执行。", changeColor: false);
            return;
        }
        processor.AddLog(((bool?)job["from_countdown"] == true ? "[智能派遣] 已根据最长倒计时预约 " : "[自动最速派遣] 已登记首次派遣 ")
            + time + "（电脑本地时间）。到点后设备空闲时执行，可在「每日派遣」设置中取消自动派遣。", changeColor: false);
    }

    private JObject RestoreMissedReservation(MaaProcessor processor, JObject job)
    {
        if ((string)job?["state"] != "missed" || !AutoDispatchEnabled(processor)
            || !DateTimeOffset.TryParse((string)job["due"], out _)) return job;

        JObject current;
        lock (sync)
        {
            current = Read(processor);
            if ((string)current?["state"] != "missed" || (string)current["id"] != (string)job["id"])
                return current;
            current["state"] = "pending";
            current["handled"] = false;
            Save(processor, current);
        }
        processor.AddLog("[定时派遣] 已恢复旧版标记为错过的预约，设备空闲后执行。", changeColor: false);
        return current;
    }

    private static bool Busy(MaaProcessor processor) =>
        (bool?)processor.GetType().GetProperty("IsTaskRunActive")?.GetValue(processor) == true
        || processor.ViewModel?.IsRunning == true || processor.ViewModel?.ToggleEnable == false
        || processor.MaaTasker?.IsRunning == true;

    private bool SharedBusy(MaaProcessor owner, JObject job) => MaaProcessor.Processors.ToArray().Any(p =>
        !ReferenceEquals(p, owner) && (Busy(p) || p.IsConnecting || working.Contains(p.InstanceId))
        && DispatchDevice.SharesTarget(p, job));

    private void Tick(object sender, EventArgs args)
    {
        if (disposed) return;
        var processors = MaaProcessor.Processors.ToArray();
        if (!TaskListBusy()) LockStartupSelection(processors);
        foreach (var processor in processors)
        {
            try
            {
                PollSharedAdb(processor);
                if (CanEditEmulator(processor)) DispatchDevice.SaveControllerChoice(processor);
                if (!Busy(processor)) MigrateDailyTimers(processor);
                if (dailyRuns.TryGetValue(processor.InstanceId, out var dailyRun) && !Busy(processor))
                {
                    dailyRun.Finish();
                    continue;
                }
                if (!working.Contains(processor.InstanceId) && !Busy(processor)) RestoreDailyPolicy(processor);
                var job = RestoreMissedReservation(processor, Read(processor));
                MaybeSchedule(processor);
                if (job == null) continue;
                string id = (string)job["id"];
                if ((string)job["session"] != session)
                {
                    string state = (string)job["state"];
                    // Pending reservations carry over to the new session even when already due.
                    if (state is "launching" or "queued" or "running")
                    {
                        Change(processor, id, j => { j["state"] = "failed"; j["result"] = "上次执行被中断，不自动重试"; });
                        processor.AddLog("[定时派遣] 上次执行被中断，已停止预约，请检查派遣状态。", "OrangeRed");
                    }
                    Change(processor, id, j => j["session"] = session);
                    job = Read(processor);
                }
                if (working.Contains(processor.InstanceId)) continue;
                if ((string)job["state"] == "pending")
                {
                    var autoDispatch = Option(processor, Dispatch);
                    if (autoDispatch == null) continue;
                    if (!AutoDispatchEnabled(processor))
                    {
                        Change(processor, id, j =>
                        {
                            j["state"] = (bool?)j["from_countdown"] == true ? "calculated" : "cancelled";
                            j["handled"] = true;
                        });
                        continue;
                    }
                    if (DateTimeOffset.Parse((string)job["due"]) > DateTimeOffset.Now) continue;
                    if (processor.IsConnecting || Busy(processor) || SharedBusy(processor, job))
                    {
                        if (!busyLogged.TryGetValue(processor.InstanceId, out var last) || last != id)
                        {
                            busyLogged[processor.InstanceId] = id;
                            processor.AddLog("[定时派遣] 已到预约时间，等待当前设备任务空闲。", changeColor: false);
                        }
                        continue;
                    }
                    working.Add(processor.InstanceId);
                    _ = Launch(processor, job);
                }
                else if (new[] { "queued", "running" }.Contains((string)job["state"]) && !Busy(processor))
                {
                    Change(processor, id, j => { j["state"] = "failed"; j["result"] = "连接失败或队列被停止，未完成派遣"; });
                    processor.AddLog("[定时派遣] 连接失败或队列被停止，预约已结束，保留现场。", "OrangeRed");
                }
                else if ((bool?)job["handled"] != true && new[] { "succeeded", "failed", "cancelled" }.Contains((string)job["state"]) && !Busy(processor))
                {
                    working.Add(processor.InstanceId);
                    _ = Finish(processor, job);
                }
            }
            catch (Exception ex) { LoggerHelper.Error("TKFMaa 派遣调度：" + ex.Message); }
        }
        RefreshControllerLabels();
        HideNativeConfigChoice();
        if (TaskListBusy()) return;
        RefreshDispatchUi();
        InstallLaunchTest();
    }

    private void LockStartupSelection(IEnumerable<MaaProcessor> processors)
    {
        var currentTasks = processors.Where(processor => processor.ViewModel != null)
            .SelectMany(processor => processor.ViewModel.TaskItemViewModels)
            .Where(task => task.InterfaceItem?.Entry == "GameLoginStart").ToHashSet();
        foreach (var task in startupTasks.Where(task => !currentTasks.Contains(task)).ToArray())
        {
            task.PropertyChanged -= KeepStartupChecked;
            startupTasks.Remove(task);
        }
        foreach (var task in currentTasks)
        {
            if (startupTasks.Add(task)) task.PropertyChanged += KeepStartupChecked;
            if (task.IsCheckedWithNull != true) task.IsChecked = true;
        }

        var currentCheckboxes = Instances.TopLevel?.GetVisualDescendants().OfType<TaskQueueView>()
            .SelectMany(view => view.GetVisualDescendants().OfType<CheckBox>())
            .Where(box => box.DataContext is DragItemViewModel task && startupTasks.Contains(task))
            .ToHashSet() ?? new HashSet<CheckBox>();
        foreach (var box in startupCheckboxes.Keys.Where(box => !currentCheckboxes.Contains(box)).ToArray())
            ReleaseStartupCheckbox(box);
        foreach (var box in currentCheckboxes)
        {
            if (startupCheckboxes.ContainsKey(box)) continue;
            var enabled = box.SetValue(Control.IsEnabledProperty, false, BindingPriority.Animation);
            var template = box.SetValue(TemplatedControl.TemplateProperty, LockedStartupTemplate, BindingPriority.Animation);
            startupCheckboxes.Add(box, (enabled, template));
        }
    }

    private void ReleaseStartupCheckbox(CheckBox box)
    {
        var (enabled, template) = startupCheckboxes[box];
        template?.Dispose();
        enabled?.Dispose();
        startupCheckboxes.Remove(box);
    }

    private static void KeepStartupChecked(object sender, PropertyChangedEventArgs args)
    {
        // Select None changes the row model directly, without clicking its checkbox.
        if (args.PropertyName == nameof(DragItemViewModel.IsCheckedWithNull)
            && sender is DragItemViewModel task && task.IsCheckedWithNull != true)
            task.IsChecked = true;
    }

    private void MigrateDailyTimers(MaaProcessor processor)
    {
        const string key = "TkfmSchedulePanelV1";
        var daily = Option(processor, Daily);
        if (daily == null || !migratedTimers.Add(processor.InstanceId)
            || processor.InstanceConfiguration.GetValue(key, false)) return;
        var timers = TimerModel.Instance.Timers.Where(t => t.IsOn && t.TimerConfig == processor.InstanceId
            && t.TimerAction == TimerActionType.StartTask && t.ScheduleConfig.ScheduleType == TimerScheduleType.Daily).ToArray();
        if (timers.Length > 0)
        {
            daily.Index = 0;
            var times = timers.Select(t => t.Time.ToString(@"hh\:mm")).Distinct().OrderBy(time => time).ToArray();
            daily.SubOptions = times.Take(DailySlots.Length).Select((time, i) => new MaaInterface.MaaInterfaceSelectOption
            {
                Name = DailySlots[i], Index = 0, Data = new Dictionary<string, string> { ["时间"] = time }
            }).ToList();
            if (times.Length > DailySlots.Length)
                processor.AddLog("[定时日常] 原生每日定时超过三次，已迁入前三个时间，其余保留为停用。", "OrangeRed");
            var last = timers.Where(timer => timer.LastTriggered.HasValue).Select(timer => timer.LastTriggered.Value).DefaultIfEmpty().Max();
            processor.InstanceConfiguration.SetValue(LastDailyMinute, last.ToString("yyyyMMddHHmm"));
            processor.InstanceConfiguration.SetValue(ConfigurationKeys.TaskItems,
                processor.ViewModel.TaskItemViewModels.Where(t => !t.IsResourceOptionItem).Select(t => t.InterfaceItem).ToList());
            foreach (var timer in timers) timer.IsOn = false;
        }
        processor.InstanceConfiguration.SetValue(key, true);
    }

    private void AttachNativeTimer()
    {
        // MFA 2.16.2 uses the same Tick for starting and stopping. Keep the native stop action,
        // and send scheduled starts to the same queue builder as the daily panel.
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var model = TimerModel.Instance;
            var dispatcher = (DispatcherTimer)typeof(TimerModel).GetField("_dispatcherTimer", flags).GetValue(model);
            var onTick = (EventHandler)typeof(TimerModel).GetMethod("CheckTimerElapsed", flags)
                .CreateDelegate(typeof(EventHandler), model);
            var trigger = (Action<TimerModel.TimerProperties, DateTime>)typeof(TimerModel).GetMethod("TriggerTimer", flags)
                .CreateDelegate(typeof(Action<TimerModel.TimerProperties, DateTime>), model);
            model.CustomConfig = false;
            triggerNativeTimer = trigger;
            dispatcher.Tick -= onTick;
            dispatcher.Tick += NativeTimerTick;
            nativeTimer = dispatcher;
            nativeTimerHandler = onTick;
        }
        catch (Exception ex) { LoggerHelper.Error("TKFMaa 定时入口：" + ex.GetBaseException().Message); }
    }

    private void NativeTimerTick(object sender, EventArgs args)
    {
        if (disposed) return;
        var now = DateTime.Now;
        var model = TimerModel.Instance;
        foreach (var item in model.Timers.ToArray())
        {
            if (!item.IsOn || item.Time.Hours != now.Hour || item.Time.Minutes != now.Minute
                || !item.ScheduleConfig.ShouldTrigger(now)
                || (item.LastTriggered is DateTime last && last.Date == now.Date
                    && last.Hour == now.Hour && last.Minute == now.Minute)) continue;
            try
            {
                if (item.TimerAction == TimerActionType.StopTask)
                {
                    triggerNativeTimer(item, now);
                    continue;
                }
                item.LastTriggered = now;
                var manager = MaaProcessorManager.Instance;
                if (GlobalConfiguration.GetValue(ConfigurationKeys.GlobalStartEnabled, bool.FalseString) == bool.TrueString)
                {
                    foreach (var instance in manager.GetAllInstanceIdsAndNames())
                    {
                        manager.EnsureInstanceLoaded(instance.Id);
                        var processor = manager.GetViewModel(instance.Id)?.Processor;
                        if (processor?.InstanceConfiguration.GetValue(ConfigurationKeys.IncludeInGlobalStart, true) == true)
                            QueueDaily(processor, now, fromNativeTimer: true);
                    }
                    _ = StartNativeExtraPrograms();
                }
                else if (manager.Current is MaaProcessor current && QueueDaily(current, now, fromNativeTimer: true)
                    && model.ForceScheduledStart && current.ViewModel?.IsRunning == true)
                {
                    current.ViewModel.StopTask();
                }
            }
            catch (Exception ex) { LoggerHelper.Error("TKFMaa 定时入口：" + ex.GetBaseException().Message); }
        }
    }

    private static async Task StartNativeExtraPrograms()
    {
        // Reuse the extra startup actions of the native global-start setting.
        try
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var manager = typeof(MaaProcessor).Assembly.GetType("MFAAvalonia.Extensions.GlobalStartManager", true);
            var items = (System.Collections.IEnumerable)manager.GetMethod("DiscoverExtraLaunchItems", flags).Invoke(null, null);
            var launch = manager.GetMethod("StartExtraLaunchItem", flags);
            await Task.WhenAll(items.Cast<object>().Select(item => (Task)launch.Invoke(null, new[] { item })));
        }
        catch (Exception ex) { LoggerHelper.Error("TKFMaa 定时额外启动：" + ex.GetBaseException().Message); }
    }

    private void HideNativeConfigChoice()
    {
        if (nativeTimer == null) return;
        string title = LanguageHelper.GetLocalizedString(LangKeys.TimerCustomConfig);
        var rows = Instances.TopLevel?.GetVisualDescendants().OfType<TimerSettingsUserControl>()
            .SelectMany(view => view.GetVisualDescendants().OfType<TextBlock>()).Where(text => text.Text == title)
            .Select(text => text.GetVisualAncestors().OfType<DockPanel>().FirstOrDefault())
            .Where(row => row != null).ToHashSet() ?? new HashSet<DockPanel>();
        foreach (var row in hiddenTimerRows.Keys.Where(row => !rows.Contains(row)).ToArray())
        {
            hiddenTimerRows[row].Dispose();
            hiddenTimerRows.Remove(row);
        }
        foreach (var row in rows)
            if (!hiddenTimerRows.ContainsKey(row))
                hiddenTimerRows[row] = row.SetValue(Visual.IsVisibleProperty, false, BindingPriority.Animation);
    }

    private bool QueueDaily(MaaProcessor processor, DateTime now, bool fromNativeTimer = false)
    {
        if (processor.IsClosed) return false;
        string minute = now.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
        if (processor.InstanceConfiguration.GetValue(LastDailyMinute, "") == minute)
        {
            if (fromNativeTimer && pendingDaily.TryGetValue(processor.InstanceId, out var pending) && pending.Date == now.Date)
                pendingDaily[processor.InstanceId] = (now.Date, true);
            return false;
        }
        processor.InstanceConfiguration.SetValue(LastDailyMinute, minute);
        bool hasNativeRequest = pendingDaily.TryGetValue(processor.InstanceId, out var previous)
            && previous.Date == now.Date && previous.NativeTimer;
        pendingDaily[processor.InstanceId] = (now.Date, fromNativeTimer || hasNativeRequest);
        return true;
    }

    private void MaybeSchedule(MaaProcessor processor)
    {
        var now = DateTime.Now;
        string id = processor.InstanceId;
        bool dailyEnabled = Enabled(processor, Daily);
        if (dailyEnabled)
        {
            string hhmm = now.ToString("HH:mm", CultureInfo.InvariantCulture);
            var times = DailyTimes(processor).Distinct().ToArray();
            if (times.Any(time => !DateTime.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _)))
            {
                if (invalidTimes.Add(id)) processor.AddLog("[定时日常] 已忽略格式错误的时间，每行请填一个 HH:mm 或留空。", "OrangeRed");
            }
            else invalidTimes.Remove(id);
            if (times.Contains(hhmm)) QueueDaily(processor, now);
        }
        if (!pendingDaily.TryGetValue(id, out var triggered)) return;
        if (triggered.Date != now.Date || (!triggered.NativeTimer && !dailyEnabled))
        {
            pendingDaily.Remove(id);
            return;
        }
        if (working.Contains(id) || Busy(processor) || processor.IsConnecting) return;
        var dispatch = Read(processor);
        if ((string)dispatch?["state"] == "pending" && AutoDispatchEnabled(processor)
            && DateTimeOffset.Parse((string)dispatch["due"]) <= DateTimeOffset.Now) return;
        pendingDaily.Remove(id);
        var device = DispatchDevice.Snapshot(processor);
        if (SharedBusy(processor, device)) { pendingDaily[id] = triggered; return; }
        working.Add(id);
        _ = LaunchDaily(processor, device, triggered.NativeTimer);
    }

    private async Task LaunchDaily(MaaProcessor processor, JObject device, bool fromNativeTimer)
    {
        const string label = "[定时日常] ";
        using var cancellation = new CancellationTokenSource();
        operations[processor.InstanceId] = cancellation;
        bool queued = false;
        try
        {
            await PrepareDevice(processor, device, cancellation.Token, label);
            if (disposed || processor.IsClosed || (!fromNativeTimer && !Enabled(processor, Daily))) return;
            if (Busy(processor) || SharedBusy(processor, device))
                throw new InvalidOperationException("设备正在执行其他任务");
            DispatchDevice.RebindSavedDevice(processor, device);
            var vm = processor.ViewModel;
            var controller = vm.GetCurrentControllerName();
            // Queue construction precedes GameLoginStart, so read the instance option here.
            // Missing in old profiles: index 0 is the same default as a new profile.
            bool checkedOnly = Option(processor, DailyScope)?.Index == 1;
            var tasks = vm.TaskItemViewModels.Where(task => !task.IsResourceOptionItem
                && task.SupportsResource(vm.CurrentResource) && task.SupportsController(controller)
                && IncludedInDailyRun(task, checkedOnly)).ToList();
            if (tasks.Count == 0) throw new InvalidOperationException("当前配置没有可执行的日常任务");
            bool switchAccounts = tasks.Any(task => task.InterfaceItem?.Entry == AccountSwitchEntry);
            var baseline = tasks.Select(task => task.RunId).ToArray();
            processor.SetTasker();
            SuspendDailyPolicy(processor);
            try
            {
                bool guild = tasks.Any(task => task.InterfaceItem?.Entry == GuildRewardEntry);
                string scope = checkedOnly ? "按当前勾选的配置执行" : "执行所有任务";
                processor.AddLog(label + $"{scope}，共 {tasks.Count} 项。" + (switchAccounts ? "按切换账号流程执行日常。" : "按普通流程执行日常。")
                    + (guild ? "领取协会奖励按账号和周末设置执行。" : "本轮未安排领取协会奖励。"), changeColor: false);
                dailyRuns[processor.InstanceId] = (processor, guild, () =>
                {
                    dailyRuns.Remove(processor.InstanceId);
                    RestoreDailyPolicy(processor);
                    bool succeeded = !tasks.Where((task, index) => task.RunId == baseline[index]
                        || (task.RunState != TaskRunState.Succeeded && !IsPolicySkip(task))).Any();
                    _ = FinishDaily(processor, device, succeeded);
                });
                // The snapshot already applied the scope. Do not mutate or re-filter the live checkboxes.
                processor.Start(tasks, ignoreCheckedState: true);
                queued = true;
            }
            catch
            {
                dailyRuns.Remove(processor.InstanceId);
                RestoreDailyPolicy(processor);
                throw;
            }
        }
        catch (Exception ex) { if (!disposed) processor.AddLog(label + ex.Message, "OrangeRed"); }
        finally
        {
            operations.Remove(processor.InstanceId);
            if (!queued) working.Remove(processor.InstanceId);
        }
    }

    private static bool IsPolicySkip(DragItemViewModel task)
    {
        if (task.RunState != TaskRunState.Skipped) return false;
        string key = task.InterfaceItem?.Entry == GuildRewardEntry
            ? "TKFMaa.DailyCompletion.GuildSkipped" : "TKFMaa.AccountSwitch.DailySkipped";
        return (AppDomain.CurrentDomain.GetData(key) as Func<DragItemViewModel, bool>)?.Invoke(task) == true;
    }

    private async Task FinishDaily(MaaProcessor processor, JObject device, bool succeeded)
    {
        try
        {
            if (!succeeded)
                processor.AddLog("[定时日常] 队列未全部成功，保留模拟器现场。", changeColor: false);
            if (succeeded && Enabled(processor, AutoClose) && !SharedBusy(processor, device))
                await CloseEmulator(processor, device, "[定时日常] ");
        }
        catch (Exception ex) { processor.AddLog("[定时日常] 模拟器关闭失败：" + ex.Message, "OrangeRed"); }
        finally { working.Remove(processor.InstanceId); }
    }

    private static void SuspendDailyPolicy(MaaProcessor processor)
    {
        var config = processor.InstanceConfiguration;
        var saved = new JObject
        {
            ["retry"] = config.GetValue(ConfigurationKeys.RetryOnDisconnected, false),
            ["detect"] = config.GetValue("AutoDetectOnConnectionFailed", true),
            ["before"] = config.GetValue("BeforeTask", "None"),
            ["after"] = config.GetValue("AfterTask", "None")
        };
        config.SetValue(DailyPolicy, saved.ToString(Formatting.None));
        config.SetValue(ConfigurationKeys.RetryOnDisconnected, false);
        config.SetValue("AutoDetectOnConnectionFailed", false);
        config.SetValue("BeforeTask", "None");
        config.SetValue("AfterTask", "None");
    }

    private static void RestoreDailyPolicy(MaaProcessor processor)
    {
        var config = processor.InstanceConfiguration;
        string raw = config.GetValue(DailyPolicy, "");
        if (string.IsNullOrWhiteSpace(raw)) return;
        var saved = JObject.Parse(raw);
        config.SetValue(ConfigurationKeys.RetryOnDisconnected, (bool)saved["retry"]);
        config.SetValue("AutoDetectOnConnectionFailed", (bool)saved["detect"]);
        config.SetValue("BeforeTask", (string)saved["before"]);
        config.SetValue("AfterTask", (string)saved["after"]);
        config.RemoveValue(DailyPolicy);
    }

    private async Task PrepareDevice(MaaProcessor processor, JObject device, CancellationToken token, string label)
    {
        await DispatchDevice.Prepare(processor, device, Enabled(processor, AutoStart), token, label, () => SharedBusy(processor, device));
    }

    private void RefreshDispatchUi()
    {
        var views = Instances.TopLevel?.GetVisualDescendants().OfType<TaskQueueView>().ToArray()
            ?? Array.Empty<TaskQueueView>();
        var shownClocks = new HashSet<Grid>();
        var shownButtons = new HashSet<Button>();
        var shownToggles = new HashSet<ToggleSwitch>();
        var shownSettings = new HashSet<StackPanel>();
        foreach (var view in views)
        {
            if (view.DataContext is not TaskQueueViewModel vm) continue;
            var processor = vm.Processor;
            var task = DispatchTask(processor);
            bool enabled = AutoDispatchEnabled(processor);
            if (task == null) continue;
            string nextDispatch = NextDispatchText(processor);

            if (enabled)
            {
                foreach (var row in view.GetVisualDescendants().OfType<Grid>()
                    .Where(grid => grid.Name == "ListGrid" && ReferenceEquals(grid.DataContext, task)).ToArray())
                {
                    var titleGrid = row.Children.OfType<Grid>().FirstOrDefault(grid => Grid.GetColumn(grid) == 1);
                    if (titleGrid != null && ShowDispatchClock(titleGrid, nextDispatch))
                        shownClocks.Add(titleGrid);
                }
            }

            var options = view.FindControl<StackPanel>("CommonOptionSettings");
            var toggle = task.EnableSetting ? options?.GetVisualDescendants().OfType<ToggleSwitch>()
                .FirstOrDefault(item => item.Tag as string == Dispatch) : null;
            if (options != null && toggle != null)
            {
                shownSettings.Add(options);
                ShowDispatchSettingsTime(options, nextDispatch);
                shownToggles.Add(toggle);
                if (!dispatchToggles.ContainsKey(toggle))
                {
                    EventHandler<RoutedEventArgs> changed = (_, __) =>
                    {
                        if (disposed || !ReferenceEquals(view.DataContext, vm) || !task.EnableSetting) return;
                        if (toggle.IsChecked == true) QueueFirstDispatch(processor);
                        else CancelAutomaticDispatch(processor);
                        RefreshDispatchUi();
                    };
                    toggle.IsCheckedChanged += changed;
                    dispatchToggles.Add(toggle, changed);
                }
                if (enabled)
                {
                    var button = options.Children.OfType<Button>().FirstOrDefault(dispatchCancelButtons.Contains);
                    if (button == null)
                    {
                        button = new Button
                        {
                            Content = "点击能够取消掉每日派遣",
                            Margin = new Thickness(0, 6, 0, 4),
                            HorizontalAlignment = HorizontalAlignment.Left
                        };
                        button.Click += (_, __) =>
                        {
                            if (!disposed && ReferenceEquals(view.DataContext, vm) && task.EnableSetting)
                                toggle.IsChecked = false; // Reuse native option storage and the switch handler.
                        };
                        options.Children.Add(button);
                        dispatchCancelButtons.Add(button);
                    }
                    shownButtons.Add(button);
                }
            }
            RefreshDispatchIntroduction(view, processor);
        }
        foreach (var grid in dispatchClocks.Keys.Where(grid => !shownClocks.Contains(grid)).ToArray())
            HideDispatchClock(grid);
        foreach (var button in dispatchCancelButtons.Where(button => !shownButtons.Contains(button)).ToArray())
            RemoveDispatchCancelButton(button);
        foreach (var options in dispatchSettingsTimes.Keys.Where(options => !shownSettings.Contains(options)).ToArray())
            RemoveDispatchSettingsTime(options);
        foreach (var toggle in dispatchToggles.Keys.Where(toggle => !shownToggles.Contains(toggle)).ToArray())
            UnbindDispatchToggle(toggle);
    }

    private void ShowDispatchSettingsTime(StackPanel options, string nextDispatch)
    {
        if (!dispatchSettingsTimes.TryGetValue(options, out var label))
        {
            label = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6) };
            dispatchSettingsTimes.Add(options, label);
        }
        if (label.Text != nextDispatch) label.Text = nextDispatch;
        if (!options.Children.Contains(label)) options.Children.Insert(0, label);
    }

    private void RemoveDispatchSettingsTime(StackPanel options)
    {
        if (dispatchSettingsTimes.Remove(options, out var label)) options.Children.Remove(label);
    }

    private void CancelAutomaticDispatch(MaaProcessor processor)
    {
        var job = Read(processor);
        string state = (string)job?["state"];
        if (state is "pending" or "launching")
        {
            Change(processor, (string)job["id"], current =>
            {
                current["state"] = state == "pending" && (bool?)current["from_countdown"] == true
                    ? "calculated" : "cancelled";
                current["handled"] = true;
            });
            if (state == "launching" && operations.TryGetValue(processor.InstanceId, out var operation))
                operation.Cancel();
        }
        processor.AddLog("[定时派遣] 已关闭自动最速派遣。", changeColor: false);
    }

    private bool ShowDispatchClock(Grid grid, string tooltip)
    {
        if (!dispatchClocks.TryGetValue(grid, out var decoration))
        {
            var title = grid.Children.OfType<TextBlock>().FirstOrDefault(text => Grid.GetColumn(text) == 1);
            if (title == null) return false;
            var clockFace = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse("M 6,1 A 5,5 0 1 1 6,11 A 5,5 0 1 1 6,1 M 6,3 L 6,6 L 8,7"),
                StrokeThickness = 1.2,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            clockFace.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty,
                new Binding(nameof(TextBlock.Foreground)) { Source = title });
            var clock = new Border
            {
                Background = Brushes.Transparent, Child = clockFace,
                Width = 16, Height = 16, Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var host = new DockPanel
            {
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                LastChildFill = true
            };
            DockPanel.SetDock(clock, Dock.Right);
            Grid.SetColumn(host, 1);
            grid.Children.Remove(title);
            host.Children.Add(clock);
            host.Children.Add(title);
            grid.Children.Add(host);
            decoration = (host, title, clock);
            dispatchClocks.Add(grid, decoration);
        }
        if (!Equals(ToolTip.GetTip(decoration.Clock), tooltip)) ToolTip.SetTip(decoration.Clock, tooltip);
        return true;
    }

    private void HideDispatchClock(Grid grid)
    {
        var (host, title, _) = dispatchClocks[grid];
        host.Children.Remove(title);
        grid.Children.Remove(host);
        grid.Children.Add(title);
        dispatchClocks.Remove(grid);
    }

    private void RemoveDispatchCancelButton(Button button)
    {
        if (button.Parent is Panel parent) parent.Children.Remove(button);
        dispatchCancelButtons.Remove(button);
    }

    private void UnbindDispatchToggle(ToggleSwitch toggle)
    {
        toggle.IsCheckedChanged -= dispatchToggles[toggle];
        dispatchToggles.Remove(toggle);
    }

    private void RefreshDispatchIntroduction(TaskQueueView view, MaaProcessor processor)
    {
        // The native view restores the selected task's Markdown on selection or resource reload.
        var introduction = view.FindControl<MarkdownScrollViewer>("Introduction");
        string markdown = introduction?.Markdown;
        if (string.IsNullOrEmpty(markdown)) return;
        var line = DispatchStatusLine.Match(markdown);
        if (!line.Success) return;
        string next = NextDispatchText(processor);
        if (line.Value != next)
            introduction.Markdown = markdown.Substring(0, line.Index) + next + markdown.Substring(line.Index + line.Length);
    }

    private void QueueFirstDispatch(MaaProcessor processor)
    {
        if (!AutoDispatchEnabled(processor)) return;
        try
        {
            var job = RestoreMissedReservation(processor, Read(processor));
            var state = (string)job?["state"];
            if (state is "pending" or "launching" or "queued" or "running") return;
            if (state == "calculated" && DateTimeOffset.TryParse((string)job["due"], out var due) && due > DateTimeOffset.Now)
            {
                ArmAt(processor, (JObject)job["config"], (JObject)job["overrides"], due, true);
                return;
            }
            ArmAt(processor, new JObject(), new JObject(), DateTimeOffset.Now, false);
        }
        catch (Exception ex) { processor.AddLog("[自动最速派遣] " + ex.Message, "OrangeRed"); }
    }

    private string NextDispatchText(MaaProcessor processor)
    {
        var job = Read(processor);
        var state = (string)job?["state"];
        bool enabled = AutoDispatchEnabled(processor);
        if (state is "launching" or "queued" or "running") return DispatchTimePrefix + "本轮派遣中，待计算";
        if ((state is "pending" or "calculated") && DateTimeOffset.TryParse((string)job["due"], out var due))
        {
            string time = due.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            if (!enabled) return DispatchTimePrefix + time + "（自动派遣未开启）";
            if (state == "calculated") return DispatchTimePrefix + time + "（尚未预约）";
            return DispatchTimePrefix + time + (due <= DateTimeOffset.Now ? "（已到点，等待执行）" : "");
        }
        return DispatchTimePrefix + (enabled ? "未预约，执行一次每日派遣后自动计算" : "自动派遣未开启");
    }

    private const string AutoAdb = "TkfmSharedAdbRecoveryV1";
    private readonly Dictionary<string, DateTime> adbDue = new();
    private bool adbRunning;

    private void PollSharedAdb(MaaProcessor processor)
    {
        if (adbRunning || processor.IsClosed || !OperatingSystem.IsWindows()
            || processor.ViewModel?.CurrentController != MaaControllerTypes.Adb
            || !processor.InstanceConfiguration.GetValue(AutoAdb, false)
            || (adbDue.TryGetValue(processor.InstanceId, out var due) && due > DateTime.UtcNow)) return;
        if (string.IsNullOrWhiteSpace(DispatchDevice.SelectedDevice(processor).Serial)) return;
        adbDue[processor.InstanceId] = DateTime.UtcNow.AddMinutes(1);
        _ = SharedAdb(processor, "auto", null);
    }

    private async Task SharedAdb(MaaProcessor processor, string mode, TextBlock output)
    {
        if (adbRunning) { if (output != null) output.Text = "正在处理 ADB 请求，请稍后再试。"; return; }
        adbRunning = true;
        try
        {
            if (processor.ViewModel?.CurrentController != MaaControllerTypes.Adb)
                throw new InvalidOperationException("请先选择 ADB 控制器。");
            var target = DispatchDevice.SelectedDevice(processor);
            if (AppDomain.CurrentDomain.GetData("TKFMaa.SharedAdb") is not Func<string, string, string, Func<bool>, Task<string>> run)
                throw new InvalidOperationException("请使用包含共享 ADB 恢复组件的 Windows 完整版。");
            if (output != null) output.Text = mode == "check" ? "正在检测设备列表…" : "正在处理共享 ADB 服务…";
            bool Allowed() => Dispatcher.UIThread.Invoke(() => !disposed && !processor.IsClosed
                && processor.ViewModel?.CurrentController == MaaControllerTypes.Adb
                && (mode != "auto" || processor.InstanceConfiguration.GetValue(AutoAdb, false))
                && DispatchDevice.SelectedDevice(processor).Serial == target.Serial
                && DispatchDevice.SelectedDevice(processor).Adb == target.Adb
                && !MaaProcessor.Processors.ToArray().Any(p => p.MaaTasker?.IsRunning == true));
            string result = await run(mode, DispatchDevice.AdbExecutable(target.Adb), target.Serial, Allowed);
            if (output != null) output.Text = result;
            if (result.Length > 0 && !processor.IsClosed) processor.AddLog("[共享 ADB] " + result, "Orange");
        }
        catch (Exception ex)
        {
            if (output != null) output.Text = ex.Message;
            LoggerHelper.Error("共享 ADB 操作失败", ex);
        }
        finally { adbRunning = false; }
    }

    private void AddSharedAdb(StackPanel panel, MaaProcessor processor)
    {
        if (!OperatingSystem.IsWindows()) return;
        var check = new Button { Content = "检测 ADB", Margin = new Thickness(0, 0, 6, 0) };
        var restart = new Button { Content = "重启共享 ADB…" };
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var auto = new CheckBox { Content = "自动重启异常的共享 ADB", IsChecked = processor.InstanceConfiguration.GetValue(AutoAdb, false) };
        var confirm = new Button { Content = "确认重启并重连" };
        var cancel = new Button { Content = "取消" };
        var prompt = new WrapPanel { IsVisible = false, Children = { confirm, cancel } };
        panel.Children.Add(new WrapPanel { Children = { check, restart } });
        panel.Children.Add(auto);
        panel.Children.Add(new TextBlock { Text = "手动或自动重启都会中断其他软件的 ADB 连接。重启间隔至少 5 分钟。", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(prompt);
        panel.Children.Add(result);
        auto.IsCheckedChanged += (_, _) => processor.InstanceConfiguration.SetValue(AutoAdb, auto.IsChecked == true);
        check.Click += async (_, _) => { prompt.IsVisible = false; await SharedAdb(processor, "check", result); };
        restart.Click += (_, _) => { result.Text = "确认中断本机所有共享 ADB 连接并重启服务？"; prompt.IsVisible = true; };
        cancel.Click += (_, _) => { prompt.IsVisible = false; result.Text = ""; };
        confirm.Click += async (_, _) => { prompt.IsVisible = false; await SharedAdb(processor, "restart", result); };
    }

    private sealed class EmulatorLaunchPanel
    {
        internal readonly ComboBox Choice = new()
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "跟随当前控制器"
        };
        internal readonly Button Refresh = new() { Content = "刷新实例" };
        internal readonly Button Browse = new() { Content = "选择管理程序…" };
        internal readonly Button Test = new() { Content = "测试自动启动", IsEnabled = false };
        internal readonly TextBlock Inventory = new() { TextWrapping = TextWrapping.Wrap };
        internal readonly TextBlock Status = new() { Text = "正在检查启动条件…", TextWrapping = TextWrapping.Wrap };
        internal readonly TextBlock Result = new() { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        internal bool Loading;
        internal bool Updating;
        internal bool Probing;
        internal DateTime NextProbe;
        internal List<EmulatorChoice> Choices = new();
        internal string TargetKey;
    }

    private void InstallLaunchTest()
    {
        var root = Instances.TopLevel;
        if (root == null) return;
        foreach (var stale in testPanels.Keys.Where(panel => panel.GetVisualRoot() == null).ToArray())
            testPanels.Remove(stale);
        foreach (var view in root.GetVisualDescendants().OfType<TaskQueueView>())
        {
            if (view.DataContext is not TaskQueueViewModel vm) continue;
            foreach (var toggle in view.GetVisualDescendants().OfType<ToggleSwitch>().Where(t => t.Tag as string == AutoStart).ToArray())
            {
                if (toggle.Parent is not Grid row || row.Parent is not StackPanel parent) continue;
                var panel = parent.Children.OfType<StackPanel>().FirstOrDefault(p => p.Name == "TkfmAutoStartTest");
                if (panel == null || !testPanels.TryGetValue(panel, out var ui))
                {
                    if (panel != null) parent.Children.Remove(panel);
                    panel = new StackPanel { Name = "TkfmAutoStartTest", Spacing = 6, Margin = new Thickness(0, 0, 10, 8) };
                    ui = new EmulatorLaunchPanel();
                    var buttons = new WrapPanel { Orientation = Orientation.Horizontal };
                    ui.Refresh.Margin = ui.Browse.Margin = new Thickness(0, 0, 6, 0);
                    buttons.Children.Add(ui.Refresh);
                    buttons.Children.Add(ui.Browse);
                    buttons.Children.Add(ui.Test);
                    panel.Children.Add(new TextBlock { Text = "启动模拟器实例" });
                    panel.Children.Add(ui.Choice);
                    panel.Children.Add(buttons);
                    panel.Children.Add(ui.Inventory);
                    panel.Children.Add(ui.Status);
                    panel.Children.Add(ui.Result);
                    AddSharedAdb(panel, vm.Processor);
                    parent.Children.Insert(parent.Children.IndexOf(row) + 1, panel);
                    testPanels.Add(panel, ui);
                    var launch = ui;
                    launch.Choice.SelectionChanged += (_, _) =>
                    {
                        if (launch.Updating || !CanEditEmulator(vm.Processor) || launch.Choice.SelectedItem is not EmulatorChoice choice) return;
                        try { DispatchDevice.SelectController(vm.Processor, choice); }
                        catch (Exception ex)
                        {
                            launch.TargetKey = null;
                            SyncLaunchChoice(vm.Processor, launch);
                            launch.Result.Text = ex.Message;
                            launch.Result.IsVisible = true;
                        }
                    };
                    launch.Refresh.Click += async (_, _) => await RefreshEmulators(vm.Processor, launch);
                    launch.Browse.Click += async (_, _) => await BrowseEmulator(vm.Processor, launch);
                    launch.Test.Click += async (_, _) => await TestLaunch(vm.Processor, launch);
                    _ = RefreshEmulators(vm.Processor, launch);
                }
                var processor = vm.Processor;
                bool canEdit = CanEditEmulator(processor);
                if (!ui.Loading) SyncLaunchChoice(processor, ui);
                ui.Choice.IsEnabled = canEdit && !ui.Loading && vm.CurrentController == MaaControllerTypes.Adb;
                ui.Refresh.IsEnabled = canEdit && !ui.Loading && OperatingSystem.IsWindows();
                ui.Browse.IsEnabled = ui.Refresh.IsEnabled;
                if (!canEdit || ui.Loading)
                {
                    ui.Test.IsEnabled = false;
                    ui.Status.Text = processor.IsConnecting ? "正在连接设备。"
                        : !canEdit ? "助手正在准备设备或执行任务，请等到空闲后再测试。"
                        : "正在读取模拟器实例…";
                    ui.NextProbe = DateTime.MinValue;
                }
                else if (!ui.Probing && DateTime.UtcNow >= ui.NextProbe) _ = RefreshTestButton(processor, ui);
            }
        }
    }

    private bool CanEditEmulator(MaaProcessor processor) => !disposed && !processor.IsClosed && !processor.IsConnecting
        && !Busy(processor) && !working.Contains(processor.InstanceId);

    private async Task RefreshEmulators(MaaProcessor processor, EmulatorLaunchPanel ui, string manualPath = null)
    {
        if (ui.Loading || disposed) return;
        ui.Loading = true;
        ui.Test.IsEnabled = false;
        ui.Inventory.Text = "正在查找已安装的模拟器和实例…";
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                ui.Inventory.Text = "此系统使用前端已选的 ADB 设备。";
                return;
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(16));
            var (choices, issues) = await DispatchDevice.Discover(processor, manualPath, timeout.Token);
            if (disposed || ui.Choice.GetVisualRoot() == null) return;
            if (manualPath != null && choices.Any(choice => DispatchDevice.SameManager(choice.Manager, manualPath)))
                DispatchDevice.RememberManager(processor, manualPath);
            ui.Choices = choices;
            if (CanEditEmulator(processor) && processor.ViewModel?.CurrentDevice is not AdbDeviceInfo
                && choices.FirstOrDefault(choice => choice.Matches(DispatchDevice.Choice(processor))) is { } saved)
                DispatchDevice.SelectController(processor, saved);
            ui.TargetKey = null;
            SyncLaunchChoice(processor, ui);
            string summary = choices.Count == 0 ? "未找到支持的实例。可以选择 MuMu 或雷电的管理程序。"
                : "与顶部「当前控制器」同步。";
            ui.Inventory.Text = issues.Count == 0 ? summary : summary + "\n" + string.Join("\n", issues);
        }
        catch (Exception ex)
        {
            ui.Inventory.Text = ex is OperationCanceledException ? "读取实例超时，请刷新重试。" : ex.Message;
        }
        finally
        {
            ui.Loading = false;
            ui.NextProbe = DateTime.MinValue;
        }
    }

    private static void SyncLaunchChoice(MaaProcessor processor, EmulatorLaunchPanel ui)
    {
        var target = DispatchDevice.Choice(processor);
        string key = target?.ToString(Formatting.None) ?? (processor.ViewModel?.CurrentDevice as AdbDeviceInfo)?.AdbSerial ?? "";
        if (ui.TargetKey == key) return;
        ui.TargetKey = key;
        var selected = ui.Choices.FirstOrDefault(choice => choice.Matches(target));
        var available = ui.Choices;
        if (selected == null && target != null)
        {
            selected = new EmulatorChoice((string)target["manager"], (int)target["index"], (string)target["name"], "待刷新");
            available = ui.Choices.Append(selected).ToList();
        }
        ui.Updating = true;
        try
        {
            ui.Choice.ItemsSource = available;
            ui.Choice.SelectedItem = selected;
        }
        finally { ui.Updating = false; }
        ui.Result.IsVisible = false;
        ui.Test.IsEnabled = false;
        ui.NextProbe = DateTime.MinValue;
    }

    private async Task BrowseEmulator(MaaProcessor processor, EmulatorLaunchPanel ui)
    {
        if (!CanEditEmulator(processor) || ui.Loading || Instances.TopLevel?.StorageProvider is not { } storage) return;
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择 MuMu 或雷电的模拟器管理程序",
                FileTypeFilter = new[] { new FilePickerFileType("模拟器管理程序") { Patterns = new[] { "MuMuManager.exe", "ldconsole.exe", "dnconsole.exe" } } }
            });
            if (!CanEditEmulator(processor)) return;
            var file = files.FirstOrDefault();
            if (file != null && file.Path.IsFile) await RefreshEmulators(processor, ui, file.Path.LocalPath);
        }
        catch (Exception ex) { ui.Inventory.Text = ex.Message; }
    }

    private async Task RefreshTestButton(MaaProcessor processor, EmulatorLaunchPanel ui)
    {
        ui.Probing = true;
        try
        {
            var device = DispatchDevice.Snapshot(processor);
            string key = ui.TargetKey;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            string reason = SharedBusy(processor, device) ? "所选设备正在被其他助手配置使用。"
                : await DispatchDevice.TestUnavailable(processor, device, timeout.Token);
            if (SharedBusy(processor, device)) reason = "所选设备正在被其他助手配置使用。";
            DispatchDevice.CheckTarget(processor, device);
            if (ui.TargetKey == key && CanEditEmulator(processor) && !ui.Loading && ui.Test.GetVisualRoot() != null)
            {
                ui.Status.Text = reason ?? "模拟器已关闭，可以测试启动。";
                ui.Test.IsEnabled = reason == null;
            }
        }
        catch (Exception ex)
        {
            ui.Test.IsEnabled = false;
            ui.Status.Text = ex is OperationCanceledException ? "查询设备状态超时。" : ex.Message;
        }
        finally
        {
            ui.Probing = false;
            ui.NextProbe = DateTime.UtcNow.AddSeconds(5);
        }
    }

    private async Task TestLaunch(MaaProcessor processor, EmulatorLaunchPanel ui)
    {
        if (!CanEditEmulator(processor) || !working.Add(processor.InstanceId)) return;
        ui.Test.IsEnabled = false;
        ui.Result.IsVisible = true;
        ui.Result.Text = "正在测试…";
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        operations[processor.InstanceId] = timeout;
        try
        {
            var device = DispatchDevice.Snapshot(processor);
            if (SharedBusy(processor, device)) throw new InvalidOperationException("设备正在执行其他任务");
            var unavailable = await DispatchDevice.TestUnavailable(processor, device, timeout.Token);
            if (unavailable != null) throw new InvalidOperationException(unavailable);
            await DispatchDevice.Prepare(processor, device, true, timeout.Token, "[测试自动启动] ", () => SharedBusy(processor, device));
            ui.Result.Text = "模拟器已启动，ADB 已就绪。";
        }
        catch (Exception ex)
        {
            ui.Result.Text = ex is OperationCanceledException ? "启动测试超时或已取消。" : ex.Message;
            processor.AddLog("[测试自动启动] " + ui.Result.Text, "OrangeRed");
        }
        finally
        {
            operations.Remove(processor.InstanceId);
            working.Remove(processor.InstanceId);
            ui.NextProbe = DateTime.MinValue;
        }
    }

    private async Task Launch(MaaProcessor processor, JObject job)
    {
        string id = (string)job["id"];
        var cancellation = new CancellationTokenSource();
        operations[processor.InstanceId] = cancellation;
        try
        {
            // Persist the claim before starting anything. An interrupted run must never be replayed.
            Change(processor, id, j => j["state"] = "launching");
            await PrepareDevice(processor, job, cancellation.Token, "[定时派遣] ");
            cancellation.Token.ThrowIfCancellationRequested();
            if (disposed || (string)Read(processor)?["id"] != id || (string)Read(processor)?["state"] != "launching") return;
            if (!Enabled(processor, Dispatch))
            {
                Change(processor, id, j => { j["state"] = "cancelled"; j["handled"] = true; });
                return;
            }
            if (processor.IsConnecting || Busy(processor) || SharedBusy(processor, job))
            {
                Change(processor, id, j => j["state"] = "pending");
                return;
            }
            var tasks = processor.ViewModel?.TaskItemViewModels.Where(t => !t.IsResourceOptionItem
                && t.InterfaceItem?.Entry == "DailyDispatchStart").Take(1).ToList();
            if (tasks == null || tasks.Count != 1) throw new InvalidOperationException("当前实例缺少每日派遣任务");
            DispatchDevice.RebindSavedDevice(processor, job);
            // Discard controller/Agent handles held before the emulator was powered off.
            processor.SetTasker();
            Change(processor, id, j =>
            {
                if (job["manager"] != null)
                {
                    j["adb"] = (string)job["adb"];
                    j["serial"] = (string)job["serial"];
                }
                j["retry_on_disconnected"] = processor.InstanceConfiguration.GetValue(ConfigurationKeys.RetryOnDisconnected, false);
                j["auto_detect"] = processor.InstanceConfiguration.GetValue("AutoDetectOnConnectionFailed", true);
                j["before_task"] = processor.InstanceConfiguration.GetValue("BeforeTask", "None");
                j["after_task"] = processor.InstanceConfiguration.GetValue("AfterTask", "None");
                j["policy_saved"] = true;
                j["state"] = "queued";
            });
            processor.InstanceConfiguration.SetValue(ConfigurationKeys.RetryOnDisconnected, false);
            processor.InstanceConfiguration.SetValue("AutoDetectOnConnectionFailed", false);
            processor.InstanceConfiguration.SetValue("BeforeTask", "None");
            processor.InstanceConfiguration.SetValue("AfterTask", "None");
            processor.AddLog("[定时派遣] 启动独立派遣队列，只执行每日派遣。", changeColor: false);
            processor.Start(tasks, ignoreCheckedState: true);
        }
        catch (OperationCanceledException) { Fail(processor, job, "预约已取消或调度器已关闭"); }
        catch (Exception ex) { Fail(processor, job, ex.Message); }
        finally
        {
            operations.Remove(processor.InstanceId);
            cancellation.Dispose();
            working.Remove(processor.InstanceId);
        }
    }

    private async Task Finish(MaaProcessor processor, JObject job)
    {
        try
        {
            if ((bool?)job["policy_saved"] == true)
            {
                if (job["retry_on_disconnected"] != null)
                    processor.InstanceConfiguration.SetValue(ConfigurationKeys.RetryOnDisconnected, (bool)job["retry_on_disconnected"]);
                processor.InstanceConfiguration.SetValue("AutoDetectOnConnectionFailed", (bool?)job["auto_detect"] ?? true);
                processor.InstanceConfiguration.SetValue("BeforeTask", (string)job["before_task"] ?? "None");
                processor.InstanceConfiguration.SetValue("AfterTask", (string)job["after_task"] ?? "None");
                Change(processor, (string)job["id"], j => j["policy_saved"] = false);
            }
            if ((string)job["state"] == "succeeded" && Enabled(processor, AutoClose))
            {
                if (SharedBusy(processor, job)) return;
                try { await CloseEmulator(processor, job, "[定时派遣] "); }
                catch (Exception ex) { processor.AddLog("[定时派遣] 模拟器关闭失败：" + ex.Message, "OrangeRed"); }
            }
            JObject deferred;
            string id = (string)job["id"];
            lock (sync)
            {
                var current = Read(processor);
                if ((string)current?["id"] != id) return;
                deferred = current["next_reservation"] as JObject;
                if (deferred != null) Save(processor, deferred);
                else
                {
                    current["handled"] = true;
                    Save(processor, current);
                }
            }
            if (deferred != null) LogReservation(processor, deferred);
            else if ((string)job["state"] == "succeeded" && job["next_due"] != null)
                SaveCountdown(processor, (JObject)job["config"], (JObject)job["overrides"], (string)job["next_due"],
                    expectedJobId: id);
            else
                processor.AddLog((string)job["state"] == "succeeded"
                    ? "[定时派遣] 本次预约已完成，未登记后续预约。"
                    : "[定时派遣] 本次预约已结束，不会自动重试。", changeColor: false);
        }
        catch (Exception ex)
        {
            Change(processor, (string)job["id"], j => j["handled"] = true);
            processor.AddLog("[定时派遣] 收尾失败：" + ex.Message + "；不重复执行派遣。", "OrangeRed");
        }
        finally { working.Remove(processor.InstanceId); }
    }

    private void Fail(MaaProcessor processor, JObject job, string reason)
    {
        if ((string)Read(processor)?["state"] == "cancelled") return;
        Change(processor, (string)job["id"], j => { j["state"] = "failed"; j["result"] = reason; });
        processor.AddLog("[定时派遣] " + reason + "。本次预约停止，不自动重试。", "OrangeRed");
    }

    private async Task CloseEmulator(MaaProcessor processor, JObject device, string label)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        if (await DispatchDevice.Running(processor, device, timeout.Token) != true) return;
        if (disposed || Busy(processor) || SharedBusy(processor, device) || !Enabled(processor, AutoClose)) return;
        DispatchDevice.CheckTarget(processor, device);
        processor.SetTasker();
        await DispatchDevice.Close(processor, device, timeout.Token);
        processor.AddLog(label + "任务完成，已请求关闭当前模拟器。", changeColor: false);
    }

    private void RefreshControllerLabels()
    {
        var shown = new HashSet<ComboBox>();
        var views = Instances.TopLevel?.GetVisualDescendants().OfType<TaskQueueView>().ToArray()
            ?? Array.Empty<TaskQueueView>();
        foreach (var view in views)
        {
            if (view.DataContext is not TaskQueueViewModel vm || !vm.IsConnected
                || vm.CurrentController != MaaControllerTypes.Adb) continue;
            var active = vm.Processor.Config.AdbDevice;
            if (string.IsNullOrWhiteSpace(active.AdbSerial)) continue;
            string name = string.IsNullOrWhiteSpace(active.Name) ? "ADB" : active.Name.Split('-')[0].Trim();
            var index = DeviceDisplayConverter.GetFirstEmulatorIndex(active.Config);
            string text = $"{name} ({active.AdbSerial})" + (index < 0 ? "" : $" [{index}]");
            foreach (var box in view.GetVisualDescendants().OfType<ComboBox>().Where(box =>
                ReferenceEquals(box.ItemsSource, vm.Devices) && box.SelectedItem == null))
            {
                // Selection can be empty while the processor still owns a connected controller.
                // Show the active target without firing native selection, reconnect or discovery.
                shown.Add(box);
                if (controllerLabels.TryGetValue(box, out var current) && current.Text == text) continue;
                RestoreControllerLabel(box);
                var placeholder = box.SetValue(ComboBox.PlaceholderTextProperty, text, BindingPriority.Animation);
                var tip = box.SetValue(ToolTip.TipProperty, text, BindingPriority.Animation);
                controllerLabels.Add(box, (text, placeholder, tip));
            }
        }
        foreach (var box in controllerLabels.Keys.Where(box => !shown.Contains(box)).ToArray())
            RestoreControllerLabel(box);
    }

    private void RestoreControllerLabel(ComboBox box)
    {
        if (!controllerLabels.TryGetValue(box, out var label)) return;
        label.Tip?.Dispose();
        label.Placeholder?.Dispose();
        controllerLabels.Remove(box);
    }

    public void Dispose()
    {
        disposed = true;
        if (ReferenceEquals(AppDomain.CurrentDomain.GetData(ScheduledGuildKey), scheduledGuild))
            AppDomain.CurrentDomain.SetData(ScheduledGuildKey, null);
        if (ReferenceEquals(AppDomain.CurrentDomain.GetData(PrepareForQueueKey), prepareForQueue))
            AppDomain.CurrentDomain.SetData(PrepareForQueueKey, null);
        if (ReferenceEquals(AppDomain.CurrentDomain.GetData(AutoStartForQueueKey), autoStartForQueue))
            AppDomain.CurrentDomain.SetData(AutoStartForQueueKey, null);
        foreach (var operation in operations.Values) operation.Cancel();
        Dispatcher.UIThread.Post(() =>
        {
            timer.Stop(); timer.Tick -= Tick;
            if (nativeTimer != null)
            {
                nativeTimer.Tick -= NativeTimerTick;
                nativeTimer.Tick += nativeTimerHandler;
            }
            foreach (var row in hiddenTimerRows.Values) row.Dispose();
            hiddenTimerRows.Clear();
            foreach (var task in startupTasks) task.PropertyChanged -= KeepStartupChecked;
            startupTasks.Clear();
            foreach (var box in startupCheckboxes.Keys.ToArray()) ReleaseStartupCheckbox(box);
            foreach (var panel in testPanels.Keys)
                if (panel.Parent is StackPanel parent) parent.Children.Remove(panel);
            testPanels.Clear();
            foreach (var toggle in dispatchToggles.Keys.ToArray()) UnbindDispatchToggle(toggle);
            foreach (var grid in dispatchClocks.Keys.ToArray()) HideDispatchClock(grid);
            foreach (var button in dispatchCancelButtons.ToArray()) RemoveDispatchCancelButton(button);
            foreach (var options in dispatchSettingsTimes.Keys.ToArray()) RemoveDispatchSettingsTime(options);
            foreach (var box in controllerLabels.Keys.ToArray()) RestoreControllerLabel(box);
        });
    }
}

internal sealed class EmulatorChoice
{
    internal string Manager { get; }
    internal int Index { get; }
    internal string Name { get; }
    internal AdbDeviceInfo Controller { get; }
    private readonly string status;

    internal EmulatorChoice(string manager, int index, string name, string status, AdbDeviceInfo controller = null)
    {
        Manager = manager;
        Index = index;
        Name = name;
        this.status = status;
        Controller = controller;
    }

    internal bool Matches(JObject selection) => selection != null && (int?)selection["index"] == Index
        && DispatchDevice.SameManager((string)selection["manager"], Manager);

    public override string ToString() => $"{Name} · 实例 {Index} · {status}";
}

internal static class DispatchDevice
{
    internal const string AutoStartOption = "定时任务允许自动启动模拟器";

    internal static bool AutoStartEnabled(MaaProcessor processor)
    {
        var option = processor.ViewModel?.TaskItemViewModels
            .FirstOrDefault(row => row.InterfaceItem?.Entry == "GameLoginStart")
            ?.InterfaceItem?.Option?.FirstOrDefault(option => option.Name == AutoStartOption);
        return option?.Index == 0;
    }

    private const string ChoiceKey = "TkfmStartupEmulatorV1";
    private const string ManagersKey = "TkfmManualEmulatorManagersV1";

    internal static bool SamePath(string a, string b) => string.Equals(a, b,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static JObject Choice(MaaProcessor processor)
    {
        if (!OperatingSystem.IsWindows() || processor.ViewModel?.CurrentController != MaaControllerTypes.Adb)
            return null;
        if (processor.ViewModel.CurrentDevice is AdbDeviceInfo device) return ControllerChoice(device);
        if (processor.ViewModel.IsConnected && processor.Config.AdbDevice.Info is AdbDeviceInfo active)
            return ControllerChoice(active);
        return SavedChoice(processor);
    }

    private static JObject SavedChoice(MaaProcessor processor)
    {
        try
        {
            var data = JObject.Parse(processor.InstanceConfiguration.GetValue(ChoiceKey, "{}"));
            return (int?)data["index"] >= 0 && ValidManagerPath((string)data["manager"]) ? data : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or OverflowException) { return null; }
    }

    private static bool ValidManagerPath(string path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path)
        && new[] { "MuMuManager.exe", "ldconsole.exe", "dnconsole.exe" }.Any(name => SamePath(name, Path.GetFileName(path)));

    // Both LD console filenames refer to the same installation and instance list.
    private static string ManagerIdentity(string path) => SamePath(Path.GetFileName(path), "dnconsole.exe")
        ? Path.Combine(Path.GetDirectoryName(path), "ldconsole.exe") : path;

    internal static bool SameManager(string a, string b) => SamePath(ManagerIdentity(a), ManagerIdentity(b));

    private static JObject ControllerChoice(AdbDeviceInfo device)
    {
        try
        {
            var extras = JObject.Parse(device.Config ?? "{}")["extras"];
            bool muMu = extras?["mumu"] is JObject;
            if (extras?[muMu ? "mumu" : "ld"] is not JObject emulator || (int?)emulator["index"] is not int index || index < 0)
                return null;
            string root = (string)emulator["path"];
            string folder = Path.GetDirectoryName(device.AdbPath);
            var folders = new[] { folder, root, muMu && !string.IsNullOrWhiteSpace(root) ? Path.Combine(root, "nx_main") : null };
            var names = muMu ? new[] { "MuMuManager.exe" } : new[] { "ldconsole.exe", "dnconsole.exe" };
            string manager = folders.Where(path => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
                .SelectMany(path => names.Select(name => Path.Combine(path, name))).FirstOrDefault(File.Exists);
            return manager == null ? null : new JObject { ["manager"] = manager, ["index"] = index, ["name"] = device.Name };
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or OverflowException) { return null; }
    }

    internal static bool HasExplicitTarget(MaaProcessor processor) => Choice(processor) != null;

    internal static void SaveControllerChoice(MaaProcessor processor)
    {
        if (!OperatingSystem.IsWindows() || processor.ViewModel?.CurrentController != MaaControllerTypes.Adb
            || processor.ViewModel.CurrentDevice is not AdbDeviceInfo device) return;
        var choice = ControllerChoice(device);
        if (JToken.DeepEquals(choice, SavedChoice(processor))) return;
        processor.InstanceConfiguration.SetValue(ChoiceKey, choice?.ToString(Formatting.None) ?? "{}");
    }

    internal static void SelectController(MaaProcessor processor, EmulatorChoice choice)
    {
        if (processor.ViewModel is not TaskQueueViewModel vm || vm.CurrentController != MaaControllerTypes.Adb
            || choice.Controller == null) return;
        if (vm.CurrentDevice is AdbDeviceInfo current && choice.Matches(ControllerChoice(current))) return;
        var device = vm.Devices.OfType<AdbDeviceInfo>().FirstOrDefault(item => choice.Matches(ControllerChoice(item)))
            ?? choice.Controller;
        // Let the native selection update the saved controller, but do not auto-connect a closed instance.
        var suppress = typeof(TaskQueueViewModel).GetField("_suppressAutoConnect",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("当前前端版本无法同步模拟器选择");
        var oldSuppress = suppress.GetValue(vm);
        try
        {
            suppress.SetValue(vm, true);
            if (!vm.Devices.Contains(device)) vm.Devices.Add(device);
            vm.CurrentDevice = device;
        }
        finally { suppress.SetValue(vm, oldSuppress); }
        SaveControllerChoice(processor);
    }

    private static string[] ManualManagers(MaaProcessor processor)
    {
        try { return JArray.Parse(processor.InstanceConfiguration.GetValue(ManagersKey, "[]")).Values<string>().Where(ValidManagerPath).ToArray(); }
        catch (JsonException) { return Array.Empty<string>(); }
    }

    internal static void RememberManager(MaaProcessor processor, string manager)
    {
        var paths = ManualManagers(processor).Append(manager).Distinct(StringComparer.OrdinalIgnoreCase);
        processor.InstanceConfiguration.SetValue(ManagersKey, new JArray(paths).ToString(Formatting.None));
    }

    internal static async Task<(List<EmulatorChoice>, List<string>)> Discover(MaaProcessor processor, string manual, CancellationToken token)
    {
        var known = ManualManagers(processor).Append((string)Choice(processor)?["manager"]).Append(manual).Where(ValidManagerPath).ToArray();
        if (AppDomain.CurrentDomain.GetData("TKFMaa.FindEmulatorManagers") is not Func<string[]> find)
            throw new InvalidOperationException("模拟器查找组件未加载，请重新启动助手");
        string[] registered = await Task.Run(find, token).WaitAsync(token);
        string[] managers = known.Concat(registered).Where(ValidManagerPath).OrderByDescending(File.Exists)
            .GroupBy(ManagerIdentity, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
        var inventory = await Task.WhenAll(managers.Select(async manager =>
        {
            try { return (Rows: await ReadManager(manager, null, token), Error: (string)null); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { return (Rows: new JArray(), Error: $"{Path.GetDirectoryName(manager)}：{ex.Message}"); }
        }));
        var choices = new List<EmulatorChoice>();
        foreach (var row in inventory.SelectMany(result => result.Rows).OfType<JObject>())
        {
            string vendor = (string)row["vendor"] == "ld" ? "雷电" : "MuMu";
            string name = (string)row["name"];
            string label = string.IsNullOrWhiteSpace(name) ? vendor
                : name.Contains(vendor, StringComparison.OrdinalIgnoreCase) ? name : vendor + " · " + name;
            choices.Add(new EmulatorChoice((string)row["manager"], (int)row["index"], label,
                (bool?)row["running"] switch { true => "运行中", false => "已关闭", _ => "状态未知" }, DeviceInfo(row)));
        }
        // Add the installation folder for identically named instances from separate installations.
        var duplicated = choices.GroupBy(choice => (choice.Name, choice.Index)).Where(group => group.Count() > 1)
            .SelectMany(group => group).ToArray();
        foreach (var choice in duplicated)
        {
            int i = choices.IndexOf(choice);
            choices[i] = new EmulatorChoice(choice.Manager, choice.Index,
                choice.Name + "（" + Path.GetDirectoryName(choice.Manager) + "）", "已找到", choice.Controller);
        }
        return (choices.OrderBy(choice => choice.Name, StringComparer.CurrentCulture).ThenBy(choice => choice.Index).ToList(),
            inventory.Select(result => result.Error).Where(message => message != null).ToList());
    }

    private static async Task<JArray> ReadManager(string manager, int? index, CancellationToken token)
    {
        if (AppDomain.CurrentDomain.GetData("TKFMaa.ReadEmulatorInstances") is not Func<string, int?, CancellationToken, Task<string>> read)
            throw new InvalidOperationException("模拟器查找组件未加载，请重新启动助手");
        return JArray.Parse(await read(manager, index, token));
    }

    private static async Task<JObject> ReadInstance(JObject device, CancellationToken token, bool allowMissing = false)
    {
        string manager = (string)device["manager"];
        int index = (int)device["index"];
        var rows = await ReadManager(manager, index, token);
        if (allowMissing && rows.Count == 0) return null;
        if (rows.Count != 1 || rows[0] is not JObject instance)
            throw new InvalidOperationException($"无法确认实例 {index}，请刷新并重新选择启动目标");
        return instance;
    }

    internal static bool SharesTarget(MaaProcessor processor, JObject device)
    {
        string serial = (string)device["serial"];
        if (!string.IsNullOrWhiteSpace(serial) && (serial == SelectedDevice(processor).Serial || serial == processor.Config.AdbDevice.AdbSerial))
            return true;
        if (device["manager"] == null) return false;
        var choice = Choice(processor);
        if (choice != null && (int?)choice["index"] == (int?)device["index"] && SameManager((string)choice["manager"], (string)device["manager"]))
            return true;
        var selected = SelectedDevice(processor);
        try
        {
            string manager = (string)device["manager"];
            bool mumu = SamePath(Path.GetFileName(manager), "MuMuManager.exe");
            var extras = JObject.Parse(selected.Config ?? "{}")["extras"]?[mumu ? "mumu" : "ld"];
            string root = (string)extras?["path"];
            if (string.IsNullOrWhiteSpace(root) || (int?)extras?["index"] != (int?)device["index"]) return false;
            return SamePath(Path.GetDirectoryName(manager), Path.GetFullPath(root))
                || (mumu && SamePath(Path.GetDirectoryName(manager), Path.Combine(Path.GetFullPath(root), "nx_main")));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or OverflowException) { return false; }
    }

    private static AdbDeviceInfo SavedDevice(MaaProcessor processor) =>
        processor.InstanceConfiguration.GetValue("RememberAdb", true)
        && processor.InstanceConfiguration.TryGetValue<AdbDeviceInfo>("AdbDevice", out var saved,
            new UniversalEnumConverter<AdbInputMethods>(), new UniversalEnumConverter<AdbScreencapMethods>())
            ? saved : null;

    internal static (string Adb, string Serial, string Config) SelectedDevice(MaaProcessor processor)
    {
        var active = processor.Config.AdbDevice;
        if (!string.IsNullOrWhiteSpace(active.AdbSerial)) return (active.AdbPath, active.AdbSerial, active.Config);
        var saved = SavedDevice(processor);
        return (saved?.AdbPath ?? "", saved?.AdbSerial ?? "", saved?.Config ?? "{}");
    }

    internal static string AdbExecutable(string path)
    {
        if (File.Exists(path)) return Path.GetFullPath(path);
        if (path != "adb" && path != "adb.exe") return "";
        var fileName = OperatingSystem.IsWindows() ? "adb.exe" : "adb";
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory.Trim('"'), fileName)).FirstOrDefault(File.Exists) ?? "";
    }

    internal static JObject Snapshot(MaaProcessor processor)
    {
        if (processor.ViewModel?.CurrentController != MaaControllerTypes.Adb)
            throw new InvalidOperationException("请先在助手中选择 ADB 控制器");
        if (Choice(processor) is JObject choice) return choice;
        var selected = SelectedDevice(processor);
        string adb = AdbExecutable(selected.Adb);
        if (adb.Length == 0 || string.IsNullOrWhiteSpace(selected.Serial))
            throw new InvalidOperationException("请先选择并保存要使用的 ADB 设备");
        return new JObject { ["adb"] = adb, ["serial"] = selected.Serial };
    }

    internal static void RebindSavedDevice(MaaProcessor processor, JObject target, bool updateSelection = false)
    {
        CheckTarget(processor, target);
        var active = processor.Config.AdbDevice;
        if (target["manager"] != null)
        {
            if (target["instance_info"] is not JObject instance || processor.ViewModel is not TaskQueueViewModel vm)
                throw new InvalidOperationException("所选模拟器尚未完成 ADB 准备");
            var resolved = DeviceInfo(instance);
            bool changed = !SamePath(active.AdbPath, resolved.AdbPath) || active.AdbSerial != resolved.AdbSerial
                || active.Config != resolved.Config;
            if (!Equals(vm.CurrentDevice, resolved))
            {
                // Avoid native auto-connect and its concurrent reset while the queue is being prepared.
                var syncing = typeof(TaskQueueViewModel).GetField("_isSyncing", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var suppress = typeof(TaskQueueViewModel).GetField("_suppressAutoConnect", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (syncing == null || suppress == null) throw new InvalidOperationException("当前前端版本无法切换模拟器设备");
                var oldSync = syncing.GetValue(vm);
                var oldSuppress = suppress.GetValue(vm);
                try
                {
                    syncing.SetValue(vm, true);
                    suppress.SetValue(vm, true);
                    var match = vm.Devices.OfType<AdbDeviceInfo>().FirstOrDefault(item => Equals(item, resolved));
                    if (match == null) vm.Devices.Add(resolved);
                    vm.CurrentDevice = match ?? resolved;
                }
                finally
                {
                    syncing.SetValue(vm, oldSync);
                    suppress.SetValue(vm, oldSuppress);
                }
            }
            active.Name = resolved.Name;
            active.AdbPath = resolved.AdbPath;
            active.AdbSerial = resolved.AdbSerial;
            active.Config = resolved.Config;
            active.Info = resolved;
            processor.InstanceConfiguration.SetValue(ConfigurationKeys.AdbDevice, resolved);
            if (updateSelection && changed) processor.SetTasker();
            return;
        }
        var saved = SavedDevice(processor);
        if (string.IsNullOrWhiteSpace(active.AdbSerial))
        {
            if (saved == null) throw new InvalidOperationException("已保存的 ADB 设备配置不再可用");
            active.Name = saved.Name;
            active.AdbPath = (string)target["adb"];
            active.AdbSerial = saved.AdbSerial;
            active.Config = saved.Config;
            active.Info = saved;
        }
        if (!updateSelection) return;

        // Normal queue start also validates CurrentDevice. Restore that UI selection
        // only when it still points at the device recorded by this preparation.
        var serial = (string)target["serial"];
        var selection = active.Info;
        if (selection == null || !string.Equals(selection.AdbSerial, serial, StringComparison.Ordinal))
            selection = saved != null && string.Equals(saved.AdbSerial, serial, StringComparison.Ordinal) ? saved : null;
        var viewModel = processor.ViewModel;
        if (selection == null || viewModel == null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(processor.ViewModel, viewModel)) viewModel.CurrentDevice = selection;
        });
    }

    internal static void CheckTarget(MaaProcessor processor, JObject target)
    {
        var current = Snapshot(processor);
        if (current["manager"] != null || target["manager"] != null)
        {
            if (!SameManager((string)current["manager"], (string)target["manager"]) || (int?)current["index"] != (int?)target["index"])
                throw new InvalidOperationException("所选模拟器实例已变更，请重新开始或预约");
            return;
        }
        if (string.IsNullOrWhiteSpace((string)target["adb"]) || (string)current["serial"] != (string)target["serial"] || !string.Equals(
            Path.GetFullPath((string)current["adb"]), Path.GetFullPath((string)target["adb"]),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("当前 ADB 设备与任务登记的设备不一致");
    }

    private static string[] Resolve(MaaProcessor processor, bool native)
    {
        var device = SelectedDevice(processor);
        var config = processor.InstanceConfiguration;
        string path = native ? config.GetValue(ConfigurationKeys.SoftwarePath, "") : "";
        string args = native ? config.GetValue(ConfigurationKeys.EmulatorConfig, "") : "";
        if (native && string.IsNullOrWhiteSpace(path))
        {
            if (config.GetValue("TkfmSavedEmulatorSerial", "") == device.Serial)
            {
                path = config.GetValue("TkfmSavedEmulatorPath", "");
                args = config.GetValue("TkfmSavedEmulatorArguments", "");
            }
        }
        return AppDomain.CurrentDomain.GetData("TKFMaa.ResolveEmulatorConnection") is
            Func<string, string, string, bool, string, string, string[]> resolve
            ? resolve(AdbExecutable(device.Adb), device.Serial, device.Config ?? "{}", true, path, args)
            : Array.Empty<string>();
    }

    private static bool MuMu(string[] command, out string manager, out string index)
    {
        manager = command.FirstOrDefault() ?? "";
        index = "";
        if (command.Length != 2 || !string.Equals(Path.GetFileName(manager), "MuMuManager.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        var match = Regex.Match(command[1], @"^control -v ([0-9]+) launch$");
        if (!match.Success) return false;
        index = match.Groups[1].Value;
        return true;
    }

    private static async Task<bool> MuMuRunning(string manager, string index, string serial, CancellationToken token, bool checkLaunchError = false)
    {
        var info = ParseManager(await Command(manager, new[] { "info", "-v", index }, token));
        if ((string)info["index"] != index || info["is_process_started"]?.Type != JTokenType.Boolean)
            throw new InvalidOperationException("无法确认所选模拟器的运行状态");
        if (checkLaunchError && ((int?)info["launch_err_code"] ?? 0) != 0)
            throw new InvalidOperationException("模拟器启动失败：" + info["launch_err_msg"]);
        bool running = (bool)info["is_process_started"];
        string host = (string)info["adb_host_ip"];
        int port = (int?)info["adb_port"] ?? 0;
        if (running && !string.IsNullOrWhiteSpace(host) && port > 0
            && Uri.TryCreate("tcp://" + serial, UriKind.Absolute, out var endpoint) && endpoint.Port > 0
            && (endpoint.Port != port || !(string.Equals(endpoint.Host, host, StringComparison.OrdinalIgnoreCase)
                || (endpoint.IsLoopback && (host == "127.0.0.1" || host == "localhost" || host == "::1")))))
            throw new InvalidOperationException("模拟器的 ADB 地址与当前设备不符");
        return running;
    }

    private static JObject ParseManager(string output)
    {
        var result = JObject.Parse(output);
        if (((int?)result["error_code"] ?? 0) != 0 || ((int?)result["errcode"] ?? 0) != 0)
            throw new InvalidOperationException("模拟器管理命令失败：" + ((string)result["error_msg"] ?? (string)result["errmsg"] ?? output));
        return result;
    }

    private static async Task<bool> Connected(JObject device, CancellationToken token, bool onlineOnly = false)
    {
        string adb = (string)device["adb"], serial = (string)device["serial"];
        var devices = await Command(adb, new[] { "devices" }, token);
        return devices.Split('\n').Any(line =>
        {
            var fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            return fields.Length >= 2 && fields[0] == serial && (!onlineOnly || fields[1] == "device");
        });
    }

    private static async Task<bool> Ready(JObject device, CancellationToken token)
    {
        string adb = (string)device["adb"], serial = (string)device["serial"];
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
        probe.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            if (Uri.TryCreate("tcp://" + serial, UriKind.Absolute, out var endpoint) && endpoint.Port > 0)
                await Command(adb, new[] { "connect", serial }, probe.Token);
            var output = await Command(adb, new[] { "-s", serial, "shell", "getprop", "sys.boot_completed" }, probe.Token);
            return output.Trim() == "1";
        }
        catch (InvalidOperationException) { return false; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    internal static async Task<bool?> Running(MaaProcessor processor, JObject device, CancellationToken token)
    {
        CheckTarget(processor, device);
        if (device["manager"] != null) return (bool?)(await ReadInstance(device, token))["running"];
        var automatic = Resolve(processor, false);
        string serial = (string)device["serial"];
        if (MuMu(automatic, out var manager, out var index)) return await MuMuRunning(manager, index, serial, token);
        if (await Connected(device, token)) return true;
        if (Regex.IsMatch(serial, @"^emulator-[0-9]+$"))
        {
            int port = int.Parse(serial.Substring("emulator-".Length), CultureInfo.InvariantCulture);
            return await Listening("127.0.0.1", port, token);
        }
        if (Uri.TryCreate("tcp://" + serial, UriKind.Absolute, out var endpoint) && endpoint.IsLoopback && endpoint.Port > 0)
            return await Listening(endpoint.Host.Trim('[', ']'), endpoint.Port, token);
        return null;
    }

    private static async Task<bool?> Listening(string host, int port, CancellationToken token)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try { await client.ConnectAsync(host, port, timeout.Token); return true; }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused) { return false; }
        catch (SocketException) { return null; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
    }

    internal static async Task Prepare(MaaProcessor processor, JObject device, bool allowStart, CancellationToken token,
        string label, Func<bool> sharedBusy)
    {
        CheckTarget(processor, device);
        if (device["manager"] != null)
        {
            await PrepareInstance(processor, device, allowStart, token, label, sharedBusy);
            return;
        }
        string serial = (string)device["serial"];
        if (await Ready(device, token))
        {
            CheckTarget(processor, device);
            processor.AddLog(label + "当前 ADB 设备已就绪。", changeColor: false);
            return;
        }
        if (!allowStart) throw new InvalidOperationException("ADB 设备未就绪，自动启动模拟器已关闭");
        var running = await Running(processor, device, token);
        CheckTarget(processor, device);
        if (sharedBusy()) throw new InvalidOperationException("设备正在执行其他任务");
        var command = Resolve(processor, true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        Process launcher = null;
        try
        {
            if (running != true)
            {
                if (command.Length != 2) throw new InvalidOperationException("未找到当前 ADB 设备对应的启动程序");
                if (running == null) throw new InvalidOperationException("无法确认模拟器是否关闭");
                if (MuMu(command, out var manager, out var index))
                {
                    var output = await Command(manager, new[] { "control", "-v", index, "launch" }, timeout.Token);
                    if (output.TrimStart().StartsWith("{")) ParseManager(output);
                }
                else
                    launcher = Process.Start(new ProcessStartInfo(command[0])
                    {
                        Arguments = command[1], UseShellExecute = true,
                        WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(command[0]))
                    }) ?? throw new InvalidOperationException("无法运行模拟器启动程序");
                processor.AddLog(label + "已请求启动模拟器，等待 ADB 就绪。", changeColor: false);
            }
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                CheckTarget(processor, device);
                if (launcher != null && launcher.HasExited && launcher.ExitCode != 0)
                    throw new InvalidOperationException("模拟器启动程序返回错误 " + launcher.ExitCode);
                if (await Ready(device, timeout.Token))
                {
                    CheckTarget(processor, device);
                    if (MuMu(Resolve(processor, false), out var manager, out var index)
                        && !await MuMuRunning(manager, index, serial, timeout.Token, checkLaunchError: true))
                        throw new InvalidOperationException("ADB 已连通，但所选模拟器实例没有启动");
                    processor.AddLog(label + "ADB 设备 " + serial + " 已就绪。", changeColor: false);
                    return;
                }
                await Task.Delay(2000, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("等待当前 ADB 设备就绪超过三分钟");
        }
        finally { launcher?.Dispose(); }
    }

    internal static async Task Close(MaaProcessor processor, JObject device, CancellationToken token)
    {
        CheckTarget(processor, device);
        if (device["manager"] != null)
        {
            var selected = await ReadInstance(device, token);
            string selectedSerial = (string)device["serial"];
            if ((string)selected["vendor"] != "mumu" || (bool?)selected["running"] != true
                || string.IsNullOrWhiteSpace(selectedSerial) || selectedSerial != (string)selected["serial"]
                || selectedSerial != processor.Config.AdbDevice.AdbSerial || !SamePath((string)selected["adb"], processor.Config.AdbDevice.AdbPath))
                throw new InvalidOperationException("当前模拟器没有可确认的单实例关闭命令，已保留运行状态");
            CheckTarget(processor, device);
            await MuMuControl(selected, "shutdown", token);
            return;
        }
        if (MuMu(Resolve(processor, false), out var manager, out var index))
        {
            var result = await Command(manager, new[] { "control", "-v", index, "shutdown" }, token);
            if (result.TrimStart().StartsWith("{")) ParseManager(result);
            return;
        }
        string serial = (string)device["serial"];
        if (!IsLdDevice(SelectedDevice(processor).Config) && Regex.IsMatch(serial, @"^emulator-[0-9]+$") && await Connected(device, token))
        {
            CheckTarget(processor, device);
            await Command((string)device["adb"], new[] { "-s", serial, "emu", "kill" }, token);
            return;
        }
        throw new InvalidOperationException("当前模拟器没有可确认的单实例关闭命令，已保留运行状态");
    }

    private static bool IsLdDevice(string config)
    {
        try { return JObject.Parse(config ?? "{}")["extras"]?["ld"] != null; }
        catch (JsonException) { return false; }
    }

    internal static async Task<string> TestUnavailable(MaaProcessor processor, JObject device, CancellationToken token)
    {
        bool? running = await Running(processor, device, token);
        if (running == true) return "模拟器已在运行。关闭所选实例后可测试冷启动。";
        if (running == null) return "无法确认模拟器是否关闭，请检查设备或管理程序。";
        if (device["manager"] == null && Resolve(processor, true).Length != 2)
            return "当前 ADB 设备没有可用的启动程序。请在上方选择具体实例，或使用前端的自定义启动设置。";
        return null;
    }

    private static AdbDeviceInfo DeviceInfo(JObject instance)
    {
        string vendor = (string)instance["vendor"];
        var extras = new JObject { ["enable"] = true, ["path"] = (string)instance["root"], ["index"] = (int)instance["index"] };
        if (vendor == "ld") extras["pid"] = (int)instance["pid"];
        var config = new JObject { ["extras"] = new JObject { [vendor] = extras } };
        return new AdbDeviceInfo((string)instance["name"], (string)instance["adb"], (string)instance["serial"],
            AdbScreencapMethods.EmulatorExtras, AdbInputMethods.Default, config.ToString(Formatting.None), "./MaaAgentBinary");
    }

    private static async Task MuMuControl(JObject instance, string action, CancellationToken token)
    {
        string index = ((int)instance["index"]).ToString(CultureInfo.InvariantCulture);
        string result = await Command((string)instance["manager"], new[] { "control", "-v", index, action }, token);
        if (result.TrimStart().StartsWith("{")) ParseManager(result);
    }

    private static void SetEndpoint(JObject device, JObject instance)
    {
        device["adb"] = (string)instance["adb"];
        device["serial"] = (string)instance["serial"];
    }

    private static async Task PrepareInstance(MaaProcessor processor, JObject device, bool allowStart, CancellationToken token,
        string label, Func<bool> sharedBusy)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var wait = timeout.Token;
        string pending = "等待管理程序返回所选实例";
        try
        {
            var instance = await ReadInstance(device, wait);
            CheckTarget(processor, device);
            SetEndpoint(device, instance);
            if (sharedBusy()) throw new InvalidOperationException("设备正在执行其他任务");
            bool? running = (bool?)instance["running"];
            if (running == null) throw new InvalidOperationException("无法确认所选实例的运行状态");
            if (running == false)
            {
                if (!allowStart) throw new InvalidOperationException("所选实例已关闭，自动启动模拟器已关闭");
                if ((string)instance["vendor"] == "ld")
                {
                    if (await Connected(device, wait, onlineOnly: true))
                        throw new InvalidOperationException("所选雷电实例已关闭，但它的 ADB 地址已被占用");
                    CheckTarget(processor, device);
                    if (sharedBusy()) throw new InvalidOperationException("设备正在执行其他任务");
                    string index = ((int)instance["index"]).ToString(CultureInfo.InvariantCulture);
                    await Command((string)instance["manager"], new[] { "launch", "--index", index }, wait);
                }
                else
                {
                    if (!string.IsNullOrEmpty((string)instance["serial"]) && await Connected(device, wait, onlineOnly: true))
                        throw new InvalidOperationException("所选 MuMu 实例已关闭，但它的 ADB 地址已被占用");
                    CheckTarget(processor, device);
                    if (sharedBusy()) throw new InvalidOperationException("设备正在执行其他任务");
                    await MuMuControl(instance, "launch", wait);
                }
                processor.AddLog(label + $"已请求启动 {(string)instance["name"]} · 实例 {(int)instance["index"]}，等待 ADB 就绪。", changeColor: false);
            }
            else if (!allowStart && (string)instance["serial"] == "")
                throw new InvalidOperationException("所选实例已运行，管理程序未返回 ADB 地址");

            while (true)
            {
                wait.ThrowIfCancellationRequested();
                CheckTarget(processor, device);
                // A manager can briefly omit the selected instance during boot. Only probe ADB with a fresh row.
                if (instance != null) SetEndpoint(device, instance);
                if (sharedBusy()) throw new InvalidOperationException("设备正在执行其他任务");
                if ((string)instance?["launchError"] is string error && (bool?)instance["running"] != true)
                    throw new InvalidOperationException("模拟器启动失败：" + error);
                if (instance == null) pending = "管理程序暂未列出所选实例";
                else if ((bool?)instance["running"] != true || ((string)instance["vendor"] == "ld" && (int)instance["pid"] <= 0))
                    pending = "管理程序尚未确认实例进程已启动";
                else if (string.IsNullOrWhiteSpace((string)instance["serial"]))
                    pending = "管理程序未返回可用的 ADB 地址，请检查实例网络及 ADB 调试设置";
                else
                {
                    pending = $"ADB {(string)device["serial"]} 未确认 Android 开机完成，请检查连接及调试授权";
                    if (await Ready(device, wait))
                    {
                        pending = "复核时实例状态、ADB 地址或进程未能确认";
                        var confirmed = await ReadInstance(device, wait, allowMissing: allowStart);
                        wait.ThrowIfCancellationRequested();
                        CheckTarget(processor, device);
                        if (sharedBusy()) throw new InvalidOperationException("设备正在执行其他任务");
                        if ((bool?)confirmed?["running"] == true && (string)confirmed["serial"] == (string)device["serial"]
                            && (int)instance["pid"] == (int)confirmed["pid"])
                        {
                            device["instance_info"] = confirmed;
                            processor.AddLog(label + $"ADB 设备 {(string)device["serial"]} 已就绪。", changeColor: false);
                            return;
                        }
                    }
                }
                if (!allowStart) throw new InvalidOperationException("自动启动模拟器已关闭：" + pending);
                await Task.Delay(2000, wait);
                instance = await ReadInstance(device, wait, allowMissing: true);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("等待所选模拟器就绪超过三分钟：" + pending);
        }
    }

    private static async Task<string> Command(string executable, IEnumerable<string> arguments, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? string.Empty,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using (var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动管理命令"))
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            var exit = process.WaitForExitAsync();
            if (await Task.WhenAny(exit, Task.Delay(15000, cancellation)) != exit)
            {
                try { process.Kill(); } catch { }
                cancellation.ThrowIfCancellationRequested();
                throw new InvalidOperationException("管理命令超过15秒未返回");
            }
            await exit;
            string stdout = await output, stderr = await error;
            if (process.ExitCode != 0) throw new InvalidOperationException("管理命令失败：" + (string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim());
            return stdout;
        }
    }
}
