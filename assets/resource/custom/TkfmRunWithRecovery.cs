using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MaaFramework.Binding;
using MaaFramework.Binding.Buffers;
using MaaFramework.Binding.Custom;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

// Wraps a complete module, never individual screen transitions or native event callbacks.
public sealed class TkfmRunWithRecovery : IMaaCustomAction
{
    public string Name { get; set; } = "TkfmRunWithRecovery";
    internal const string EnabledKey = "TkfmRestartFailedStep";
    internal const string FailureBehaviorKey = "TkfmFailureBehavior";
    internal const string RestartBehavior = "restart";
    internal const string PauseBehavior = "pause";
    private const string ContinueQueueFailureKey = "TKFMaa.ContinueQueueFailure";
    private const string MemberLoginObserved = "TkfmRecoveryMemberLoginObserved";
    private const string MemberLogin = "TkfmRecoveryMemberLogin";
    private const string MemberLoginSucceeded = "TkfmRecoveryMemberLoginSucceeded";
    private const string LoadingRoute = "[JumpBack]TkfmRecoveryWaitLoading";
    private const string WebPageUnavailable = "TkfmRecoveryWebPageUnavailable";
    private const string WebPageUnavailablePriority = "TkfmRecoveryWebPageUnavailablePriority";
    private const string VerifiedLoginWait = "AccountSwitchRetryLoginSubmit";
    private const string VerifiedLoginSubmit = "TkfmRecoveryVerifiedLoginSubmit";
    private const string PopupAdvertisement = "TkfmRecoveryAdvertisement";
    private static readonly string[] PopupActions = {
        "TkfmRecoveryReturnTitle", "TkfmRecoveryAnnouncement", "TkfmRecoveryEventSignIn",
        "TkfmRecoverySignIn", PopupAdvertisement
    };
    private static readonly ConcurrentDictionary<IMaaTasker, byte> Running =
        new ConcurrentDictionary<IMaaTasker, byte>();

    public TkfmRunWithRecovery()
    {
        // The frontend compiles custom actions separately. Share the override factory via a delegate.
        AppDomain.CurrentDomain.SetData("TKFMaa.AccountSwitch.PopupRecoveryOverride",
            (Func<IMaaContext, string, bool, JObject>)AccountPopupRecoveryOverride);
        Dispatcher.UIThread.Post(() =>
        {
            const string key = "TKFMaa.GameOptionsMigration";
            AppDomain.CurrentDomain.SetData("TKFMaa.AccountSwitch.RestartAllowed",
                (Func<MaaProcessor, bool>)(processor => GetFailureBehavior(processor) == RestartBehavior));
            (AppDomain.CurrentDomain.GetData(key) as IDisposable)?.Dispose();
            AppDomain.CurrentDomain.SetData(key, new TkfmGameOptionsMigration());
        });
    }

    public bool Run<T>(T context, in RunArgs args, in RunResults results) where T : IMaaContext
    {
        MaaProcessor processor = null;
        bool registered = false;
        bool continueAfterFailure = false;
        string failureBehavior = RestartBehavior;
        try
        {
            processor = MaaProcessor.Processors.ToArray().FirstOrDefault(p => context.Tasker.Equals(p.MaaTasker));
            if (processor == null)
                throw new InvalidOperationException("无法定位所属实例，拒绝执行任务");
            var param = JObject.Parse(args.ActionParam);
            if ((string)param["mode"] == "launch_game")
                return context.OverridePipeline(MemberLoginOverride(processor).ToString(Formatting.None))
                    && EnsureGameRunning(context, processor);
            // A recognized login interruption runs a bounded child state machine.
            // It does not enter or initialize the business wrapper a second time.
            if ((string)param["mode"] == "resume_login") return ResumeLogin(context);
            if ((string)param["mode"] == "resume_session") return ResumeLogin(context, confirmedSessionError: true);
            if (!Running.TryAdd(context.Tasker, 0))
                return FinishFailure(processor, "异常恢复入口发生递归，拒绝再次进入。", false);
            registered = true;

            // Read policy once per module. Runtime edits apply to later modules;
            // retries and a paused current module retain the same policy and quotas.
            failureBehavior = GetFailureBehavior(processor);
            bool accountQueue = !string.IsNullOrEmpty(ActiveAccountId(processor));
            bool restartOnFailure = failureBehavior == RestartBehavior;
            continueAfterFailure = accountQueue || processor.InstanceConfiguration.GetValue(
                ConfigurationKeys.ContinueRunningWhenError, false);
            string entry = (string)param["entry"];
            string label = (string)param["label"] ?? args.NodeName;
            string? homeRetryPrefix = (string?)param["home_retry_prefix"];
            string[] successAnyHit = (param["success_any_hit"] as JArray)?.Values<string>()
                .Where(name => !string.IsNullOrWhiteSpace(name)).ToArray() ?? Array.Empty<string>();
            if (string.IsNullOrWhiteSpace(entry) || entry == args.NodeName
                || !context.GetNodeData(entry, out var unused))
                throw new InvalidOperationException("任务主体不存在或指向恢复入口自身：" + entry);

            processor.AddLog("[异常恢复] " + label + "：开始执行。", changeColor: false);
            if (context.RunTask("TkfmRecoveryResetCommon", "{}")?.Status != MaaJobStatus.Succeeded)
                throw new InvalidOperationException("无法初始化通用故障恢复计数");
            // Install error branches on this module's context, before preparation and retries.
            // JumpBack retains the existing pipeline stack and business bookkeeping.
            foreach (string popup in new[] { "TkfmRecoveryWebPageUnavailable", "TkfmRecoveryWebPageUnavailablePriority",
                "TkfmRecoveryLoginBegin", "TkfmRecoveryResumeLogin", "TkfmRecoveryLoginSucceeded",
                MemberLogin, MemberLoginSucceeded,
                "TkfmRecoveryLoginTapTitle", "TkfmRecoveryLoginCancelExit", "TkfmRecoveryLoginNetworkConfirm",
                "TkfmRecoveryLoginAdvertisement", "TkfmRecoveryLoginAnnouncement",
                "TkfmRecoveryLoginEventSignIn", "TkfmRecoveryLoginMonthlyCard",
                "TkfmRecoveryReturnTitle",
                "TkfmRecoverySessionExpired", "TkfmRecoveryAdvertisement",
                "TkfmRecoveryAnnouncement",
                "TkfmRecoveryEventSignIn", "TkfmRecoverySignIn", "GameCloseSignIn",
                "TkfmRecoveryBackButton", "TkfmRecoveryReturnMap", "TkfmRecoverySystemBack", "TkfmRecoveryReturnHomeRequested", "GameLoginBackFallback",
                "GameLoginExistingGiftFallback" })
                if (context.GetHitCount(popup, out var popupCount) && popupCount > 0 && !context.ClearHitCount(popup))
                    throw new InvalidOperationException("无法初始化弹窗恢复额度：" + popup);
            string? continueQueueFailureHit = (string?)param["continue_queue_failure_hit"];
            if (!context.OverridePipeline(PopupRecoveryOverride(context, processor, homeRetryPrefix,
                continueQueueFailureHit).ToString(Formatting.None)))
                throw new InvalidOperationException("无法安装通用弹窗恢复分支");
            // One-time module preparation is outside both recovery attempts.
            // In particular, daily ticket reservations survive a game restart.
            string initialize = (string)param["initialize"];
            if (!string.IsNullOrWhiteSpace(initialize)
                && !RunOnce(context, processor, initialize, InitializationOverride(processor, initialize)))
                throw new InvalidOperationException("无法初始化任务账目：" + initialize);
            string? nonRetryableHit = (string?)param["non_retryable_hit"];
            ulong previousNonRetryableHits = HitCount(context, nonRetryableHit);
            ulong previousContinueQueueHits = HitCount(context, continueQueueFailureHit);
            var firstAttempt = EvaluateAttempt(context, processor,
                EnsureGameRunning(context, processor) && RunAttempt(context, processor, entry, successAnyHit),
                continueQueueFailureHit, previousContinueQueueHits);
            if (accountQueue && AccountFault(processor)) return false;
            if (firstAttempt != AttemptOutcome.Failed) return firstAttempt == AttemptOutcome.Succeeded;
            RecordFailure(context, label + "首次执行失败");
            if (accountQueue)
            {
                if (HitCount(context, nonRetryableHit) > previousNonRetryableHits) return false;
                return RetryAccountStep(context, processor, entry, label, restartOnFailure,
                    successAnyHit, continueQueueFailureHit);
            }
            bool memberLoginFailed = IncompleteMemberLogin(context);
            bool safetyStop = HitCount(context, nonRetryableHit) > previousNonRetryableHits;
            string? failureResumeReason = memberLoginFailed ? label + "的工口会员重新登录失败。"
                : safetyStop ? (string?)param["non_retryable_reason"] ?? label + "尚未满足游戏内的前置条件。"
                : null;
            if (failureResumeReason != null && restartOnFailure)
                return FinishFailure(processor, failureResumeReason, continueAfterFailure);
            bool returnedHome = false;
            if (failureResumeReason == null && !string.IsNullOrWhiteSpace(homeRetryPrefix) && WebPageFaultCount(context) == 0
                && context.GetHitCount("TkfmRecoveryReturnHomeRequested", out var returnRequests)
                && returnRequests > 0)
            {
                processor.AddLog("[异常恢复] " + label + "：尝试返回主页，最多使用三次安卓返回键。", changeColor: false);
                returnedHome = TryReturnHome(context, processor);
            }
            if (Cancelled(context, processor)) return false;

            bool webPageUnavailable = WebPageFaultCount(context) > 0;
            if (!returnedHome && !restartOnFailure && (failureResumeReason != null || !webPageUnavailable))
            {
                string reason = failureResumeReason ?? label + "执行失败。";
                bool? resume = WaitForFailureResume(processor, reason);
                if (Cancelled(context, processor) || resume == false) return false;
                if (resume == null)
                    return FinishFailure(processor, reason + " 暂停服务不可用。", continueAfterFailure);
                returnedHome = RecoverAfterFailureResume(context, processor, label);
                if (Cancelled(context, processor)) return false;
                if (!returnedHome)
                {
                    RecordFailure(context, label + "继续后未能恢复主页");
                    return FinishFailure(processor, label + "继续后未能恢复主页。", continueAfterFailure);
                }
                string? prepare = (string?)param["failure_resume_prepare"];
                if (!string.IsNullOrWhiteSpace(prepare) && !RunOnce(context, processor, prepare))
                {
                    if (Cancelled(context, processor)) return false;
                    RecordFailure(context, label + "继续后未通过任务安全检查");
                    return FinishFailure(processor, label + "继续后未通过任务安全检查，请查看任务日志。",
                        continueAfterFailure);
                }
            }

            if (!returnedHome)
            {
                processor.AddLog("[异常恢复] " + label + (webPageUnavailable
                    ? "：识别到网页无法打开，结束游戏进程并重新登录。"
                    : "：结束游戏进程并重新登录。"), "OrangeRed");
                // The login module already stops and starts the game in its own entry.
                if (args.NodeName != "GameLoginStart")
                {
                    if (!RestartGame(context, processor))
                    {
                        if (Cancelled(context, processor)) return false;
                        RecordFailure(context, label + "的重启或登录失败");
                        return FinishFailure(processor, label + "的重启或登录失败。", continueAfterFailure);
                    }
                }
            }

            // All recovery paths use the same navigation reset, entry, and completion checks.
            if (Cancelled(context, processor)) return false;
            ResetNavigationHits(context);
            string retryOverride = RetryOverride(entry).ToString(Formatting.None);
            processor.AddLog("[异常恢复] " + label + "：从任务入口重新执行（仅一次）。", changeColor: false);
            // Navigation reset also resets the selected-tab failure marker.
            var retry = EvaluateAttempt(context, processor,
                RunAttempt(context, processor, entry, successAnyHit, retryOverride), continueQueueFailureHit, 0);
            if (retry == AttemptOutcome.Succeeded)
            {
                processor.AddLog("[异常恢复] " + label + "重试成功。", changeColor: false);
                return true;
            }
            if (retry != AttemptOutcome.Failed) return false;
            RecordFailure(context, label + "重试后仍异常");
            return FinishFailure(processor, label + "重试后仍异常，恢复重跑额度已用尽。", continueAfterFailure);
        }
        catch (Exception ex)
        {
            if (processor != null && !string.IsNullOrEmpty(ActiveAccountId(processor))) return false;
            if (processor == null)
            {
                LoggerHelper.Error("TKFMaa 异常恢复：" + ex.Message);
                return false;
            }
            if (Cancelled(context, processor)) return false;
            LoggerHelper.Error("TKFMaa 恢复调度异常", ex);
            RecordFailure(context, "恢复调度失败：" + ex.Message);
            string reason = "恢复调度失败：" + ex.Message + "；不递归重启。";
            return FinishFailure(processor, reason, continueAfterFailure);
        }
        finally
        {
            if (registered) Running.TryRemove(context.Tasker, out var unused);
        }
    }

    private static bool RetryAccountStep(IMaaContext context, MaaProcessor processor, string entry, string label,
        bool restartOnFailure, IReadOnlyList<string> successAnyHit, string? continueQueueFailureHit)
    {
        if (Cancelled(context, processor) || AccountFault(processor, probeDevice: true)) return false;

        // Failed member login hits would otherwise make RunOnce reject every subsequent subtask.
        bool memberLoginInterrupted = IncompleteMemberLogin(context);
        if (restartOnFailure || memberLoginInterrupted) ResetAccountMemberLogin(context);
        bool recovered;
        if (restartOnFailure)
        {
            processor.AddLog("[异常恢复] " + label + "：结束游戏进程并重新登录（当前步骤仅一次）。", "OrangeRed");
            recovered = RestartGame(context, processor);
        }
        else
        {
            processor.AddLog("[异常恢复] " + label + "：尝试普通恢复并确认主页。", changeColor: false);
            recovered = TryReturnHome(context, processor, includeLoginAndPopups: true);
        }

        if (Cancelled(context, processor) || AccountFault(processor, probeDevice: !recovered,
            requireGame: !recovered && restartOnFailure)) return false;
        if (IncompleteMemberLogin(context))
        {
            memberLoginInterrupted = true;
            ResetAccountMemberLogin(context);
        }
        ResetNavigationHits(context);
        processor.AddLog("[异常恢复] " + label + (recovered
            ? "：已确认主页，重试当前步骤一次。" : "：恢复未确认主页，按当前画面重试当前步骤一次。"), changeColor: false);
        var retry = EvaluateAttempt(context, processor,
            RunAttempt(context, processor, entry, successAnyHit, RetryOverride(entry).ToString(Formatting.None)),
            continueQueueFailureHit, 0);
        if (Cancelled(context, processor) || AccountFault(processor, probeDevice: retry == AttemptOutcome.Failed))
            return false;
        if (retry == AttemptOutcome.Failed)
            RecordFailure(context, label + "重试后仍异常", saveScreenshot: !memberLoginInterrupted && recovered);
        return retry == AttemptOutcome.Succeeded;
    }

    private static bool AccountFault(MaaProcessor processor, bool probeDevice = false, bool requireGame = false) =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.HasGlobalFault") as Func<MaaProcessor, bool, bool, bool>)
            ?.Invoke(processor, probeDevice, requireGame) == true;

    private static void ResetAccountMemberLogin(IMaaContext context)
    {
        foreach (string node in new[] { MemberLogin, MemberLoginSucceeded })
            if (HitCount(context, node) > 0 && !context.ClearHitCount(node))
                throw new InvalidOperationException("无法初始化会员登录恢复：" + node);
    }

    private enum AttemptOutcome { Succeeded, Failed, Cancelled, ContinueQueue }

    private static AttemptOutcome EvaluateAttempt(IMaaContext context, MaaProcessor processor, bool succeeded,
        string? continueQueueFailureHit, ulong previousHits)
    {
        if (Cancelled(context, processor)) return AttemptOutcome.Cancelled;
        if (succeeded) return AttemptOutcome.Succeeded;
        if (HitCount(context, continueQueueFailureHit) <= previousHits) return AttemptOutcome.Failed;
        RecordContinueQueueFailure(context, processor);
        return AttemptOutcome.ContinueQueue;
    }

    private static void RecordContinueQueueFailure(IMaaContext context, MaaProcessor processor)
    {
        const string reason = "消耗体力：已确认「限时活动」选中，未找到指定活动或关卡。";
        RecordFailure(context, reason);
        var continueQueue = AppDomain.CurrentDomain.GetData(ContinueQueueFailureKey) as Func<MaaProcessor, bool>;
        if (continueQueue?.Invoke(processor) != true)
        {
            processor.AddLog("[异常恢复] " + reason + " 无法应用本次队列继续策略。", "OrangeRed");
            return;
        }
        processor.AddLog("[异常恢复] " + reason + " 当前步骤记为失败，继续下一步骤。", "OrangeRed");
    }

    private static void RecordFailure(IMaaContext context, string reason, bool saveScreenshot = true)
    {
        LoggerHelper.Error("TKFMaa 任务故障：" + reason);
        // The cached frame can contain the email or the password visibility control.
        if (!saveScreenshot || IncompleteMemberLogin(context)) return;
        try
        {
            // Reuse the most recent task frame before recovery leaves the failure screen.
            using var image = new MaaImageBuffer();
            if (context.Tasker.Controller?.GetCachedImage(image) != true
                || image.IsEmpty || !image.TryGetEncodedData(out Stream encoded)) return;
            using (encoded)
            {
                string directory = Path.Combine(AppPaths.InstallRoot, "debug", "on_error");
                Directory.CreateDirectory(directory);
                string file = Path.Combine(directory, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}_{Guid.NewGuid():N}_TkfmRecovery.png");
                string pending = file + ".tmp";
                try
                {
                    using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        encoded.CopyTo(output);
                    File.Move(pending, file);
                }
                finally { if (File.Exists(pending)) File.Delete(pending); }
            }
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning("保存故障现场截图失败：" + ex.Message);
        }
    }

    private static string GetFailureBehavior(MaaProcessor processor)
    {
        string configured = processor.InstanceConfiguration.GetValue(FailureBehaviorKey, string.Empty);
        if (configured.Equals(RestartBehavior, StringComparison.OrdinalIgnoreCase)
            || configured.Equals(PauseBehavior, StringComparison.OrdinalIgnoreCase))
            return configured.ToLowerInvariant();

        string migrated = processor.InstanceConfiguration.GetValue(EnabledKey, true)
            ? RestartBehavior : PauseBehavior;
        processor.InstanceConfiguration.SetValue(FailureBehaviorKey, migrated);
        return migrated;
    }

    private static bool? WaitForFailureResume(MaaProcessor processor, string reason)
    {
        try
        {
            object? service = AppDomain.CurrentDomain.GetData("TKFMaa.TaskPause.Service");
            var method = service?.GetType().GetMethod("PauseForFailure",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return method?.Invoke(service, new object[] { processor, reason }) as bool?;
        }
        catch (Exception ex)
        {
            processor.AddLog("[故障暂停] 暂停服务异常：" + (ex.InnerException?.Message ?? ex.Message), "OrangeRed");
            return null;
        }
    }

    private static bool RecoverAfterFailureResume(IMaaContext context, MaaProcessor processor, string label)
    {
        processor.AddLog("[异常恢复] " + label + "：检查当前画面并尝试确认主页。", changeColor: false);
        if (IncompleteMemberLogin(context)) ResetAccountMemberLogin(context);
        if (TryReturnHome(context, processor, includeLoginAndPopups: true))
        {
            MarkGamePrepared(processor);
            return true;
        }
        if (Cancelled(context, processor)) return false;
        if (IncompleteMemberLogin(context)) ResetAccountMemberLogin(context);
        processor.AddLog("[异常恢复] " + label + "：尚未确认主页，重启游戏并重新登录一次。", "OrangeRed");
        return RestartGame(context, processor);
    }

    private static bool RestartGame(IMaaContext context, MaaProcessor processor)
    {
        ResetNavigationHits(context, "Game");
        if (!RunAttempt(context, processor, "TkfmRecoveryRestartGame", new[] { "GameMainReady" },
            LoginOverride(context, processor).ToString(Formatting.None))) return false;
        MarkGamePrepared(processor);
        return true;
    }

    private static bool Cancelled(IMaaContext context, MaaProcessor processor) =>
        context.IsCancellationRequested || processor.CancellationTokenSource?.IsCancellationRequested == true
            || processor.MaaTasker?.IsStopping == true;

    private static ulong HitCount(IMaaContext context, string? node) =>
        !string.IsNullOrWhiteSpace(node) && context.GetHitCount(node, out var hits) ? hits : 0;

    private static ulong WebPageFaultCount(IMaaContext context) =>
        HitCount(context, "TkfmRecoveryWebPageUnavailable")
        + HitCount(context, "TkfmRecoveryWebPageUnavailablePriority");

    private static bool IncompleteMemberLogin(IMaaContext context) =>
        HitCount(context, MemberLogin) > 0 && HitCount(context, MemberLoginSucceeded) == 0;

    private static JObject MemberLoginOverride(MaaProcessor processor)
    {
        var canRecover = AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.CanRecoverMemberLogin")
            as Func<MaaProcessor, bool>;
        bool enabled = canRecover?.Invoke(processor) == true;
        return new JObject
        {
            [MemberLoginObserved] = new JObject { ["enabled"] = enabled },
            [MemberLogin] = new JObject { ["enabled"] = enabled }
        };
    }

    private static string ActiveAccountId(MaaProcessor processor) =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.ActiveAccount") as Func<MaaProcessor, string>)?.Invoke(processor);

    private static string InitializationOverride(MaaProcessor processor, string entry)
    {
        if (entry != "DailyAffairsInitialize") return "{}";
        return new JObject
        {
            [entry] = new JObject
            {
                ["action"] = new JObject
                {
                    ["param"] = new JObject
                    {
                        ["custom_action_param"] = new JObject
                        {
                            ["instance_id"] = processor.InstanceId,
                            ["account_id"] = ActiveAccountId(processor),
                            ["config_dir"] = AppPaths.ConfigDirectory,
                            ["logs_dir"] = AppPaths.LogsDirectory
                        }
                    }
                }
            }
        }.ToString(Formatting.None);
    }

    private static bool RunOnce(IMaaContext context, MaaProcessor processor, string entry, string overrides = "{}")
    {
        if (Cancelled(context, processor)) return false;
        ulong webFaultsBefore = WebPageFaultCount(context);
        try
        {
            // RunTask clones pipeline overrides while sharing hit counts/anchors. Explicitly reset only
            // navigation counts on retry; do not erase consumption limits or the purchased-stamina anchor.
            var detail = context.RunTask(entry, overrides);
            // A terminal web-error route requests the outer module's one restart.
            // Never mistake ending a nested pipeline for business completion.
            if (WebPageFaultCount(context) > webFaultsBefore || IncompleteMemberLogin(context)) return false;
            return !Cancelled(context, processor) && detail?.Status == MaaJobStatus.Succeeded;
        }
        catch (Exception ex)
        {
            if (!Cancelled(context, processor))
                processor.AddLog("[异常恢复] " + entry + "执行异常：" + ex.Message, "OrangeRed");
            return false;
        }
    }

    private static bool RunAttempt(IMaaContext context, MaaProcessor processor, string entry,
        IReadOnlyList<string> successAnyHit, string overrides = "{}")
    {
        if (successAnyHit.Count == 0) return RunOnce(context, processor, entry, overrides);

        var before = new ulong[successAnyHit.Count];
        for (int i = 0; i < successAnyHit.Count; i++)
            before[i] = HitCount(context, successAnyHit[i]);

        if (!RunOnce(context, processor, entry, overrides)) return false;
        for (int i = 0; i < successAnyHit.Count; i++)
            if (HitCount(context, successAnyHit[i]) > before[i]) return true;

        processor.AddLog("[异常恢复] " + entry + "返回成功，但未命中完成节点："
            + string.Join(" / ", successAnyHit) + "。安全返回主页不等于任务完成。", "OrangeRed");
        return false;
    }

    private static bool TryReturnHome(IMaaContext context, MaaProcessor processor, bool includeLoginAndPopups = false)
    {
        var overrides = new JObject
        {
            ["TkfmRecoverySystemBack"] = new JObject
            {
                ["recognition"] = new JObject
                {
                    ["type"] = "Custom",
                    ["param"] = new JObject
                    {
                        ["custom_recognition"] = "TaskCompletionGuard",
                        ["custom_recognition_param"] = new JObject
                        {
                            ["required"] = new JArray("__TkfmRecoveryAnyScreen"),
                            ["absent"] = new JArray("CommonMainReady", "CommonWaitLoading",
                                "TkfmRecoveryLoginTarget", "TkfmRecoveryMemberLoginTarget", "TkfmRecoveryReturnTitleTarget",
                                "TkfmRecoveryReturnMap", "GameCloseGift",
                                "GameCloseAnnouncement", "GameCloseEventSignIn", "TkfmRecoveryMonthlyCardTarget")
                        }
                    }
                },
                ["focus"] = new JObject { ["Node.Action.Starting"] = "异常恢复：发送一次安卓返回键，然后重新确认主页。" }
            }
        };
        if (includeLoginAndPopups)
        {
            overrides["TkfmRecoveryReturnHome"] = new JObject
            {
                ["next"] = new JArray("[JumpBack]TkfmRecoveryWaitLoading", "[JumpBack]" + MemberLoginObserved,
                    "TkfmRecoveryReturnHomeConfirmed", "TkfmRecoveryWebPageUnavailable",
                    "[JumpBack]TkfmRecoverySessionExpiredPriority", "[JumpBack]TkfmRecoveryLoginObserved", "[JumpBack]TkfmRecoveryReturnTitle",
                    "[JumpBack]TkfmRecoveryAnnouncement", "[JumpBack]TkfmRecoveryEventSignIn",
                    "[JumpBack]TkfmRecoverySignIn", "[JumpBack]TkfmRecoveryAdvertisement",
                    "[JumpBack]TkfmRecoveryReturnMap", "[JumpBack]TkfmRecoverySystemBack")
            };
        }
        return RunAttempt(context, processor, "TkfmRecoveryReturnHome",
            new[] { "TkfmRecoveryReturnHomeConfirmed" }, overrides.ToString(Formatting.None));
    }

    private static void ResetNavigationHits(IMaaContext context, string? prefix = null)
    {
        if (!context.GetNodeData("TkfmRecoveryConfig", out var raw))
            throw new InvalidOperationException("缺少公共恢复配置");
        var config = JObject.Parse(raw)["attach"];
        var preserve = new HashSet<string>((config?["preserve_hits"] as JArray ?? new JArray()).Values<string>());
        foreach (var name in context.Tasker.Resource.NodeList)
        {
            if (preserve.Contains(name) || (prefix != null && !name.StartsWith(prefix, StringComparison.Ordinal)))
                continue;
            if (context.GetHitCount(name, out var count) && count > 0 && !context.ClearHitCount(name))
                throw new InvalidOperationException("无法重置导航次数：" + name);
        }
    }

    private static JObject PopupRecoveryOverride(IMaaContext context, MaaProcessor processor, string? homeRetryPrefix,
        string? continueQueueFailureHit)
    {
        var overrides = MemberLoginOverride(processor);
        var observed = new[] {
            WebPageUnavailablePriority, "TkfmRecoverySessionExpiredPriority",
            "TkfmRecoveryLoginObserved"
        }.Concat(PopupActions).ToArray();
        var nodes = new Dictionary<string, JObject>();
        foreach (string name in context.Tasker.Resource.NodeList)
        {
            // Recovery branches must not recursively recover themselves. Pure recognition
            // helpers have no outgoing flow and are not task failure boundaries.
            if (name.StartsWith("TkfmRecovery", StringComparison.Ordinal)
                || name.StartsWith("AccountSwitch", StringComparison.Ordinal)
                || name is "GameLoginCheckExistingStartup" or "GameLoginExistingStartupAnnouncement" or "TkfmTaskFailure"
                || !context.GetNodeData(name, out var raw)) continue;
            nodes[name] = JObject.Parse(raw);
        }
        var responseWaits = new HashSet<string>(nodes.Where(item => IsResponseWait(item.Value))
            .Select(item => item.Key));
        foreach (var item in nodes)
        {
            string name = item.Key;
            var node = item.Value;
            if ((string)node["action"]?["param"]?["custom_action"] == "TkfmRunWithRecovery") continue;
            var next = NodeList(node["next"]);
            var original = NodeList(node["on_error"]);
            if (next.Count == 0 && original.Count == 0) continue;
            // An explicit terminal failure should leave the current game screen visible.
            if (original.Count == 0 && next.Count == 1 && RouteName(next[0]) == "TkfmTaskFailure"
                && (long?)node["timeout"] == 1) continue;
            // Ordinary pages and real ads can share the complete back button.
            // GameCloseGift additionally requires the advertisement tabs; generic
            // back navigation is only an unmatched-timeout fallback.
            var errors = new JArray("[JumpBack]" + MemberLoginObserved, WebPageUnavailable,
                "[JumpBack]TkfmRecoverySessionExpired", "[JumpBack]TkfmRecoveryLoginObserved");
            foreach (string popup in PopupActions)
                errors.Add("[JumpBack]" + popup);
            bool retryFromHome = !string.IsNullOrWhiteSpace(homeRetryPrefix)
                && name.StartsWith(homeRetryPrefix, StringComparison.Ordinal);
            foreach (var route in original.Where(route => RouteName(route) == continueQueueFailureHit))
                errors.Add(route.DeepClone());
            errors.Add("[JumpBack]TkfmRecoveryReturnMap");
            if (!retryFromHome) errors.Add("[JumpBack]TkfmRecoveryBackButton");
            if (!retryFromHome) errors.Add("[JumpBack]TkfmRecoverySystemBack");
            foreach (var route in original.Where(route => RouteName(route) != continueQueueFailureHit))
                errors.Add(route.DeepClone());
            if (retryFromHome) errors.Add("TkfmRecoveryReturnHomeRequested");
            if (retryFromHome || original.Count == 0) errors.Add("TkfmRecoveryUnhandled");
            var patch = new JObject { ["on_error"] = errors };
            if (next.Count > 0)
            {
                // The loading gate blocks even recognizable business controls under an overlay.
                // JumpBack resumes this wait without replaying its preceding action.
                next = new JArray(next.Where(route => RouteName(route) != "CommonWaitLoading"
                    && RouteName(route) != "TkfmRecoveryWaitLoading").Select(route => route.DeepClone()));
                // Each native recognition round tries business targets, then known
                // interruptions on the same frame. No hit means another round, not a click.
                // Remove the old leading priority routes before placing them after business.
                next = new JArray(next.Where(route => RouteName(route) != MemberLoginObserved
                    && !observed.Contains(RouteName(route))).Select(route => route.DeepClone()));
                next.Insert(0, new JValue("[JumpBack]" + MemberLoginObserved));
                next.Insert(0, new JValue(LoadingRoute));
                int insertion = next.Count;
                for (int i = 0; i < next.Count; i++)
                {
                    if (responseWaits.Contains(RouteName(next[i])))
                    {
                        // A bookkeeping-only wait would otherwise match every frame and
                        // conceal interruptions until its independent response timer expires.
                        insertion = i;
                        break;
                    }
                }
                foreach (string recovery in observed)
                    next.Insert(insertion++, recovery == WebPageUnavailablePriority
                        ? new JValue(recovery) : new JValue("[JumpBack]" + recovery));
                patch["next"] = next;
                // Keep shorter node-specific waits and the explicit terminal failure boundaries.
                long timeout = (long?)node["timeout"] ?? 10000;
                if (timeout < 0 || timeout > 10000 || node["timeout"] == null)
                    patch["timeout"] = 10000;
            }
            overrides[name] = patch;
        }
        // A dismissal returns to the caller's candidate list after one click.
        foreach (string popup in PopupActions)
            overrides[popup] = new JObject { ["next"] = new JArray(), ["on_error"] = new JArray() };
        // Recovery may finish a login subflow, but must never stop its parent task.
        // Only the recognized home page completes a login subflow; no advertisement is required.
        overrides["GameMainReady"] = new JObject
        {
            ["action"] = new JObject { ["type"] = "DoNothing" }, ["next"] = new JArray()
        };
        return overrides;
    }

    private static JObject AccountPopupRecoveryOverride(IMaaContext context, string entry, bool resetPopupBudget)
    {
        // Opening the app leads to the same account-navigation wait as an already running app.
        string wait = entry is "AccountSwitchLaunch" or "AccountSwitchRestart" ? "AccountSwitchNavigate" : entry;
        bool verifiedLogin = wait == VerifiedLoginWait;
        string template = verifiedLogin ? "AccountSwitchAfterLogin" : wait;
        if (!context.GetNodeData(template, out var raw))
            throw new InvalidOperationException("无法安装切号弹窗恢复分支：" + wait);

        if (resetPopupBudget && context.RunTask("TkfmRecoveryResetCommon", "{}")?.Status != MaaJobStatus.Succeeded)
            throw new InvalidOperationException("无法初始化切号通用故障恢复计数");

        var node = JObject.Parse(raw);
        var next = new JArray(WebPageUnavailablePriority, LoadingRoute);
        var errors = new JArray(WebPageUnavailable);
        if (verifiedLogin)
        {
            next.Add("AccountSwitchLoginErrorCheck");
            errors.Add("AccountSwitchLoginErrorCheck");
        }
        foreach (string popup in PopupActions)
        {
            next.Add("[JumpBack]" + popup);
            errors.Add("[JumpBack]" + popup);
        }
        // Only an already verified member login step may submit credentials.
        if (verifiedLogin) next.Add("[JumpBack]" + VerifiedLoginSubmit);
        // Only fall back to the full back button in game navigation, after known popups.
        if (wait == "AccountSwitchNavigate") errors.Add("[JumpBack]TkfmRecoveryBackButton");
        foreach (var route in NodeList(node["next"])) next.Add(route.DeepClone());
        foreach (var route in NodeList(node["on_error"])) errors.Add(route.DeepClone());
        errors.Add("TkfmRecoveryUnhandled");

        var overrides = new JObject
        {
            [wait] = new JObject { ["next"] = next, ["on_error"] = errors }
        };
        if (verifiedLogin)
        {
            overrides[wait]["timeout"] = node["timeout"]?.DeepClone() ?? new JValue(10000);
            overrides[wait]["rate_limit"] = node["rate_limit"]?.DeepClone() ?? new JValue(400);
        }
        // Each dismissal returns to the account wait via JumpBack. The common login
        // continuation would otherwise leave the sign-out/form flow or log in another account.
        foreach (string popup in PopupActions)
            overrides[popup] = new JObject { ["next"] = new JArray(), ["on_error"] = new JArray() };
        if (resetPopupBudget)
        {
            foreach (string monthlyCard in new[] { "TkfmRecoverySignIn", "GameCloseSignIn" })
                if (HitCount(context, monthlyCard) > 0 && !context.ClearHitCount(monthlyCard))
                    throw new InvalidOperationException("无法初始化切号月卡关闭次数：" + monthlyCard);
        }
        return overrides;
    }

    internal static bool ResumeLogin(IMaaContext context, bool confirmedSessionError = false)
    {
        // This is a bounded child login, not a recursive business-task retry.
        // It remains available when ordinary popup/back budgets are exhausted.
        var processor = MaaProcessor.Processors.ToArray().FirstOrDefault(p => context.Tasker.Equals(p.MaaTasker));
        if (processor == null || Cancelled(context, processor) || AccountFault(processor)) return false;
        const string networkConfirm = "TkfmRecoveryLoginNetworkConfirm";
        const string sessionBlocked = "TkfmRecoverySessionStillBlocked";
        ulong networkHitsBefore = HitCount(context, networkConfirm) + HitCount(context, sessionBlocked);
        bool succeeded = false;
        try
        {
            var overrides = new JObject();
            foreach (string name in new[] {
                "GameLoginDispatch", "GameLoginExistingDispatch", "GameLoginExistingReturnDispatch",
                "GameSkipStartupAnimation", "GameWaitResourceCheck",
                "GameCloseGift", "GameCloseAnnouncement", "GameCloseEventSignIn", "GameCloseSignIn",
                "GameLoginWaitTapScreen", "TkfmRecoveryReturnMap", "TkfmRecoveryBackButton"
            })
            {
                // No ordinary recovery branches inside this child: every action
                // returns to the dispatcher whose first candidate checks the
                // absolute deadline. Repeated loading never renews that deadline.
                overrides[name] = new JObject
                {
                    ["next"] = new JArray("TkfmRecoveryLoginDispatch"),
                    ["on_error"] = new JArray("TkfmTaskFailure"), ["timeout"] = 1000
                };
            }
            overrides["GameWaitResourceCheck"]["action"] = new JObject
            {
                ["param"] = new JObject
                {
                    ["custom_action_param"] = new JObject { ["mode"] = "login_resource_check" }
                }
            };
            // These are local login controls, so exhausted ordinary popup
            // allowances cannot hide a fresh login's announcement or card.
            // Each attempt gets bounded navigation only; no business quota is reset.
            foreach (var control in new Dictionary<string, ulong> {
                ["TkfmRecoveryLoginDispatch"] = 200,
                ["TkfmRecoveryLoginTapTitle"] = 5, ["TkfmRecoveryLoginCancelExit"] = 3,
                [networkConfirm] = 2, ["TkfmRecoveryLoginAdvertisement"] = 4,
                ["TkfmRecoveryLoginAnnouncement"] = 3, ["TkfmRecoveryLoginEventSignIn"] = 3,
                ["TkfmRecoveryLoginMonthlyCard"] = 1
            })
            {
                context.GetHitCount(control.Key, out var used);
                overrides[control.Key] = new JObject { ["max_hit"] = used + control.Value };
            }
            succeeded = RunAttempt(context, processor, "TkfmRecoveryLoginBegin",
                new[] { "TkfmRecoveryLoginSucceeded", MemberLoginSucceeded }, overrides.ToString(Formatting.None));
            if (!succeeded && !Cancelled(context, processor))
                processor.AddLog("[异常恢复] 登录接管未能确认主页；保留当前任务账目，交回故障策略处理。", "OrangeRed");
            return succeeded;
        }
        catch (Exception ex)
        {
            if (!Cancelled(context, processor))
                processor.AddLog("[异常恢复] 登录接管异常：" + ex.Message, "OrangeRed");
            return false;
        }
        finally
        {
            if (!succeeded && !Cancelled(context, processor)
                && (confirmedSessionError || HitCount(context, networkConfirm) + HitCount(context, sessionBlocked) > networkHitsBefore))
            {
                var stopAccountQueue = AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.SessionRecoveryFailed")
                    as Action<MaaProcessor>;
                stopAccountQueue?.Invoke(processor);
            }
        }
    }

    private static JArray NodeList(JToken? value) => value is JArray array
        ? (JArray)array.DeepClone() : value == null || value.Type == JTokenType.Null
            ? new JArray() : new JArray(value.DeepClone());

    private static string RouteName(JToken value)
    {
        // GetNodeData returns resolved NodeAttr objects, even for string routes
        // written in source JSON. Keep their jump_back/anchor attributes intact.
        return value.Type == JTokenType.String
            ? Regex.Replace((string)value, @"^(?:\[[^\]]+\])+", "")
            : (string)(value as JObject)?["name"] ?? string.Empty;
    }

    private static bool IsResponseWait(JObject node)
    {
        // Modules declare bookkeeping-only waits themselves. Recovery must not
        // depend on individual Python handler names or their private mode values.
        return (bool?)node["attach"]?["recovery_response_wait"] == true;
    }

    private static JObject RetryOverride(string entry)
    {
        var overrides = new JObject
        {
            ["TkfmRecoveryReturnHomeRequested"] = new JObject { ["enabled"] = false }
        };
        if (entry == "DailyShopStartAttempt")
        {
            // A game restart may rebuild navigation, but cannot issue a new shopping
            // session or replenish its scroll/purchase budgets.
            overrides["DailyShopResetExchangeSession"] = new JObject
            {
                ["action"] = new JObject { ["type"] = "DoNothing" }
            };
        }
        if (entry == "AutoBattleStartAttempt")
        {
            // This legacy entry requires a manually selected activity. Returning to the home page
            // after restart must not masquerade as successfully rebuilding that activity entry.
            overrides[entry] = new JObject
            {
                ["next"] = new JArray("RegularActivityStageListDecision"), ["timeout"] = 10000
            };
            return overrides;
        }
        // Recruitment uses per-attempt anchors shared by recovery subtasks. Navigation hit
        // counts are no longer the quota, and must never be converted back into batch counts.
        return overrides;
    }

    private static JObject LoginOverride(IMaaContext context, MaaProcessor processor)
    {
        string resource = processor.ViewModel?.CurrentResource;
        string package = resource == "官服" ? "com.pinkcore.tkfm"
            : resource == "erolab服务器" ? "com.pinkcore.tkfm.erolabs"
            : throw new InvalidOperationException("无法确定资源类型对应的游戏包名：" + resource);
        return new JObject
        {
            ["TkfmRecoveryRestartGame"] = new JObject
            {
                ["action"] = new JObject { ["type"] = "StopApp", ["param"] = new JObject { ["package"] = package } }
            },
            ["GameLoginLaunch"] = new JObject
            {
                ["action"] = new JObject { ["type"] = "StartApp", ["param"] = new JObject { ["package"] = package } }
            },
            // StopTask propagates to the parent context and would prevent rerunning the failed module.
            // Finish only this login subtask after recognizing Expedition without a known obstruction.
            ["GameMainReady"] = new JObject { ["action"] = new JObject { ["type"] = "DoNothing" }, ["next"] = new JArray() }
        };
    }

    private static bool EnsureGameRunning(IMaaContext context, MaaProcessor processor)
    {
        var source = processor.CancellationTokenSource
            ?? throw new InvalidOperationException("缺少当前队列取消令牌");
        if (ReferenceEquals(AppDomain.CurrentDomain.GetData("TKFMaa.GamePrepared." + processor.InstanceId), source)) return true;
        try
        {
            var overrides = LoginOverride(context, processor);
            string package = (string)overrides["GameLoginLaunch"]["action"]["param"]["package"];
            // Use the same active configuration as MFA's controller. The persisted value
            // may be an AdbDeviceInfo in memory, so GetValue<JObject> can return an empty default.
            var device = processor.Config.AdbDevice;
            string adb = device.AdbPath, serial = device.AdbSerial;
            if (string.IsNullOrWhiteSpace(adb) || string.IsNullOrWhiteSpace(serial))
                throw new InvalidOperationException("所选 ADB 设备配置不完整："
                    + (string.IsNullOrWhiteSpace(adb) ? "ADB 路径缺失；" : "")
                    + (string.IsNullOrWhiteSpace(serial) ? "设备地址缺失；" : "")
                    + "请重新选择并连接设备");
            // A shell always returns success after emitting a marker, so a transport failure
            // cannot be confused with the ordinary pidof exit status for a stopped game.
            string output = AdbOutput(adb, serial,
                "pidof " + package + "; echo TKFM_PID_CHECK_DONE", source.Token);
            if (!output.Contains("TKFM_PID_CHECK_DONE"))
                throw new InvalidOperationException("ADB 未返回完整游戏进程状态");
            bool running = Regex.IsMatch(output.Replace("TKFM_PID_CHECK_DONE", "").Trim(), @"^\d+(\s+\d+)*$");
            if (!running)
            {
                processor.AddLog("[自动启动] 所选游戏未运行，启动并完成登录。", changeColor: false);
                if (!RunAttempt(context, processor, "GameLoginLaunch",
                    new[] { "GameMainReady" }, overrides.ToString(Formatting.None))) return false;
            }
            else
            {
                // StartApp brings an existing Android task to the foreground without stopping it.
                string activity = AdbOutput(adb, serial, "dumpsys activity activities", source.Token);
                bool foreground = activity.Split('\n').Any(line =>
                    (line.Contains("mResumedActivity") || line.Contains("topResumedActivity"))
                    && Regex.IsMatch(line, @"\b" + Regex.Escape(package) + @"/"));
                if (!foreground)
                {
                    processor.AddLog("[自动启动] 游戏已运行，切回所选游戏。", changeColor: false);
                    var bringForward = (JObject)overrides.DeepClone();
                    bringForward["GameLoginLaunch"]["next"] = new JArray();
                    if (!RunOnce(context, processor, "GameLoginLaunch", bringForward.ToString(Formatting.None))) return false;
                }
                // Existing processes can still be on a startup screen after returning to the foreground.
                if (!RunOnce(context, processor, "GameLoginCheckExistingStartup")) return false;
                processor.AddLog("[自动启动] 已检查当前启动画面，继续执行队列任务。", changeColor: false);
            }
            if (Cancelled(context, processor)) return false;
            MarkGamePrepared(processor);
            return true;
        }
        catch (Exception ex)
        {
            if (!Cancelled(context, processor)) processor.AddLog("[自动启动] " + ex.Message, "OrangeRed");
            return false;
        }
    }

    private static void MarkGamePrepared(MaaProcessor processor)
    {
        if (processor.CancellationTokenSource != null)
            AppDomain.CurrentDomain.SetData("TKFMaa.GamePrepared." + processor.InstanceId, processor.CancellationTokenSource);
    }

    private static string AdbOutput(string adb, string serial, string shell, CancellationToken cancellation)
    {
        var info = new ProcessStartInfo(adb)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in new[] { "-s", serial, "shell", shell }) info.ArgumentList.Add(argument);
        using (var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动 ADB 状态查询"))
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            var exit = process.WaitForExitAsync();
            if (Task.WhenAny(exit, Task.Delay(10000, cancellation)).GetAwaiter().GetResult() != exit)
            {
                try { process.Kill(); } catch { }
                cancellation.ThrowIfCancellationRequested();
                throw new InvalidOperationException("ADB 状态查询超时");
            }
            exit.GetAwaiter().GetResult();
            cancellation.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new InvalidOperationException("ADB 状态查询失败：" + error.GetAwaiter().GetResult().Trim());
            return output.GetAwaiter().GetResult();
        }
    }

    private static bool FinishFailure(MaaProcessor processor, string reason, bool continueAfterFailure)
    {
        processor.AddLog("[异常恢复] " + reason
            + (continueAfterFailure ? " 当前步骤记为失败，继续下一步骤。" : " 停止全部任务。"), "OrangeRed");
        if (!continueAfterFailure)
        {
            // Clear synchronously before returning failure, including on the first run of an old config
            // whose frontend task objects may already have captured ContinueOnError=true.
            processor.TaskQueue.Clear();
        }
        return false; // Never turn a skipped or failed module into a successful result.
    }
}

// Retire saved startup rows and lift the old nested quota into the task's direct option.
// Run only when idle; selecting a resource invalidates the frontend's native tasker.
internal sealed class TkfmGameOptionsMigration : IDisposable
{
    private const string MigrationKey = "TkfmGameOptionsV2";
    private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Dictionary<MaaProcessor, JArray> snapshots = new Dictionary<MaaProcessor, JArray>();

    internal TkfmGameOptionsMigration()
    {
        foreach (var processor in MaaProcessor.Processors.ToArray())
            snapshots[processor] = (JArray)processor.InstanceConfiguration.GetValue("TaskItems", new JArray()).DeepClone();
        timer.Tick += Tick;
        timer.Start();
    }

    private void Tick(object sender, EventArgs args)
    {
        foreach (var processor in MaaProcessor.Processors.ToArray())
        {
            if (processor.IsClosed || processor.IsConnecting || processor.IsTaskRunActive
                || processor.ViewModel == null || processor.ViewModel.IsRunning || processor.TaskQueue.Count > 0) continue;
            try
            {
                var tasks = snapshots.TryGetValue(processor, out var saved) ? saved
                    : processor.InstanceConfiguration.GetValue("TaskItems", new JArray());
                if (!processor.InstanceConfiguration.GetValue("TkfmDailyAffairsOptionsV1", false))
                    MigrateDailyAffairsOptions(processor);
                if (processor.InstanceConfiguration.GetValue(MigrationKey, false))
                {
                    snapshots.Remove(processor);
                    continue;
                }
                var startup = tasks.OfType<JObject>().FirstOrDefault(t => (string)t["entry"] == "GameLoginStart");
                var server = (startup?["option"] as JArray)?.OfType<JObject>()
                    .FirstOrDefault(o => (string)o["name"] == "选择服务器");
                // Once a new resource is selected explicitly, never replace it with a legacy index.
                string resource = processor.ViewModel.CurrentResource;
                if (resource == "官服" && (int?)server?["index"] == 1)
                {
                    processor.InstanceConfiguration.SetValue(MigrationKey, true);
                    processor.ViewModel.CurrentResource = "erolab服务器";
                    // Finish row migration after resource reload has replaced the task objects.
                    processor.InstanceConfiguration.SetValue(MigrationKey, false);
                    snapshots[processor] = tasks;
                    continue;
                }
                var rows = processor.ViewModel.TaskItemViewModels;
                int recruitmentIndex = 0;
                var oldRecruitments = tasks.OfType<JObject>().Where(t => (string)t["entry"] == "DailyRecruitmentStart").ToArray();
                foreach (var row in rows.Where(t => t.InterfaceItem?.Entry == "DailyRecruitmentStart"))
                {
                    var previous = oldRecruitments.ElementAtOrDefault(recruitmentIndex++);
                    var oldCount = previous?.Descendants().OfType<JObject>()
                        .FirstOrDefault(o => (string)o["name"] == "全境征才循环次数");
                    var options = row.InterfaceItem.Option ??= new List<MaaInterface.MaaInterfaceSelectOption>();
                    options.RemoveAll(o => o.Name == "全境征才立即招募");
                    var count = options.FirstOrDefault(o => o.Name == "全境征才循环次数");
                    if (count == null)
                    {
                        count = new MaaInterface.MaaInterfaceSelectOption { Name = "全境征才循环次数" };
                        options.Add(count);
                    }
                    count.Data ??= new Dictionary<string, string>();
                    string value = (string)oldCount?["data"]?["次数"];
                    if (int.TryParse(value, out var total) && total >= 1 && total <= 100) count.Data["次数"] = value;
                    else if (!count.Data.ContainsKey("次数")) count.Data["次数"] = "4";
                    // Old task-level overrides must not resurrect either retired switch.
                    row.InterfaceItem.PipelineOverride?.Remove("DailyRecruitmentAfterSlots");
                    row.InterfaceItem.PipelineOverride?.Remove("DailyRecruitmentCollectResults");
                    row.InterfaceItem.PipelineOverride?.Remove("DailyRecruitmentCycleGate");
                }
                processor.InstanceConfiguration.SetValue(ConfigurationKeys.TaskItems,
                    rows.Where(t => !t.IsResourceOptionItem).Select(t => t.InterfaceItem).ToList());
                processor.InstanceConfiguration.SetValue(MigrationKey, true);
                snapshots.Remove(processor);
            }
            catch (Exception ex) { LoggerHelper.Warning("TKFMaa 配置迁移暂未完成：" + ex.Message); }
        }
    }

    private static void MigrateDailyAffairsOptions(MaaProcessor processor)
    {
        var names = new[] { "每日政务战争演习", "每日政务情报搜集", "每日政务商业经营" };
        var definitions = MaaProcessor.Interface?.Option;
        if (definitions == null || names.Any(name => !definitions.ContainsKey(name)))
            throw new InvalidOperationException("每日政务选项尚未加载");
        foreach (var row in processor.ViewModel.TaskItemViewModels.Where(t =>
            t.InterfaceItem?.Entry == "DailyStaminaStart" || t.InterfaceItem?.Entry == "CustomStageStart"))
        {
            var options = row.InterfaceItem.Option ??= new List<MaaInterface.MaaInterfaceSelectOption>();
            foreach (string name in names)
                if (!options.Any(option => option.Name == name))
                    options.Add(new MaaInterface.MaaInterfaceSelectOption { Name = name, Index = 0 });
        }
        processor.InstanceConfiguration.SetValue(ConfigurationKeys.TaskItems,
            processor.ViewModel.TaskItemViewModels.Where(t => !t.IsResourceOptionItem).Select(t => t.InterfaceItem).ToList());
        processor.InstanceConfiguration.SetValue("TkfmDailyAffairsOptionsV1", true);
    }

    public void Dispose() { timer.Stop(); timer.Tick -= Tick; snapshots.Clear(); }
}
