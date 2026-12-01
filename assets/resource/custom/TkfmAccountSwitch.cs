using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MaaFramework.Binding;
using MaaFramework.Binding.Buffers;
using MaaFramework.Binding.Custom;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.Helper;
using MFAAvalonia.ViewModels.Pages;
using MFAAvalonia.Views.Pages;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

// Each account uses new top-level Maa jobs, so task options are reused without sharing hit counts or anchors.
public sealed class TkfmAccountSwitch : IMaaCustomAction
{
    internal const string ConfigKey = "TkfmAccountProfilesV1";
    internal const string TaskEntry = "AccountSwitchStart";
    internal const string WarningText =
        "为简化逻辑，多账号模式下不支持【自动派遣】中的【最速派遣】和【每隔2天清一次常驻门票】";
    internal const string ServerText = "目前仅支持工口服（没有E服账号测试）";
    private const string ServiceKey = "TKFMaa.AccountSwitch.UI";
    private const string GamePackage = "com.pinkcore.tkfm";
    private const string UnityActivity = GamePackage + "/com.unity3d.player.UnityPlayerActivity";
    private const string WebLoginActivity = GamePackage + "/games.coresdk.util.WebViewController";
    private const string StartupEntry = "GameLoginStart";
    private const int SliderSwipeDurationMs = 800;
    private const int SliderMoveDurationMs = 700;
    private const int SliderCheckDelayMs = 2000;
    private const int MaxSliderAttempts = 50;
    private static readonly ConcurrentDictionary<string, AccountProfile> CurrentAccounts = new();
    private static readonly ConcurrentDictionary<string, string> GlobalFaults = new();
    private static readonly ConcurrentDictionary<string, SliderDrag> SliderDrags = new();

    private sealed record AccountProfile(string Id, string Email, string Password);
    private sealed record SliderDrag(int StartX, int StartY, int EndX, int EndY);

    private sealed class AccountGlobalFaultException : Exception
    {
        internal AccountGlobalFaultException(string message, Exception inner = null) : base(message, inner) { }
    }

    public string Name { get; set; } = "TkfmAccountSwitch";

    public TkfmAccountSwitch()
    {
        Dispatcher.UIThread.Post(() =>
        {
            AppDomain.CurrentDomain.SetData("TKFMaa.AccountSwitch.ActiveAccount",
                (Func<MaaProcessor, string>)(processor =>
                    CurrentAccounts.TryGetValue(processor.InstanceId, out var account) ? account.Id : null));
            AppDomain.CurrentDomain.SetData("TKFMaa.AccountSwitch.CanRecoverMemberLogin",
                (Func<MaaProcessor, bool>)CanRecoverMemberLogin);
            AppDomain.CurrentDomain.SetData("TKFMaa.AccountSwitch.IsSelected",
                (Func<MaaProcessor, bool>)(processor => processor.ViewModel?.CurrentResource == "官服"
                    && processor.ViewModel.TaskItemViewModels.Any(IsSelectedTask)));
            (AppDomain.CurrentDomain.GetData(ServiceKey) as IDisposable)?.Dispose();
            AppDomain.CurrentDomain.SetData(ServiceKey, new TkfmAccountSwitchUI());
        });
    }

    public bool Run<T>(T context, in RunArgs args, in RunResults results) where T : IMaaContext
    {
        var processor = MaaProcessor.Processors.ToArray().FirstOrDefault(p => context.Tasker.Equals(p.MaaTasker));
        if (processor == null) return false;
        try
        {
            return (string)JObject.Parse(args.ActionParam)["mode"] switch
            {
                "startup" => PrepareStartup(context, processor),
                "queue" => PrepareAccountQueue(processor),
                "authenticate" => Authenticate(context, processor),
                "drag_slider" => DragSlider(context, processor, args),
                "login_error" => LoginError(processor),
                "recover_member_login" => RecoverMemberLogin(context, processor),
                _ => false
            };
        }
        catch (AccountGlobalFaultException ex)
        {
            GlobalFaults[processor.InstanceId] = ex.Message;
            if (!Cancelled(context, processor))
                processor.AddLog("[切换账号] 全局设备故障：" + ex.Message, "OrangeRed");
            return false;
        }
        catch (Exception)
        {
            if (!Cancelled(context, processor))
                processor.AddLog("[切换账号] 当前步骤失败，请检查工口服、账号格式和 ADB 连接。", "OrangeRed");
            return false;
        }
    }

    internal static bool IsSelectedTask(DragItemViewModel item) => item?.InterfaceItem?.Entry == TaskEntry
        && (item.IsChecked || !item.IsCheckedWithNull.HasValue);

    private static bool PrepareStartup(IMaaContext context, MaaProcessor processor)
    {
        DragItemViewModel queuedRow = null;
        if (!processor.TaskQueue.Any(task =>
        {
            var source = task.SourceItem;
            if (!IsSelectedTask(source)) return false;
            queuedRow = source;
            return true;
        })) return true;
        var overrides = new JObject
        {
            ["GameLoginStartAttempt"] = new JObject
            {
                ["action"] = new JObject { ["type"] = "DoNothing" }, ["next"] = new JArray()
            }
        };
        // The account queue owns opening the title and provider pages before any normal daily task.
        if (!context.OverridePipeline(overrides.ToString(Formatting.None)))
        {
            processor.TaskQueue.Clear();
            return false;
        }

        AccountProfile[] profiles;
        try { profiles = ReadProfiles(processor, minimumCount: 0); }
        catch (Exception)
        {
            processor.AddLog("[切换账号] 账号配置读取失败，队列已停止。", "OrangeRed");
            processor.TaskQueue.Clear();
            return false;
        }
        if (profiles.Length == 0)
        {
            // No selected account means a normal, successful no-op rather than starting the game
            // or running the daily tasks against an unknown account.
            processor.TaskQueue.Clear();
            processor.AddLog("[切换账号] 未勾选任何账号，本次队列不启动游戏。", changeColor: false);
            return true;
        }
        return PrepareAccountQueue(processor, queuedRow, profiles);
    }

    private static AccountProfile[] ReadProfiles(MaaProcessor processor, int minimumCount = 1)
    {
        var accounts = ReadAccounts(processor);
        // A profile is identified by its local row ID. Repeated credentials still get separate rounds.
        var ids = new HashSet<Guid>();
        var profiles = new List<AccountProfile>();
        int selectedCount = 0;
        foreach (var item in accounts.OfType<JObject>())
        {
            if (!IsAccountSelected(item)) continue;
            selectedCount++;
            string id = (string)item["id"] ?? "";
            string email = ((string)item["account"] ?? "").Trim();
            string password = (string)item["password"] ?? "";
            if (!Guid.TryParseExact(id, "N", out var uid) || !ids.Add(uid)
                || !ValidEmail(email) || password.Length > 256 || !ValidInput(password))
                throw new InvalidOperationException("无效的工口会员账号配置");
            profiles.Add(new AccountProfile(uid.ToString("N"), email, password));
        }
        if (profiles.Count != selectedCount || profiles.Count < minimumCount)
            throw new InvalidOperationException("已勾选的工口会员账号配置不完整");
        return profiles.ToArray();
    }

    internal static bool ValidEmail(string text) => text.Length <= 128 && ValidInput(text)
        && Regex.IsMatch(text, @"^[^\s@<>]+@(?:[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\.)+[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?$");

    // Android's input utility accepts printable ASCII and transforms the literal sequence %s into a space.
    internal static bool ValidInput(string text) => text.Length > 0 && text.All(c => c >= ' ' && c <= '~')
        && !text.Contains("%s", StringComparison.Ordinal);

    private static bool PrepareAccountQueue(MaaProcessor processor, DragItemViewModel queuedRow = null,
        AccountProfile[] queuedProfiles = null)
    {
        if (processor.ViewModel?.CurrentResource != "官服" || processor.ViewModel.CurrentController != MaaControllerTypes.Adb)
        {
            processor.AddLog("[切换账号] 仅支持通过 ADB 连接的工口服务器，已停止队列。", "OrangeRed");
            processor.TaskQueue.Clear();
            return false;
        }

        AccountProfile[] profiles;
        try { profiles = queuedProfiles ?? ReadProfiles(processor, minimumCount: 0); }
        catch (Exception)
        {
            processor.AddLog("[切换账号] 已勾选的账号配置不完整，队列已停止。", "OrangeRed");
            processor.TaskQueue.Clear();
            return false;
        }
        if (profiles.Length == 0)
        {
            processor.TaskQueue.Clear();
            processor.AddLog("[切换账号] 未勾选任何账号，本次队列正常结束。", changeColor: false);
            return true;
        }

        var vm = processor.ViewModel;
        DragItemViewModel row = queuedRow
            ?? DispatcherHelper.RunOnMainThread(() => vm.TaskItemViewModels.FirstOrDefault(item =>
                item.InterfaceItem?.Entry == TaskEntry && item.RunState == TaskRunState.Running)
                ?? vm.TaskItemViewModels.FirstOrDefault(IsSelectedTask));
        if (row == null) return false;

        var daily = new List<MFATask>();
        var post = new List<MFATask>();
        while (processor.TaskQueue.TryDequeue(out var task))
        {
            string entry = task.SourceItem?.InterfaceItem?.Entry;
            if (entry == null) post.Add(task);
            else if (entry != TaskEntry && entry != StartupEntry) daily.Add(task);
        }

        var token = processor.CancellationTokenSource?.Token ?? CancellationToken.None;
        processor.TaskQueue.Enqueue(new MFATask
        {
            Name = row.InterfaceItem.Name,
            Type = MFATask.MFATaskType.MAAFW,
            OwnerViewModel = vm,
            SourceItem = row,
            RunId = row.RunId,
            ContinueOnError = false,
            MaaAction = () => RunAccounts(processor, profiles, daily, token)
        });
        foreach (var task in post) processor.TaskQueue.Enqueue(task);
        return true;
    }

    private static async Task<MaaJobStatus> RunAccounts(MaaProcessor processor, AccountProfile[] profiles,
        List<MFATask> daily, CancellationToken token)
    {
        bool failed = false;
        bool globalFailure = false;
        for (int i = 0; i < profiles.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            GlobalFaults.TryRemove(processor.InstanceId, out _);
            CurrentAccounts[processor.InstanceId] = profiles[i];
            string label = $"[切换账号] 第 {i + 1}/{profiles.Length} 个账号";
            try
            {
                EnsureAdbResponsive(processor, token);
                processor.AddLog(label + "，开始进入会员登录。", changeColor: false);
                var login = processor.MaaTasker.AppendTask("AccountSwitchAuthenticate", "{}");
                var status = await Task.Run(() => login.Wait(), token);
                token.ThrowIfCancellationRequested();
                if (status != MaaJobStatus.Succeeded)
                {
                    failed = true;
                    if (GlobalFaults.TryRemove(processor.InstanceId, out var loginFault))
                    {
                        globalFailure = true;
                        processor.AddLog(label + "遇到全局设备故障，队列停止：" + loginFault, "OrangeRed");
                        break;
                    }
                    processor.AddLog(label + "未确认登录，跳过此账号的日常。", "OrangeRed");
                    continue;
                }
                AppDomain.CurrentDomain.SetData("TKFMaa.GamePrepared." + processor.InstanceId, processor.CancellationTokenSource);
                processor.AddLog(label + (daily.Count > 0 ? "已进入主页，开始日常。" : "已进入主页，本轮完成。"),
                    changeColor: false);
                foreach (var original in daily)
                {
                    token.ThrowIfCancellationRequested();
                    // MFATask.Run may change Count. Reuse the originally prepared action and options with a fresh count.
                    var accountTask = new MFATask
                    {
                        Name = original.Name, Type = original.Type, Count = original.Count,
                        MaaAction = original.MaaAction, OwnerViewModel = original.OwnerViewModel,
                        SourceItem = original.SourceItem, RunId = original.RunId, ContinueOnError = false
                    };
                    var result = await accountTask.Run(token);
                    token.ThrowIfCancellationRequested();
                    if (result.Status == MFATask.MFATaskStatus.SUCCEEDED) continue;
                    failed = true;
                    if (GlobalFaults.TryRemove(processor.InstanceId, out var dailyFault))
                    {
                        globalFailure = true;
                        processor.AddLog(label + "日常执行遇到全局设备故障，队列停止：" + dailyFault, "OrangeRed");
                        break;
                    }
                    processor.AddLog(label + (i + 1 < profiles.Length
                        ? "的日常失败，开始处理下一账号。" : "的日常失败。"), "OrangeRed");
                    break;
                }
                if (globalFailure) break;
            }
            catch (AccountGlobalFaultException ex)
            {
                globalFailure = true;
                processor.AddLog(label + "遇到全局设备故障，队列停止：" + ex.Message, "OrangeRed");
                break;
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                failed = true;
                if (GlobalFaults.TryRemove(processor.InstanceId, out var fault))
                {
                    globalFailure = true;
                    processor.AddLog(label + "执行遇到全局设备故障，队列停止：" + fault, "OrangeRed");
                    break;
                }
                processor.AddLog(label + "执行中断。", "OrangeRed");
            }
            finally
            {
                CurrentAccounts.TryRemove(processor.InstanceId, out _);
                if (globalFailure) GlobalFaults.TryRemove(processor.InstanceId, out _);
            }
        }
        token.ThrowIfCancellationRequested();
        if (globalFailure) processor.AddLog("[切换账号] 全局设备故障，未继续尝试剩余账号。", "OrangeRed");
        else if (failed) processor.AddLog("[切换账号] 所有轮次已处理，部分轮次失败。", "OrangeRed");
        else processor.AddLog("[切换账号] 所有轮次已完成。", changeColor: false);
        return failed || globalFailure ? MaaJobStatus.Failed : MaaJobStatus.Succeeded;
    }

    private static void EnsureAdbResponsive(MaaProcessor processor, CancellationToken token)
    {
        // dumpsys reaches the selected device and fails fast when the ADB transport is gone.
        _ = Foreground(processor, token);
    }

    private static bool Authenticate(IMaaContext context, MaaProcessor processor)
    {
        if (!CurrentAccounts.TryGetValue(processor.InstanceId, out var profile)) return false;
        var token = processor.CancellationTokenSource?.Token ?? CancellationToken.None;
        string current = Foreground(processor, token);
        // Reuse an already visible blank login form or provider page. A failed previous login may
        // leave populated fields, so that case falls through to one clean game restart.
        bool navigate = current == UnityActivity
            ? RunTo(context, processor, "AccountSwitchNavigate", "AccountSwitchBlankForm")
            : current == WebLoginActivity
                && RunTo(context, processor, "AccountSwitchRecoverForm", "AccountSwitchBlankForm");
        if (!navigate && !Cancelled(context, processor))
        {
            processor.AddLog("[切换账号] 当前路线未到登录页，结束并重新启动工口服一次。", changeColor: false);
            navigate = RunTo(context, processor, "AccountSwitchRestart", "AccountSwitchBlankForm");
            if (!navigate && !Cancelled(context, processor))
            {
                string afterRestart = Foreground(processor, token);
                if (afterRestart != UnityActivity && afterRestart != WebLoginActivity)
                    throw new AccountGlobalFaultException("工口服未能启动或启动后立即退出");
            }
        }
        return navigate && CompleteMemberLogin(context, processor, profile);
    }

    private static AccountProfile RecoveryProfile(MaaProcessor processor)
    {
        if (processor.ViewModel?.CurrentResource != "官服"
            || processor.ViewModel?.CurrentController != MaaControllerTypes.Adb) return null;
        if (CurrentAccounts.TryGetValue(processor.InstanceId, out var current)) return current;
        return ReadProfiles(processor, minimumCount: 0).FirstOrDefault();
    }

    private static bool CanRecoverMemberLogin(MaaProcessor processor)
    {
        try { return RecoveryProfile(processor) != null; }
        catch (InvalidOperationException) { return false; }
        catch (JsonException) { return false; }
    }

    private static bool RecoverMemberLogin(IMaaContext context, MaaProcessor processor)
    {
        var profile = RecoveryProfile(processor);
        if (profile == null || Cancelled(context, processor)) return false;
        processor.AddLog(CurrentAccounts.ContainsKey(processor.InstanceId)
            ? "[异常恢复] 检测到工口会员登录页，重新登录本轮账号。"
            : "[异常恢复] 检测到工口会员登录页，使用账号列表首项。", changeColor: false);
        if (!RunTo(context, processor, "AccountSwitchRecoverForm", "AccountSwitchBlankForm"))
        {
            processor.AddLog("[异常恢复] 未确认空白会员登录表单。", "OrangeRed");
            return false;
        }
        return CompleteMemberLogin(context, processor, profile);
    }

    private static bool CompleteMemberLogin(IMaaContext context, MaaProcessor processor, AccountProfile profile)
    {
        SliderDrags.TryRemove(processor.InstanceId, out _);
        try
        {
            return CompleteMemberLoginCore(context, processor, profile);
        }
        finally
        {
            SliderDrags.TryRemove(processor.InstanceId, out _);
        }
    }

    private static bool CompleteMemberLoginCore(IMaaContext context, MaaProcessor processor, AccountProfile profile)
    {
        var token = processor.CancellationTokenSource?.Token ?? CancellationToken.None;
        if (Cancelled(context, processor) || Foreground(processor, token) != WebLoginActivity) return false;

        // Send secrets through stdin of the selected ADB shell, never through Maa overrides, logs or host arguments.
        string input = "set -e\ninput keyevent 61\nsleep 0.25\ninput text " + Quote(profile.Email)
            + "\nsleep 0.25\ninput keyevent 61\nsleep 0.25\ninput text " + Quote(profile.Password) + "\nexit\n";
        Adb(processor, token, input);
        Task.Delay(500, token).GetAwaiter().GetResult();
        for (int attempt = 1; attempt <= MaxSliderAttempts; attempt++)
        {
            if (Cancelled(context, processor)) return false;
            bool dragged = attempt == 1
                ? DragFirstSlider(context)
                : DragCapturedSlider(context, processor);
            if (!dragged)
            {
                processor.AddLog($"[切换账号] 第 {attempt}/{MaxSliderAttempts} 次未完成滑动，继续重试。", "Orange");
                continue;
            }

            Task.Delay(SliderCheckDelayMs, token).GetAwaiter().GetResult();
            if (Cancelled(context, processor)) return false;
            bool succeeded = context.RunTask("AccountSwitchSliderSolved", "{}")?.Status == MaaJobStatus.Succeeded;
            if (!succeeded)
            {
                processor.AddLog($"[切换账号] 第 {attempt}/{MaxSliderAttempts} 次拖动后未出现对勾，不点击登录，继续重试。", "Orange");
                continue;
            }

            processor.AddLog($"[切换账号] 第 {attempt}/{MaxSliderAttempts} 次拖动后已出现对勾，点击登录。", changeColor: false);
            context.RunTask("AccountSwitchLoginErrorCheck", "{}");
            if (GlobalFaults.TryGetValue(processor.InstanceId, out _)) return false;
            var clock = Stopwatch.StartNew();
            while (!Cancelled(context, processor) && clock.Elapsed < TimeSpan.FromSeconds(12))
            {
                if (Foreground(processor, token) == UnityActivity)
                    return RunTo(context, processor, "AccountSwitchAfterLogin", "GameMainReady");
                Task.Delay(500, token).GetAwaiter().GetResult();
            }
        }
        if (!Cancelled(context, processor))
            processor.AddLog($"[切换账号] 滑块验证连续 {MaxSliderAttempts} 次未确认对勾并进入游戏，停止本账号登录。", "OrangeRed");
        return false;
    }

    private static bool DragFirstSlider(IMaaContext context)
    {
        var overrides = new JObject
        {
            ["AccountSwitchSlideCaptcha"] = new JObject { ["next"] = new JArray() }
        };
        return context.RunTask("AccountSwitchSlideCaptcha", overrides.ToString(Formatting.None))?.Status
            == MaaJobStatus.Succeeded;
    }

    private static bool DragSlider(IMaaContext context, MaaProcessor processor, in RunArgs args)
    {
        if (context.Tasker.Controller == null || args.RecognitionBox == null
            || !args.RecognitionBox.TryGetValues(out int x, out int y, out int width, out int height))
            return false;

        int endX = 374;
        using var image = new MaaImageBuffer();
        if (context.Tasker.Controller.GetCachedImage(image) && image.Width > 0)
            endX = (image.Width * 52 + 50) / 100;

        var drag = new SliderDrag(x + width / 2, y + height / 2, endX, y + height / 2);
        SliderDrags[processor.InstanceId] = drag;
        return drag.StartX >= drag.EndX || DragWithEasing(context, processor, drag);
    }

    private static bool DragCapturedSlider(IMaaContext context, MaaProcessor processor)
    {
        if (!SliderDrags.TryGetValue(processor.InstanceId, out var drag) || context.Tasker.Controller == null)
            return false;

        // The handle may turn blue after the first slide. Reuse the captured coordinates and
        // let the caller wait for the success mark; retries never recognize the handle color.
        return DragWithEasing(context, processor, drag);
    }

    private static bool LoginError(MaaProcessor processor)
    {
        GlobalFaults[processor.InstanceId] = "登录错误，请检查当前账号配置";
        processor.AddLog("[切换账号] 检测到“登录错误”，立即中止所有任务。请检查当前账号的账号和密码配置。", "OrangeRed");
        return false;
    }

    private static bool DragWithEasing(IMaaContext context, MaaProcessor processor, SliderDrag drag)
    {
        var controller = context.Tasker.Controller;
        var token = processor.CancellationTokenSource?.Token ?? CancellationToken.None;
        if (controller == null || drag.EndX <= drag.StartX) return false;

        var random = new Random(Guid.NewGuid().GetHashCode());
        bool touching = false;
        try
        {
            if (controller.TouchDown(0, drag.StartX, drag.StartY, 1).Wait() != MaaJobStatus.Succeeded)
                return false;
            touching = true;
            var clock = Stopwatch.StartNew();
            int previousX = drag.StartX;

            // Start slowly, pass the middle quickly, then ease out into the target.
            while (clock.ElapsedMilliseconds < SliderMoveDurationMs)
            {
                if (Cancelled(context, processor)) return false;
                double t = Math.Min(1.0, clock.ElapsedMilliseconds / (double)SliderMoveDurationMs);
                double eased = t < 0.5 ? 2 * t * t : 1 - Math.Pow(-2 * t + 2, 2) / 2;
                int routeX = drag.StartX + (int)Math.Round((drag.EndX - drag.StartX) * eased);
                int jitterLimit = Math.Max(1, (drag.EndX - drag.StartX) / 60);
                int x = routeX + random.Next(-jitterLimit, jitterLimit + 1);
                x = Math.Max(previousX, Math.Min(drag.EndX - 1, x));
                int y = drag.StartY + random.Next(-1, 2);
                if (controller.TouchMove(0, x, y, 1).Wait() != MaaJobStatus.Succeeded) return false;
                previousX = x;

                int remaining = SliderMoveDurationMs - (int)clock.ElapsedMilliseconds;
                if (remaining <= 10) break;
                Task.Delay(Math.Min(remaining, random.Next(30, 61)), token).GetAwaiter().GetResult();
            }

            int moveRemaining = SliderMoveDurationMs - (int)clock.ElapsedMilliseconds;
            if (moveRemaining > 0) Task.Delay(moveRemaining, token).GetAwaiter().GetResult();
            if (controller.TouchMove(0, drag.EndX, drag.StartY, 1).Wait() != MaaJobStatus.Succeeded)
                return false;

            // Keep the finger on the final point briefly so the last phase visibly decelerates.
            int holdRemaining = SliderSwipeDurationMs - (int)clock.ElapsedMilliseconds;
            if (holdRemaining > 0) Task.Delay(holdRemaining, token).GetAwaiter().GetResult();
            bool released = controller.TouchUp(0).Wait() == MaaJobStatus.Succeeded;
            touching = !released;
            return released;
        }
        finally
        {
            if (touching)
            {
                try { controller.TouchUp(0).Wait(); }
                catch { }
            }
        }
    }

    private static bool Cancelled(IMaaContext context, MaaProcessor processor) =>
        context.IsCancellationRequested || processor.CancellationTokenSource?.IsCancellationRequested == true;

    private static bool RunTo(IMaaContext context, MaaProcessor processor, string entry, string marker)
    {
        if (Cancelled(context, processor)) return false;
        var overrides = new JObject
        {
            ["CommonWaitLoading"] = new JObject { ["max_hit"] = entry == "AccountSwitchNavigate" ? 10 : 40 }
        };
        if (entry == "AccountSwitchRestart")
            overrides["AccountSwitchNavigate"] = new JObject { ["timeout"] = 65000 };
        var reset = new[] { "AccountSwitchFormReady", "AccountSwitchChooseMember", "AccountSwitchConfirmSignOut",
            "AccountSwitchConfirmTitle", "AccountSwitchOpenSignOut", "AccountSwitchOpenProviders", "AccountSwitchConfirmRollover",
            "AccountSwitchReturnTitle", "AccountSwitchOtherTab", "AccountSwitchOpenSettings", "AccountSwitchOpenMenu",
            "GameSkipStartupAnimation", "CommonWaitLoading", "GameWaitResourceCheck", "TkfmRecoveryAdvertisement",
            "GameCloseAnnouncement", "GameCloseEventSignIn", "TkfmRecoverySignIn", "GameLoginReconnect", "GameCloseSignIn",
            "AccountSwitchAuthenticatedTitle", "GameMainReady" };
        // Keep ordinary recovery and login dispatch out of the account subflow.
        // A jump-back here must return to the account state machine after a single action.
        foreach (string name in new[] { "GameLoginReconnect", "GameSkipStartupAnimation", "CommonWaitLoading",
            "GameWaitResourceCheck", "GameCloseGift", "GameCloseAnnouncement", "GameCloseEventSignIn",
            "GameCloseSignIn", "TkfmRecoveryAdvertisement", "TkfmRecoverySignIn" })
        {
            var patch = overrides[name] as JObject ?? new JObject();
            patch["next"] = new JArray();
            patch["on_error"] = new JArray();
            overrides[name] = patch;
        }
        foreach (string name in reset)
            if (context.GetHitCount(name, out var hits) && hits > 0 && !context.ClearHitCount(name)) return false;
        if (entry == "AccountSwitchAfterLogin")
        {
            if (context.GetHitCount("GameCloseGift", out var gifts) && gifts > 0
                && !context.ClearHitCount("GameCloseGift")) return false;
        }
        context.GetHitCount(marker, out var markerBefore);
        overrides["GameMainReady"] = new JObject
        {
            ["action"] = new JObject { ["type"] = "DoNothing" }, ["next"] = new JArray()
        };
        var result = context.RunTask(entry, overrides.ToString(Formatting.None));
        return !Cancelled(context, processor) && result?.Status == MaaJobStatus.Succeeded
            && context.GetHitCount(marker, out var count) && count > markerBefore;
    }

    private static string Foreground(MaaProcessor processor, CancellationToken token) => Regex.Match(
        Adb(processor, token, "dumpsys activity activities\nexit\n"),
        @"(?m)^\s*(?:topResumedActivity|mResumedActivity)\s*[:=][^\r\n]*?\s([\w.]+/[\w.$]+)").Groups[1].Value;

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    private static string Adb(MaaProcessor processor, CancellationToken token, string command)
    {
        token.ThrowIfCancellationRequested();
        var device = processor.Config.AdbDevice;
        if (!File.Exists(device.AdbPath) || string.IsNullOrWhiteSpace(device.AdbSerial))
            throw new AccountGlobalFaultException("缺少当前设备的 ADB 连接");
        var start = new ProcessStartInfo(device.AdbPath)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in new[] { "-s", device.AdbSerial, "shell", "-T" }) start.ArgumentList.Add(arg);
        Process process;
        try { process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 ADB"); }
        catch (Exception ex) { throw new AccountGlobalFaultException("无法启动 ADB", ex); }
        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            try
            {
                process.StandardInput.Write(command);
                process.StandardInput.Close();
                process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
                if (process.ExitCode != 0 || error.GetAwaiter().GetResult().Length != 0)
                    throw new InvalidOperationException("ADB 操作失败");
                return output.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (!process.HasExited) process.Kill();
                throw;
            }
            catch (AccountGlobalFaultException) { throw; }
            catch (Exception ex)
            {
                if (!process.HasExited) process.Kill();
                throw new AccountGlobalFaultException("ADB 连接不可用", ex);
            }
        }
    }

    internal static JObject ReadConfig(MaaProcessor processor)
    {
        var config = (JObject)processor.InstanceConfiguration.GetValue(ConfigKey, new JObject()).DeepClone();
        if (config.HasValues && (int?)config["version"] != 1)
            throw new InvalidOperationException("账号配置版本不受支持，请使用对应版本的助手");
        return config;
    }

    internal static JArray ReadAccounts(MaaProcessor processor)
    {
        var config = ReadConfig(processor);
        if (!config.HasValues) return new JArray();
        if (config["accounts"] is not JArray accounts)
            throw new InvalidOperationException("账号列表格式无效");
        return (JArray)accounts.DeepClone();
    }

    internal static bool IsAccountSelected(JObject account)
    {
        var selected = account?["selected"];
        if (selected == null || selected.Type == JTokenType.Null) return true;
        if (selected.Type != JTokenType.Boolean)
            throw new InvalidOperationException("账号勾选状态格式无效");
        return selected.Value<bool>();
    }

    internal static void WriteAccounts(MaaProcessor processor, JArray accounts)
    {
        processor.InstanceConfiguration.SetValue(ConfigKey, new JObject
        {
            ["version"] = 1,
            ["accounts"] = accounts.DeepClone()
        });
    }

}

internal sealed class TkfmAccountSwitchCard
{
    internal MaaProcessor Processor;
    internal Border Root;
    internal TextBlock Status;
    internal StackPanel AccountsHost;
    internal CheckBox SelectAll;
    internal Button AddAccount;
    internal string Signature;
}

internal sealed class TkfmAccountSwitchUI : IDisposable
{
    private const string CardName = "TkfmAccountSwitchSettingsCard";
    private static bool TaskListBusy() =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.TaskListGuard.IsBusy") as Func<bool>)?.Invoke() == true;

    private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly Dictionary<TaskQueueViewModel, Action<DragItemViewModel, bool>> subscriptions =
        new Dictionary<TaskQueueViewModel, Action<DragItemViewModel, bool>>();
    private readonly Dictionary<TaskQueueViewModel, DragItemViewModel> active =
        new Dictionary<TaskQueueViewModel, DragItemViewModel>();
    private readonly Dictionary<StackPanel, TkfmAccountSwitchCard> cards =
        new Dictionary<StackPanel, TkfmAccountSwitchCard>();
    private readonly Dictionary<DragItemViewModel, PropertyChangingEventHandler> selectionGuards =
        new Dictionary<DragItemViewModel, PropertyChangingEventHandler>();
    private Window editor;
    private bool disposed;
    private bool errorReported;

    internal TkfmAccountSwitchUI()
    {
        timer.Tick += Tick;
        timer.Start();
        Tick(null, EventArgs.Empty);
    }

    private static bool EditingBlocked(MaaProcessor processor) =>
        processor.IsClosed || processor.IsConnecting;

    private static bool IsAccountTask(DragItemViewModel task) =>
        task?.InterfaceItem?.Entry == TkfmAccountSwitch.TaskEntry;

    private TkfmAccountSwitchCard CreateCard(MaaProcessor processor)
    {
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
        var warning = new TextBlock
        {
            Text = TkfmAccountSwitch.WarningText,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Red,
            FontSize = 12
        };
        var selectAll = new CheckBox
        {
            Content = "全选",
            IsThreeState = true,
            MinWidth = 0,
            Margin = new Thickness(0, 4, 0, 2)
        };
        var accountsHost = new StackPanel { Spacing = 2 };
        var accountList = new ScrollViewer
        {
            Content = accountsHost,
            MaxHeight = 320,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        var add = new Button
        {
            Content = "添加新账号",
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 6, 0, 0)
        };
        var panel = new StackPanel { Spacing = 7 };
        panel.Children.Add(new TextBlock { Text = TkfmAccountSwitch.ServerText, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(warning);
        panel.Children.Add(status);
        panel.Children.Add(selectAll);
        panel.Children.Add(accountList);
        panel.Children.Add(add);
        var root = new Border
        {
            Name = CardName,
            Child = panel,
            Padding = new Thickness(12),
            Margin = new Thickness(10, 8, 10, 10),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Gray,
            CornerRadius = new CornerRadius(6)
        };
        var card = new TkfmAccountSwitchCard
        {
            Processor = processor,
            Root = root,
            Status = status,
            AccountsHost = accountsHost,
            SelectAll = selectAll,
            AddAccount = add
        };
        selectAll.Click += (_, __) => SetAllAccounts(card);
        add.Click += (_, __) => OpenEditor(processor, null);
        return card;
    }

    private void RefreshCard(StackPanel host, MaaProcessor processor, DragItemViewModel task)
    {
        if (!cards.TryGetValue(host, out var card) || !ReferenceEquals(card.Processor, processor))
        {
            card = CreateCard(processor);
            cards[host] = card;
        }
        if (!ReferenceEquals(card.Root.Parent, host)) host.Children.Add(card.Root);

        try
        {
            var accounts = TkfmAccountSwitch.ReadAccounts(processor);
            string signature = string.Join("\u001f", accounts.Select(item =>
                item is JObject account
                    ? string.Join("|", (string)account["id"] ?? "", (string)account["account"] ?? "",
                        TkfmAccountSwitch.IsAccountSelected(account))
                    : "<invalid>"));
            if (card.Signature != signature)
            {
                card.Signature = signature;
                RebuildAccounts(card, accounts);
            }

            int total = accounts.Count;
            int selected = accounts.OfType<JObject>().Count(TkfmAccountSwitch.IsAccountSelected);
            card.SelectAll.IsEnabled = total > 0;
            card.SelectAll.IsChecked = total == 0 ? false : selected == 0 ? false : selected == total ? true : null;
            card.Status.Text = total == 0
                ? "尚未添加账号；勾选“切换账号”任务时，未选择账号将直接正常结束。"
                : $"已选择 {selected}/{total} 个账号。只有勾选账号会登录并执行日常。";
            card.Status.Foreground = total > 0 && selected > 0 ? Brushes.LimeGreen : Brushes.Orange;
            card.Status.FontWeight = FontWeight.Normal;
            card.AddAccount.IsEnabled = !EditingBlocked(processor);
        }
        catch (Exception ex)
        {
            card.Signature = null;
            card.AccountsHost.Children.Clear();
            card.SelectAll.IsChecked = false;
            card.SelectAll.IsEnabled = false;
            card.Status.Text = "账号配置读取失败：" + ex.Message;
            card.Status.Foreground = Brushes.Red;
            card.Status.FontWeight = FontWeight.SemiBold;
        }
    }

    private void RebuildAccounts(TkfmAccountSwitchCard card, JArray accounts)
    {
        card.AccountsHost.Children.Clear();
        if (accounts.Count == 0)
        {
            card.AccountsHost.Children.Add(new TextBlock
            {
                Text = "账号列表为空。",
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 4, 0, 4)
            });
            return;
        }

        foreach (var token in accounts)
        {
            if (token is not JObject account)
            {
                card.AccountsHost.Children.Add(new TextBlock
                {
                    Text = "账号列表中包含无效配置项。",
                    Foreground = Brushes.Red
                });
                continue;
            }

            string id = (string)account["id"] ?? "";
            string name = ((string)account["account"] ?? "").Trim();
            if (name.Length == 0) name = "未填写账号";
            bool selected = TkfmAccountSwitch.IsAccountSelected(account);
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Margin = new Thickness(0, 1, 0, 1)
            };
            var check = new CheckBox
            {
                Content = name,
                IsChecked = selected,
                IsThreeState = false,
                MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center
            };
            var settings = new Button
            {
                Content = "⚙",
                MinWidth = 32,
                MinHeight = 30,
                Padding = new Thickness(6, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(settings, "设置账号");
            Avalonia.Automation.AutomationProperties.SetName(settings, "设置账号 " + name);
            Grid.SetColumn(check, 0);
            Grid.SetColumn(settings, 1);
            row.Children.Add(check);
            row.Children.Add(settings);
            check.IsCheckedChanged += (_, __) => SetAccountSelection(card, id, check.IsChecked == true);
            settings.Click += (_, __) => OpenEditor(card.Processor, id);
            card.AccountsHost.Children.Add(row);
        }
    }

    private void SetAccountSelection(TkfmAccountSwitchCard card, string id, bool selected)
    {
        if (disposed) return;
        try
        {
            var accounts = TkfmAccountSwitch.ReadAccounts(card.Processor);
            var account = accounts.OfType<JObject>().FirstOrDefault(item =>
                string.Equals((string)item["id"], id, StringComparison.Ordinal));
            if (account == null) throw new InvalidOperationException("账号已不存在，请重新打开设置");
            account["selected"] = selected;
            TkfmAccountSwitch.WriteAccounts(card.Processor, accounts);
            InvalidateProcessorCards(card.Processor);
            Dispatcher.UIThread.Post(() => Tick(null, EventArgs.Empty));
        }
        catch (Exception ex)
        {
            card.Processor.AddLog("[切换账号] 保存账号勾选状态失败：" + ex.Message, "OrangeRed");
            card.Signature = null;
            Dispatcher.UIThread.Post(() => Tick(null, EventArgs.Empty));
        }
    }

    private void SetAllAccounts(TkfmAccountSwitchCard card)
    {
        if (disposed) return;
        try
        {
            var accounts = TkfmAccountSwitch.ReadAccounts(card.Processor);
            var accountItems = accounts.OfType<JObject>().ToArray();
            if (accountItems.Length == 0) return;
            bool selected = accountItems.Any(account => !TkfmAccountSwitch.IsAccountSelected(account));
            foreach (var account in accountItems) account["selected"] = selected;
            TkfmAccountSwitch.WriteAccounts(card.Processor, accounts);
            InvalidateProcessorCards(card.Processor);
            Dispatcher.UIThread.Post(() => Tick(null, EventArgs.Empty));
        }
        catch (Exception ex)
        {
            card.Processor.AddLog("[切换账号] 保存全选状态失败：" + ex.Message, "OrangeRed");
            card.Signature = null;
            Dispatcher.UIThread.Post(() => Tick(null, EventArgs.Empty));
        }
    }

    private void InvalidateProcessorCards(MaaProcessor processor)
    {
        foreach (var card in cards.Values.Where(card => ReferenceEquals(card.Processor, processor)))
            card.Signature = null;
    }

    private void Tick(object sender, EventArgs args)
    {
        if (disposed || Instances.TopLevel == null || TaskListBusy()) return;
        try
        {
            RefreshSelectionGuards();
            foreach (var processor in MaaProcessor.Processors.ToArray())
            {
                var vm = processor.ViewModel;
                if (vm == null || EditingBlocked(processor)) continue;
                if (subscriptions.ContainsKey(vm)) continue;
                Action<DragItemViewModel, bool> handler = (task, visible) =>
                {
                    if (visible) active[vm] = task;
                    else if (active.TryGetValue(vm, out var selected) && ReferenceEquals(selected, task)) active.Remove(vm);
                    Dispatcher.UIThread.Post(() => Tick(null, EventArgs.Empty));
                };
                subscriptions[vm] = handler;
                vm.SetOptionRequested += handler;
                var opened = vm.TaskItemViewModels.LastOrDefault(t => t.EnableSetting);
                if (opened != null) active[vm] = opened;
            }

            var currentHosts = new HashSet<StackPanel>();
            foreach (var view in Instances.TopLevel.GetVisualDescendants().OfType<TaskQueueView>())
            {
                var vm = view.DataContext as TaskQueueViewModel;
                if (vm == null || !active.TryGetValue(vm, out var task) || !IsAccountTask(task)) continue;
                var host = view.FindControl<StackPanel>("CommonOptionSettings");
                if (host == null) continue;
                currentHosts.Add(host);
                RefreshCard(host, vm.Processor, task);
            }

            foreach (var item in cards.Where(item => !currentHosts.Contains(item.Key)).ToArray())
            {
                (item.Value.Root.Parent as Panel)?.Children.Remove(item.Value.Root);
                cards.Remove(item.Key);
            }
            foreach (var vm in subscriptions.Keys.Where(vm => !MaaProcessor.Processors.Any(p => ReferenceEquals(p.ViewModel, vm))).ToArray())
            {
                vm.SetOptionRequested -= subscriptions[vm];
                subscriptions.Remove(vm);
                active.Remove(vm);
            }
        }
        catch (Exception ex)
        {
            if (errorReported) return;
            errorReported = true;
            LoggerHelper.Warning("TKFMaa 切换账号设置未完整加载：" + ex.Message);
        }
    }

    private void RefreshSelectionGuards()
    {
        var current = MaaProcessor.Processors
            .Select(processor => processor.ViewModel)
            .Where(vm => vm != null)
            .SelectMany(vm => vm.TaskItemViewModels)
            .Where(IsAccountTask)
            .ToHashSet();

        foreach (var task in selectionGuards.Keys.Where(task => !current.Contains(task)).ToArray())
        {
            task.PropertyChanging -= selectionGuards[task];
            selectionGuards.Remove(task);
        }

        foreach (var task in current.Where(task => !selectionGuards.ContainsKey(task)))
        {
            PropertyChangingEventHandler handler = KeepManualAccountSelection;
            task.PropertyChanging += handler;
            selectionGuards[task] = handler;
        }
    }

    private void KeepManualAccountSelection(object sender, PropertyChangingEventArgs args)
    {
        if (disposed || args.PropertyName != nameof(DragItemViewModel.IsCheckedWithNull)
            || sender is not DragItemViewModel task || !IsBulkSelectionCommand()) return;

        bool? previous = task.IsCheckedWithNull;
        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed && task.IsCheckedWithNull != previous)
                task.IsCheckedWithNull = previous;
        }, DispatcherPriority.ContextIdle);
    }

    private static bool IsBulkSelectionCommand()
    {
        foreach (var frame in new StackTrace().GetFrames())
        {
            var method = frame.GetMethod();
            if (method?.DeclaringType == typeof(TaskQueueViewModel)
                && (method.Name.Contains("SelectAll") || method.Name.Contains("SelectNone")))
                return true;
        }
        return false;
    }

    private async void OpenEditor(MaaProcessor processor, string accountId)
    {
        if (disposed || EditingBlocked(processor)) return;
        if (editor != null)
        {
            editor.Activate();
            return;
        }
        try
        {
            var window = new TkfmAccountSettingsWindow(processor, accountId);
            window.Saved += () =>
            {
                InvalidateProcessorCards(processor);
                Dispatcher.UIThread.Post(() => Tick(null, EventArgs.Empty));
            };
            editor = window;
            await window.ShowDialog((Window)Instances.TopLevel);
        }
        catch (Exception ex)
        {
            processor.AddLog("[切换账号] 无法打开账号设置：" + ex.Message, "OrangeRed");
        }
        finally
        {
            editor = null;
            InvalidateProcessorCards(processor);
            Dispatcher.UIThread.Post(() => Tick(null, EventArgs.Empty));
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        timer.Stop();
        timer.Tick -= Tick;
        foreach (var pair in subscriptions) pair.Key.SetOptionRequested -= pair.Value;
        subscriptions.Clear();
        active.Clear();
        foreach (var card in cards.Values)
            (card.Root.Parent as Panel)?.Children.Remove(card.Root);
        cards.Clear();
        foreach (var pair in selectionGuards)
            pair.Key.PropertyChanging -= pair.Value;
        selectionGuards.Clear();
        editor?.Close();
    }
}

internal sealed class TkfmAccountSettingsWindow : Window
{
    private readonly MaaProcessor processor;
    private readonly string accountId;
    private readonly bool existing;
    private readonly TextBox account = new TextBox
    {
        Watermark = "工口会员邮箱（必填）",
        MaxLength = 128
    };
    private readonly TextBox password = new TextBox
    {
        Watermark = "密码（必填）",
        MaxLength = 256,
        PasswordChar = '●'
    };
    private readonly CheckBox reveal = new CheckBox { Content = "显示密码" };
    private readonly TextBlock status = new TextBlock { TextWrapping = TextWrapping.Wrap };
    private readonly Button delete;
    private bool deleteConfirm;
    private bool closed;

    internal event Action Saved;

    internal TkfmAccountSettingsWindow(MaaProcessor processor, string accountId)
    {
        this.processor = processor;
        this.accountId = accountId;
        Title = string.IsNullOrWhiteSpace(accountId) ? "切换账号 · 添加账号" : "切换账号 · 账号设置";
        Width = 560;
        Height = 390;
        MinWidth = 440;
        MinHeight = 330;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        string loadError = null;
        try
        {
            var accounts = TkfmAccountSwitch.ReadAccounts(processor);
            var current = accounts.OfType<JObject>().FirstOrDefault(item =>
                string.Equals((string)item["id"], accountId, StringComparison.Ordinal));
            if (current != null)
            {
                existing = true;
                account.Text = (string)current["account"] ?? "";
                password.Text = (string)current["password"] ?? "";
            }
        }
        catch (Exception ex)
        {
            loadError = ex.Message;
        }

        var form = new StackPanel { Spacing = 10 };
        form.Children.Add(new TextBlock { Text = TkfmAccountSwitch.ServerText, TextWrapping = TextWrapping.Wrap });
        form.Children.Add(new TextBlock
        {
            Text = "账号密码暂以明文保存在当前实例配置中，请勿分享配置文件。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Orange
        });
        form.Children.Add(new TextBlock { Text = "账号" });
        form.Children.Add(account);
        form.Children.Add(new TextBlock { Text = "密码" });
        form.Children.Add(password);
        form.Children.Add(reveal);
        form.Children.Add(status);

        var buttons = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(Button("保存", Save));
        buttons.Children.Add(Button("取消", Close));
        delete = Button("删除账号", Delete);
        delete.IsVisible = existing;
        buttons.Children.Add(delete);
        form.Children.Add(buttons);

        Content = new Border { Padding = new Thickness(20), Child = form };
        reveal.IsCheckedChanged += (_, __) => password.RevealPassword = reveal.IsChecked == true;
        KeyDown += (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Escape) return;
            Close();
            e.Handled = true;
        };
        Closed += (_, __) =>
        {
            closed = true;
            password.RevealPassword = false;
        };
        if (loadError != null) SetStatus("读取账号配置失败：" + loadError, Brushes.Red);
        else if (!existing) SetStatus("保存后会加入账号列表，并默认勾选。", Brushes.Gray);
        account.Focus();
    }

    private static Button Button(string text, Action action)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0) };
        button.Click += (_, __) => action();
        return button;
    }

    private void SetStatus(string text, IBrush color)
    {
        status.Text = text;
        status.Foreground = color;
    }

    private void Save()
    {
        if (closed) return;
        try
        {
            string name = (account.Text ?? "").Trim();
            string secret = password.Text ?? "";
            if (name.Length == 0) throw new InvalidOperationException("账号不能为空");
            if (!TkfmAccountSwitch.ValidEmail(name))
                throw new InvalidOperationException("账号须为有效的工口会员邮箱，长度不超过 128 字符");
            if (secret.Length == 0) throw new InvalidOperationException("密码不能为空");
            if (secret.Length > 256 || !TkfmAccountSwitch.ValidInput(secret))
                throw new InvalidOperationException("密码须为 1–256 个可由 ADB 输入的 ASCII 字符，且不能包含 %s");

            var accounts = TkfmAccountSwitch.ReadAccounts(processor);
            int index = FindAccount(accounts);
            if (index >= 0)
            {
                if (accounts[index] is not JObject current)
                    throw new InvalidOperationException("账号配置项格式无效");
                current["account"] = name;
                current["password"] = secret;
                current["selected"] = TkfmAccountSwitch.IsAccountSelected(current);
            }
            else
            {
                string id = Guid.NewGuid().ToString("N");
                while (accounts.OfType<JObject>().Any(item =>
                    string.Equals((string)item["id"], id, StringComparison.Ordinal)))
                    id = Guid.NewGuid().ToString("N");
                accounts.Add(new JObject
                {
                    ["id"] = id,
                    ["account"] = name,
                    ["password"] = secret,
                    ["selected"] = true
                });
            }
            TkfmAccountSwitch.WriteAccounts(processor, accounts);
            Saved?.Invoke();
            Close();
        }
        catch (Exception ex)
        {
            SetStatus("未保存：" + ex.Message, Brushes.Red);
        }
    }

    private int FindAccount(JArray accounts)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return -1;
        for (int index = 0; index < accounts.Count; index++)
            if (accounts[index] is JObject item
                && string.Equals((string)item["id"], accountId, StringComparison.Ordinal))
                return index;
        return -1;
    }

    private void Delete()
    {
        if (closed || !existing) return;
        if (!deleteConfirm)
        {
            deleteConfirm = true;
            delete.Content = "再次点击确认删除";
            SetStatus("删除后立即生效；再次点击“确认删除”。", Brushes.Orange);
            return;
        }
        try
        {
            var accounts = TkfmAccountSwitch.ReadAccounts(processor);
            int index = FindAccount(accounts);
            if (index < 0) throw new InvalidOperationException("账号已不存在");
            accounts.RemoveAt(index);
            TkfmAccountSwitch.WriteAccounts(processor, accounts);
            Saved?.Invoke();
            Close();
        }
        catch (Exception ex)
        {
            SetStatus("未删除：" + ex.Message, Brushes.Red);
        }
    }
}
