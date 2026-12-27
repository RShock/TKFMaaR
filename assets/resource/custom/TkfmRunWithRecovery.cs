using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Runtime.CompilerServices;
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
    private const string ContinueQueueFailureKey = "TKFMaa.Runtime.FailAndContinue.v1";
    private const int MaxRetryAttempts = 2;
    private const string MemberLoginObserved = "TkfmRecoveryMemberLoginObserved";
    private const string MemberLogin = "TkfmRecoveryMemberLogin";
    private const string MemberLoginSucceeded = "TkfmRecoveryMemberLoginSucceeded";
    private const string LoadingRoute = "[JumpBack]TkfmRecoveryWaitLoading";
    private const string WebPageUnavailable = "TkfmRecoveryWebPageUnavailable";
    private const string WebPageUnavailablePriority = "TkfmRecoveryWebPageUnavailablePriority";
    private const string AccountLoginWait = "AccountSwitchAfterLogin";
    private const string CastleRecovery = "TkfmRecoveryReturnCastle";
    private const string VerifiedLoginSubmit = "TkfmRecoveryVerifiedLoginSubmit";
    private const string PopupAdvertisement = "TkfmRecoveryAdvertisement";
    private const string TouchReward = "GameLoginWaitTapScreen";
    private const string Reobserve = "TkfmRecoveryReobserve";
    private enum RecoveryStage { Business, Startup, AccountNavigation, AccountForm, AccountLanding }

    private static readonly string[] PopupActions = {
        "TkfmRecoveryReturnTitle", "TkfmRecoveryAnnouncement", "TkfmRecoveryEventSignIn",
        "TkfmRecoverySignIn", TouchReward, PopupAdvertisement
    };
    private const string TimeoutRecoveryAttach = "tkfm_timeout_recovery";
    private static readonly HashSet<string> SharedRecoveryRoutes = new HashSet<string>(PopupActions)
    {
        WebPageUnavailable, WebPageUnavailablePriority, MemberLoginObserved,
        "TkfmRecoverySessionExpired", "TkfmRecoverySessionExpiredPriority", "TkfmRecoveryLoginObserved",
        "TkfmRecoveryReturnMap", "TkfmRecoveryBackButton", CastleRecovery, "TkfmRecoverySystemBack"
    };
    private static readonly ConcurrentDictionary<MaaProcessor, RunLifetime> Running = new();
    // A prepared game belongs to one queue on one native runner. Neither instance names
    // nor an old cancellation source may keep a connection alive after the queue ends.
    private static readonly ConditionalWeakTable<CancellationTokenSource, ConditionalWeakTable<MaaTasker, object>> Prepared = new();
    private static long nextRunId;

    // Never infer ownership from an instance name or an in-progress flag: both survive queue replacement.
    private enum Interrupt { None, Replaced, QueueCancelled, SkipRequested, NativeStopped, AccountFault }

    private sealed class RunLifetime
    {
        internal readonly long Id = Interlocked.Increment(ref nextRunId);
        internal readonly MaaProcessor Processor;
        internal readonly MaaTasker Tasker;
        internal readonly CancellationTokenSource Queue;

        internal RunLifetime(MaaProcessor processor)
        {
            Processor = processor;
            Tasker = processor.MaaTasker ?? throw new InvalidOperationException("缺少当前任务执行器");
            Queue = processor.CancellationTokenSource ?? throw new InvalidOperationException("缺少当前队列取消令牌");
        }

        internal bool OwnsQueue => ReferenceEquals(Queue, Processor.CancellationTokenSource)
            && ReferenceEquals(Tasker, Processor.MaaTasker);

        internal Interrupt Observe(IMaaContext context)
        {
            if (!OwnsQueue) return Interrupt.Replaced;
            if (Queue.IsCancellationRequested) return Interrupt.QueueCancelled;
            if (SkipRequested(Processor)) return Interrupt.SkipRequested;
            if (context.IsCancellationRequested) return Interrupt.NativeStopped;
            if (!context.Tasker.Equals(Tasker)) return Interrupt.Replaced;
            return Tasker.IsStopping ? Interrupt.NativeStopped : Interrupt.None;
        }
    }

    private static bool SkipRequested(MaaProcessor processor) =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.TaskPause.IsSkipping.v1") as Func<MaaProcessor, bool>)
            ?.Invoke(processor) == true;

    // This is the single read-only cancellation protocol used by independently compiled actions.
    // Missing ownership is normal for a standalone child (e.g. account navigation).
    private static bool Cancelled(IMaaContext context, MaaProcessor processor)
    {
        if (Running.TryGetValue(processor, out var run)) return run.Observe(context) != Interrupt.None;
        return context.IsCancellationRequested || processor.CancellationTokenSource?.IsCancellationRequested == true
            || processor.MaaTasker is not { } tasker || !context.Tasker.Equals(tasker)
            || tasker.IsStopping || SkipRequested(processor);
    }

    public TkfmRunWithRecovery()
    {
        AppDomain.CurrentDomain.SetData("TKFMaa.Runtime.Cancelled.v1",
            (Func<IMaaContext, MaaProcessor, bool>)Cancelled);
        AppDomain.CurrentDomain.SetData("TKFMaa.Runtime.MarkPrepared.v1",
            (Func<MaaProcessor, MaaTasker, CancellationTokenSource, bool>)MarkPrepared);
        // Cross-assembly calls carry data only. Waiting, confirmation and reset rules live here.
        AppDomain.CurrentDomain.SetData("TKFMaa.Recovery.RunAccountWait.v1",
            (Func<IMaaContext, MaaProcessor, string, string, string[], (bool Succeeded, bool Unhandled)>)RunAccountWait);
        AppDomain.CurrentDomain.SetData("TKFMaa.Recovery.ResetAccountStage",
            (Func<IMaaContext, bool>)ResetAccountStage);
        AppDomain.CurrentDomain.SetData("TKFMaa.Recovery.RecordFailure",
            (Action<IMaaContext, string, Action<MaaImageBuffer>>)RecordFailure);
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
        var processor = MaaProcessor.Processors.ToArray().FirstOrDefault(p => context.Tasker.Equals(p.MaaTasker));
        if (processor == null)
        {
            LoggerHelper.Error("TKFMaa 异常恢复：无法定位所属实例，拒绝执行任务");
            return false;
        }
        ModuleRun? module = null;
        RunLifetime? owned = null;
        try
        {
            if (Cancelled(context, processor)) return false;
            var param = JObject.Parse(args.ActionParam);
            string? mode = (string?)param["mode"];
            bool child = mode is "open_app" or "launch_game" or "resume_login" or "resume_session";
            // Standalone startup also needs an owner. A nested child borrows the active
            // lifetime, and can neither initialize the module nor decide the queue's fate.
            if (!Running.TryGetValue(processor, out var lifetime))
            {
                lifetime = new RunLifetime(processor);
                if (!Running.TryAdd(processor, lifetime)) return false;
                owned = lifetime;
            }
            if (lifetime.Observe(context) != Interrupt.None) return false;
            if (child)
            {
                return mode switch
                {
                    "open_app" => OpenGameApp(context, processor),
                    "launch_game" => context.OverridePipeline(MemberLoginOverride(processor).ToString(Formatting.None))
                        && EnsureGameRunning(context, processor),
                    "resume_login" => ResumeLogin(context),
                    "resume_session" => ResumeLogin(context, confirmedSessionError: true),
                    _ => false
                };
            }
            if (owned == null)
            {
                processor.AddLog("[异常恢复] 已有模块持有本实例，拒绝递归执行，不改动现有队列。", "OrangeRed");
                return false;
            }
            module = new ModuleRun(context, lifetime, args.NodeName, param);
            return module.Execute();
        }
        catch (Exception ex)
        {
            if (Cancelled(context, processor)) return false;
            LoggerHelper.Error("TKFMaa 恢复调度异常", ex);
            RecordFailure(context, "恢复调度失败：" + ex.Message);
            if (owned == null || module == null || module.AccountQueue || Cancelled(context, processor)) return false;
            return FinishFailure(owned, "恢复调度失败：" + ex.Message + "；不递归重启。", module.ContinueAfterFailure);
        }
        finally
        {
            // Keep the owner registered through exception handling and final queue decisions.
            if (owned != null) Running.TryRemove(processor, out _);
        }
    }

    private enum NextAction { Complete, Interrupt, ContinueQueue, Recover, Retry, SafetyStop, WebStop, Exhausted }
    private enum RecoveryAction { Stop, ReturnHome, Pause, Restart, AccountHome, AccountRestart }

    // An observation is immutable once a native job has returned. Recovery must not
    // reinterpret it after a child has modified the same counters.
    private sealed record AttemptReport(int Number, StepResult Step, Interrupt Signal,
        bool ContinueQueue, bool Safety, bool LoginInterrupted, bool WebUnavailable, bool HomeRequested);

    // These decisions have no I/O. A future monitor supplies evidence here, not another
    // exit path in each business handler. Attempt zero is the only recovery owner.
    private static NextAction Decide(AttemptReport report)
    {
        if (report.Signal != Interrupt.None || report.Step == StepResult.Interrupted) return NextAction.Interrupt;
        if (report.Step == StepResult.Succeeded) return NextAction.Complete;
        if (report.ContinueQueue) return NextAction.ContinueQueue;
        if (report.Number == 0) return NextAction.Recover;
        if (report.Safety) return NextAction.SafetyStop;
        if (report.WebUnavailable) return NextAction.WebStop;
        return report.Number < MaxRetryAttempts ? NextAction.Retry : NextAction.Exhausted;
    }

    private static RecoveryAction SelectRecovery(bool account, bool restart, AttemptReport report)
    {
        if (account && report.Safety) return RecoveryAction.Stop;
        if (account) return restart ? RecoveryAction.AccountRestart : RecoveryAction.AccountHome;
        if (report.LoginInterrupted || report.Safety)
            return restart ? RecoveryAction.Stop : RecoveryAction.Pause;
        if (report.HomeRequested && !report.WebUnavailable) return RecoveryAction.ReturnHome;
        return FallbackRecovery(restart, report.WebUnavailable);
    }

    private static RecoveryAction FallbackRecovery(bool restart, bool webUnavailable) =>
        restart || webUnavailable ? RecoveryAction.Restart : RecoveryAction.Pause;

    // One immutable policy snapshot per invocation. All retry state belongs to the Maa context,
    // never to the shared action instance or another emulator.
    private sealed class ModuleRun
    {
        private readonly IMaaContext context;
        private readonly RunLifetime lifetime;
        private readonly MaaProcessor processor;
        private readonly string wrapper, entry, label, safetyReason;
        private readonly string? initialize, resumePrepare, homePrefix, continueHit, safetyHit;
        private readonly string[] successHits;
        private readonly bool restart;
        internal bool AccountQueue { get; }
        internal bool ContinueAfterFailure { get; }

        internal ModuleRun(IMaaContext context, RunLifetime lifetime, string wrapper, JObject param)
        {
            this.context = context;
            this.lifetime = lifetime;
            processor = lifetime.Processor;
            this.wrapper = wrapper;
            AccountQueue = !string.IsNullOrEmpty(ActiveAccountId(processor));
            restart = GetFailureBehavior(processor) == RestartBehavior;
            ContinueAfterFailure = AccountQueue || processor.InstanceConfiguration.GetValue(
                ConfigurationKeys.ContinueRunningWhenError, false);
            entry = (string?)param["entry"] ?? string.Empty;
            label = (string?)param["label"] ?? wrapper;
            initialize = (string?)param["initialize"];
            resumePrepare = (string?)param["failure_resume_prepare"];
            homePrefix = (string?)param["home_retry_prefix"];
            continueHit = (string?)param["continue_queue_failure_hit"];
            safetyHit = (string?)param["non_retryable_hit"];
            safetyReason = (string?)param["non_retryable_reason"] ?? label + "尚未满足游戏内的前置条件。";
            successHits = (param["success_any_hit"] as JArray)?.Values<string>()
                .Where(name => !string.IsNullOrWhiteSpace(name)).ToArray() ?? Array.Empty<string>();
        }

        private Interrupt Interruption(bool probeDevice = false, bool requireGame = false)
        {
            var interrupt = lifetime.Observe(context);
            if (interrupt != Interrupt.None || !AccountQueue) return interrupt;
            if (AccountFault(processor, probeDevice, requireGame)) return Interrupt.AccountFault;
            // Probing ADB may have taken long enough for stop or queue replacement.
            return probeDevice ? lifetime.Observe(context) : Interrupt.None;
        }

        private bool Stopped => Interruption() != Interrupt.None;
        private void Log(string message) => processor.AddLog("[异常恢复] " + label + "：" + message, changeColor: false);

        internal bool Execute()
        {
            if (Stopped) return false;
            Prepare();
            // This is the retry boundary of one module, not a page loop. Pipeline
            // still owns every transition, including loading and popup jump-backs.
            for (int number = 0; number <= MaxRetryAttempts; number++)
            {
                if (Stopped) return false;
                var report = Attempt(number);
                var next = Decide(report);
                if (next == NextAction.Complete)
                {
                    if (number != 0) Log($"第 {number} 次重试成功。");
                    return !Stopped;
                }
                if (next == NextAction.Interrupt || Stopped)
                {
                    if (report.Signal == Interrupt.AccountFault && lifetime.Observe(context) == Interrupt.None)
                        RecordFailure(context, label + "：账号队列出现全局故障，停止重试");
                    return false;
                }
                string cause = FailureCause(report);
                LoggerHelper.Warning($"TKFMaa 恢复判定：模块={entry} 编号={lifetime.Id} 尝试={number + 1} 原因={cause} 出口={next}");
                if (next == NextAction.Recover)
                {
                    RecordFailure(context, label + "首次执行失败：" + cause);
                    if (Stopped || !Recover(report)) return false;
                    continue;
                }
                if (next != NextAction.Retry) return EndAttempt(next);
                if (AccountQueue && report.LoginInterrupted) ResetAccountMemberLogin(context);
                processor.AddLog($"[异常恢复] {label}：第 {number} 次重试仍异常，继续下一次重试。", "OrangeRed");
            }
            throw new InvalidOperationException("重试调度越过任务上限");
        }

        private bool EndAttempt(NextAction next)
        {
            switch (next)
            {
                case NextAction.ContinueQueue:
                    RecordContinueQueueFailure(context, lifetime);
                    return false;
                case NextAction.SafetyStop: return Fail(safetyReason, capture: true);
                case NextAction.WebStop: return Fail(label + "重试时网页仍无法打开，不再重放当前步骤。", capture: true);
                case NextAction.Exhausted: return Fail(label + "重试后仍异常，恢复重跑额度已用尽。", capture: true);
                default: throw new InvalidOperationException("未处理的任务出口：" + next);
            }
        }

        private void Prepare()
        {
            if (string.IsNullOrWhiteSpace(entry) || entry == wrapper || !context.GetNodeData(entry, out _))
                throw new InvalidOperationException("任务主体不存在或指向恢复入口自身：" + entry);
            Log($"开始执行（本次编号 {lifetime.Id}）。");
            if (Stopped || !ResetRecovery(context, ModuleRecoveryHits))
                throw new InvalidOperationException("无法初始化通用故障恢复计数");
            var routes = PopupRecoveryOverride(context, processor, homePrefix, continueHit);
            if (Stopped || !context.OverridePipeline(routes.ToString(Formatting.None)))
                throw new InvalidOperationException("无法安装通用弹窗恢复分支");
            // Daily reservations and consumption limits must survive every recovery and retry.
            if (!string.IsNullOrWhiteSpace(initialize)
                && !RunOnce(context, processor, initialize, InitializationOverride(processor, initialize)))
                throw new InvalidOperationException("无法初始化任务账目：" + initialize);
        }

        private AttemptReport Attempt(int number)
        {
            string patch = "{}";
            if (number > 0)
            {
                ResetNavigationHits(context);
                patch = RetryOverride(entry).ToString(Formatting.None);
                Log($"从任务入口重新执行（第 {number}/{MaxRetryAttempts} 次重试）。");
            }
            var skip = new HitWindow(context, continueHit);
            var safety = new HitWindow(context, safetyHit);
            var home = new HitWindow(context, "TkfmRecoveryReturnHomeRequested");
            ulong webBefore = WebPageFaultCount(context);
            var result = Stopped ? StepResult.Interrupted
                : number == 0 && !EnsureGameRunning(context, processor) ? StepResult.StartupFailure
                : RunStep(context, processor, entry, patch, successHits);
            // Never inspect a disposed context or probe ADB after cancellation.
            var signal = Interruption();
            if (signal != Interrupt.None || result == StepResult.Interrupted)
                return new AttemptReport(number, result, signal, false, false, false, false, false);
            bool skipStep = result != StepResult.Succeeded && skip.Advanced;
            var report = new AttemptReport(number, result, signal, skipStep, safety.Advanced,
                IncompleteMemberLogin(context), WebPageFaultCount(context) > webBefore,
                !string.IsNullOrWhiteSpace(homePrefix) && home.Advanced);
            if (number > 0 && AccountQueue && result != StepResult.Succeeded && !skipStep)
                return report with { Signal = Interruption(probeDevice: true) };
            return report;
        }

        private bool Recover(AttemptReport first)
        {
            var action = SelectRecovery(AccountQueue, restart, first);
            if (action == RecoveryAction.ReturnHome)
            {
                Log("尝试返回主页，最多使用三次安卓返回键。");
                if (TryReturnHome(context, processor)) return true;
                if (Stopped) return false;
                // The home probe may itself discover a web error. Never repeat the home probe.
                action = FallbackRecovery(restart, WebPageFaultCount(context) > 0);
            }
            string reason = first.LoginInterrupted ? label + "的会员重新登录失败。"
                : first.Safety ? safetyReason : label + "：" + FailureCause(first) + "。";
            return action switch
            {
                RecoveryAction.Stop => Fail(reason),
                RecoveryAction.Pause => ResumePaused(reason),
                RecoveryAction.Restart => RestartModule(),
                RecoveryAction.AccountHome => RecoverAccount(false),
                RecoveryAction.AccountRestart => RecoverAccount(true),
                _ => throw new InvalidOperationException("未处理的恢复策略：" + action)
            };
        }

        private bool RecoverAccount(bool restartGame)
        {
            if (Interruption(probeDevice: true) != Interrupt.None) return false;
            if (restartGame || IncompleteMemberLogin(context)) ResetAccountMemberLogin(context);
            Log(restartGame ? "结束游戏进程并重新登录（当前步骤仅一次）。" : "尝试普通恢复并确认主页。");
            bool home = restartGame ? RestartGame(context, processor)
                : TryReturnHome(context, processor, includeLoginAndPopups: true);
            if (Interruption(probeDevice: !home, requireGame: !home && restartGame) != Interrupt.None) return false;
            if (IncompleteMemberLogin(context)) ResetAccountMemberLogin(context);
            Log(home ? "已确认主页，开始重试当前步骤。" : "恢复未确认主页，按当前画面开始重试当前步骤。");
            return true;
        }

        private bool ResumePaused(string reason)
        {
            bool? resume = WaitForFailureResume(lifetime, reason);
            if (Stopped || resume == false) return false;
            if (!resume.HasValue) return Fail(reason + " 暂停服务不可用。");
            if (!RecoverAfterFailureResume(context, processor, label))
                return Fail(label + "继续后未能恢复主页。", capture: true);
            if (!string.IsNullOrWhiteSpace(resumePrepare) && !RunOnce(context, processor, resumePrepare))
                return Fail(label + "继续后未通过任务安全检查，请查看任务日志。", capture: true);
            return !Stopped;
        }

        private bool RestartModule()
        {
            processor.AddLog("[异常恢复] " + label + (WebPageFaultCount(context) > 0
                ? "：识别到网页无法打开，结束游戏进程并重新登录。" : "：结束游戏进程并重新登录。"), "OrangeRed");
            // The startup module already performs its own stop/start on reentry.
            if (wrapper == "GameLoginStart" || RestartGame(context, processor)) return true;
            return Fail(label + "的重启或登录失败。", capture: true);
        }

        private bool Fail(string reason, bool capture = false)
        {
            if (Stopped) return false;
            if (capture) RecordFailure(context, reason);
            if (Stopped) return false;
            if (!AccountQueue) return FinishFailure(lifetime, reason, ContinueAfterFailure);
            // Only the account owner decides whether to advance to the next account.
            processor.AddLog("[异常恢复] " + reason, "OrangeRed");
            return false;
        }
    }

    private static readonly string[] ModuleRecoveryHits = PopupActions.Concat(new[]
    {
        WebPageUnavailable, WebPageUnavailablePriority,
        "TkfmRecoveryLoginBegin", "TkfmRecoveryResumeLogin", "TkfmRecoveryLoginSucceeded",
        MemberLogin, MemberLoginSucceeded,
        "TkfmRecoveryLoginTapTitle", "TkfmRecoveryLoginCancelExit", "TkfmRecoveryLoginNetworkConfirm",
        "TkfmRecoveryLoginAdvertisement", "TkfmRecoveryLoginAnnouncement",
        "TkfmRecoveryLoginEventSignIn", "TkfmRecoveryLoginMonthlyCard",
        "TkfmRecoverySessionExpired", "GameCloseSignIn",
        "TkfmRecoveryBackButton", "TkfmRecoveryReturnMap", CastleRecovery, "TkfmRecoverySystemBack",
        "TkfmRecoveryReturnHomeRequested", "GameLoginBackFallback",
        "GameLoginExistingGiftFallback"
    }).ToArray();

    private static bool AccountFault(MaaProcessor processor, bool probeDevice = false, bool requireGame = false) =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.HasGlobalFault") as Func<MaaProcessor, bool, bool, bool>)
            ?.Invoke(processor, probeDevice, requireGame) == true;

    private static bool ResetRecovery(IMaaContext context, IEnumerable<string> scope)
    {
        if (context.IsCancellationRequested || context.RunTask("TkfmRecoveryResetCommon", "{}")?.Status != MaaJobStatus.Succeeded)
            return false;
        ClearHits(context, scope);
        return true;
    }

    private static bool ResetAccountStage(IMaaContext context) => ResetRecovery(context,
        new[] { CastleRecovery, "TkfmRecoverySignIn", "GameCloseSignIn", TouchReward });

    private static void ResetAccountMemberLogin(IMaaContext context) =>
        ClearHits(context, new[] { MemberLogin, MemberLoginSucceeded });

    private static void ClearHits(IMaaContext context, IEnumerable<string> names)
    {
        foreach (string name in names)
            if (HitCount(context, name) > 0 && !context.ClearHitCount(name))
                throw new InvalidOperationException("无法重置节点命中次数：" + name);
    }

    // Hits are cumulative across nested tasks. Only a change since this attempt is evidence.
    private readonly struct HitWindow
    {
        private readonly IMaaContext context;
        private readonly string? node;
        private readonly ulong before;

        internal HitWindow(IMaaContext context, string? node)
        {
            this.context = context;
            this.node = node;
            before = HitCount(context, node);
        }

        internal bool Advanced => HitCount(context, node) > before;
    }

    private static void RecordContinueQueueFailure(IMaaContext context, RunLifetime run)
    {
        var processor = run.Processor;
        const string reason = "消耗体力：已确认「限时活动」选中，未找到指定活动或关卡。";
        RecordFailure(context, reason);
        if (Cancelled(context, processor)) return;
        var continueQueue = AppDomain.CurrentDomain.GetData(ContinueQueueFailureKey)
            as Func<MaaProcessor, MaaTasker, CancellationTokenSource, string[], bool>;
        if (continueQueue?.Invoke(processor, run.Tasker, run.Queue, new[] { "DailyStaminaStart", "CustomStageStart" }) != true)
        {
            processor.AddLog("[异常恢复] " + reason + " 无法应用本次队列继续策略。", "OrangeRed");
            return;
        }
        processor.AddLog("[异常恢复] " + reason + " 当前步骤记为失败，继续下一步骤。", "OrangeRed");
    }

    private static void RecordFailure(IMaaContext context, string reason, Action<MaaImageBuffer>? observe = null)
    {
        LoggerHelper.Error("TKFMaa 任务故障：" + reason);
        try
        {
            // Freeze one frame before recovery or the next account changes the screen.
            using var image = new MaaImageBuffer();
            if (context.Tasker.Controller?.GetCachedImage(image) != true || image.IsEmpty)
            {
                LoggerHelper.Warning("故障现场无可用缓存帧。");
                return;
            }
            SaveFailureFrame(image);
            observe?.Invoke(image);
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning("读取或识别故障现场失败：" + ex.Message);
        }
    }

    private static void SaveFailureFrame(MaaImageBuffer image)
    {
        try
        {
            if (!image.TryGetEncodedData(out Stream encoded))
            {
                LoggerHelper.Warning("故障截图编码失败。");
                return;
            }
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
                    LoggerHelper.Info("故障截图：debug/on_error/" + Path.GetFileName(file));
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

    private static bool? WaitForFailureResume(RunLifetime run, string reason)
    {
        if (!run.OwnsQueue || run.Queue.IsCancellationRequested) return false;
        try
        {
            var wait = AppDomain.CurrentDomain.GetData("TKFMaa.TaskPause.WaitForFailure.v1")
                as Func<MaaProcessor, MaaTasker, CancellationTokenSource, string, bool>;
            return wait?.Invoke(run.Processor, run.Tasker, run.Queue, reason);
        }
        catch (Exception ex)
        {
            run.Processor.AddLog("[故障暂停] 暂停服务异常：" + ex.Message, "OrangeRed");
            return null;
        }
    }

    private static bool RecoverAfterFailureResume(IMaaContext context, MaaProcessor processor, string label)
    {
        processor.AddLog("[异常恢复] " + label + "：检查当前画面并尝试确认主页。", changeColor: false);
        if (IncompleteMemberLogin(context)) ResetAccountMemberLogin(context);
        if (TryReturnHome(context, processor, includeLoginAndPopups: true))
        {
            return MarkGamePrepared(processor);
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
        return MarkGamePrepared(processor);
    }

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

    // A single native job, not a whole business attempt. Every monitored child has its
    // own evidence window; the event subscription below is shared by nested children.
    private enum StepResult { Succeeded, Interrupted, StartupFailure, NativeFailure, Unhandled, WebUnavailable, MemberIncomplete, MissingCompletion }
    private enum StepOwner { Business, AccountWait }

    private static string FailureCause(AttemptReport report) => report switch
    {
        { Safety: true } => "命中业务安全限制",
        { ContinueQueue: true } => "命中单步失败后继续标记",
        { WebUnavailable: true } => "网页无法打开",
        { LoginInterrupted: true } => "会员登录接管未完成",
        { HomeRequested: true } => "已请求从主页恢复",
        { Step: StepResult.StartupFailure } => "未确认游戏就绪",
        { Step: StepResult.Unhandled } => "等待超时且通用恢复未接管",
        { Step: StepResult.MissingCompletion } => "原生任务成功但未新增完成标记",
        _ => "原生任务未成功结束"
    };

    private static StepResult RunStep(IMaaContext context, MaaProcessor processor, string entry,
        string overrides, IReadOnlyList<string> markers, StepOwner owner = StepOwner.Business)
    {
        if (Cancelled(context, processor)) return StepResult.Interrupted;
        var observed = markers.Select(name => new HitWindow(context, name)).ToArray();
        var unhandled = new HitWindow(context, "TkfmRecoveryUnhandled");
        ulong webBefore = WebPageFaultCount(context);
        bool succeeded;
        try
        {
            using var monitor = PipelineMonitor.Enter(processor);
            if (!monitor.Current(context)) return StepResult.Interrupted;
            monitor.RequireHealthy();
            succeeded = context.RunTask(entry, overrides)?.Status == MaaJobStatus.Succeeded;
            if (!monitor.Current(context)) return StepResult.Interrupted;
            monitor.RequireHealthy();
        }
        catch (MonitorFaultException) { throw; }
        catch (Exception ex)
        {
            if (Cancelled(context, processor)) return StepResult.Interrupted;
            processor.AddLog("[异常恢复] " + entry + "执行异常：" + ex.Message, "OrangeRed");
            return StepResult.NativeFailure;
        }
        // An account child must be allowed to complete its still-pending parent login.
        // This exception never exempts it from the web, cancellation or completion guards.
        if (WebPageFaultCount(context) > webBefore) return StepResult.WebUnavailable;
        if (owner == StepOwner.Business && IncompleteMemberLogin(context)) return StepResult.MemberIncomplete;
        if (!succeeded) return unhandled.Advanced ? StepResult.Unhandled : StepResult.NativeFailure;
        if (observed.Length == 0 || observed.Any(hit => hit.Advanced)) return StepResult.Succeeded;
        processor.AddLog("[异常恢复] " + entry + "返回成功，但未命中完成节点："
            + string.Join(" / ", markers) + "。安全返回主页不等于任务完成。", "OrangeRed");
        return StepResult.MissingCompletion;
    }

    private static bool RunOnce(IMaaContext context, MaaProcessor processor, string entry, string overrides = "{}") =>
        RunStep(context, processor, entry, overrides, Array.Empty<string>()) == StepResult.Succeeded;

    private static bool RunAttempt(IMaaContext context, MaaProcessor processor, string entry,
        IReadOnlyList<string> successAnyHit, string overrides = "{}") =>
        RunStep(context, processor, entry, overrides, successAnyHit) == StepResult.Succeeded;

    private static (bool Succeeded, bool Unhandled) RunAccountWait(IMaaContext context, MaaProcessor processor,
        string entry, string marker, string[] reset)
    {
        if (Cancelled(context, processor)) return default;
        var overrides = AccountPopupRecoveryOverride(context, entry);
        ClearHits(context, reset);
        var result = RunStep(context, processor, entry, overrides.ToString(Formatting.None), new[] { marker },
            StepOwner.AccountWait);
        if (result == StepResult.Interrupted || Cancelled(context, processor)) return default;
        return (result == StepResult.Succeeded, result == StepResult.Unhandled);
    }

    private sealed class MonitorFaultException : Exception
    {
        internal MonitorFaultException(string reason) : base(reason) { }
    }

    // Only the first lease attaches and only the last one detaches. The event handler
    // never waits for a lock, runs a child job, takes a screenshot or changes the queue.
    private sealed class PipelineMonitor : IDisposable
    {
        private static readonly object sync = new();
        private static readonly Dictionary<MaaTasker, PipelineMonitor> active = new();
        private readonly RunLifetime owner;
        private int leases;
        private string? fault;

        private PipelineMonitor(RunLifetime owner) { this.owner = owner; }

        internal static PipelineMonitor Enter(MaaProcessor processor)
        {
            var owner = Running.TryGetValue(processor, out var module) ? module : new RunLifetime(processor);
            lock (sync)
            {
                if (!active.TryGetValue(owner.Tasker, out var monitor))
                {
                    monitor = new PipelineMonitor(owner);
                    owner.Tasker.Callback += monitor.OnResult;
                    active.Add(owner.Tasker, monitor);
                }
                else if (!ReferenceEquals(monitor.owner.Processor, processor)
                    || !ReferenceEquals(monitor.owner.Queue, owner.Queue))
                    throw new MonitorFaultException("执行器仍由另一队列监控，拒绝跨队列复用。");
                monitor.leases++;
                return monitor;
            }
        }

        internal bool Current(IMaaContext context) => owner.Observe(context) == Interrupt.None;

        internal void RequireHealthy()
        {
            var reason = Volatile.Read(ref fault);
            if (reason != null) throw new MonitorFaultException(reason);
        }

        private void OnResult(object? sender, MaaCallbackEventArgs args)
        {
            if (args.Message is not ("Node.PipelineNode.Succeeded" or "Node.PipelineNode.Failed")
                || sender is not MaaContext context) return;
            try
            {
                if (!Current(context)) return;
                var node = JObject.Parse(args.Details)["node_details"] as JObject;
                string? name = (string?)node?["name"];
                if (string.IsNullOrEmpty(name) || !context.GetNodeData(name, out var raw)) return;
                var routes = SelectActionRoutes(JObject.Parse(raw), args.Message == "Node.PipelineNode.Failed");
                if (routes == null || !Current(context)) return;
                var patch = new JObject { [name] = new JObject { ["on_error"] = routes.DeepClone() } };
                if (!context.OverridePipeline(patch.ToString(Formatting.None)))
                    SaveFault("无法更新异常分支：" + name);
            }
            catch (Exception ex) { SaveFault("节点监控回调异常：" + ex.Message); }
        }

        private void SaveFault(string reason)
        {
            // Never throw across the native callback boundary. Surface the first fault
            // at the synchronous owner instead of silently accepting a false completion.
            Interlocked.CompareExchange(ref fault, reason, null);
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (--leases != 0) return;
                active.Remove(owner.Tasker);
                owner.Tasker.Callback -= OnResult;
            }
        }
    }

    private static JArray? SelectActionRoutes(JObject node, bool failed)
    {
        // Maa 5.14.3 reloads the node after an action result, not on recognition timeout.
        // Compare the original resolved NodeAttr objects; string overrides need not have
        // the same JSON representation as the resolved timeout routes.
        var configuration = (node["attach"] as JObject)?[TimeoutRecoveryAttach] as JObject;
        if (configuration?["original"] is not JArray original || configuration["timeout"] is not JArray timeout)
            return null;
        bool usingOriginal = JToken.DeepEquals(node["on_error"], original);
        if (failed == usingOriginal) return null;
        // A child may inherit attach but install an independent on_error. Only undo
        // our own timeout route, not the child's local safety exit or login deadline.
        if (failed && (node["on_error"] is not JArray current
            || !current.Select(RouteName).SequenceEqual(timeout.Select(RouteName), StringComparer.Ordinal))) return null;
        return failed ? original : timeout;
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
                                "GameCloseAnnouncement", "GameCloseEventSignIn", "__GameSignInTouchScreen")
                        }
                    }
                },
                ["focus"] = new JObject { ["Node.Action.Starting"] = "异常恢复：发送一次安卓返回键，然后重新确认主页。" }
            }
        };
        var routes = new JArray(LoadingRoute);
        if (includeLoginAndPopups) routes.Add("[JumpBack]" + MemberLoginObserved);
        routes.Add("TkfmRecoveryReturnHomeConfirmed");
        routes.Add(WebPageUnavailable);
        if (includeLoginAndPopups)
        {
            routes.Add("[JumpBack]TkfmRecoverySessionExpiredPriority");
            routes.Add("[JumpBack]TkfmRecoveryLoginObserved");
        }
        AddPopupRoutes(routes, new WaitPolicy(RecoveryStage.Business, false));
        routes.Add("[JumpBack]TkfmRecoveryReturnMap");
        routes.Add("[JumpBack]" + CastleRecovery);
        routes.Add("[JumpBack]TkfmRecoverySystemBack");
        overrides["TkfmRecoveryReturnHome"] = new JObject { ["next"] = routes };
        AddRecoveryActionOverrides(overrides);
        return RunAttempt(context, processor, "TkfmRecoveryReturnHome",
            new[] { "TkfmRecoveryReturnHomeConfirmed" }, overrides.ToString(Formatting.None));
    }

    private static void ResetNavigationHits(IMaaContext context, string? prefix = null)
    {
        if (!context.GetNodeData("TkfmRecoveryConfig", out var raw))
            throw new InvalidOperationException("缺少公共恢复配置");
        var config = JObject.Parse(raw)["attach"];
        // An empty deny-list would reset spending limits and already-submitted actions.
        // Reject before the first mutation; common budgets also survive older resource lists.
        if (config?["preserve_hits"] is not JArray { Count: > 0 } list
            || list.Any(hit => hit.Type != JTokenType.String || string.IsNullOrWhiteSpace((string?)hit)))
            throw new InvalidOperationException("缺少有效的重试保留计数，拒绝重置导航或重放任务");
        var preserve = new HashSet<string>(list.Values<string>(), StringComparer.Ordinal);
        if (preserve.IsSubsetOf(ModuleRecoveryHits))
            throw new InvalidOperationException("缺少业务计数保护，拒绝重放任务");
        preserve.UnionWith(ModuleRecoveryHits);
        ClearHits(context, context.Tasker.Resource.NodeList.Where(name => !preserve.Contains(name)
            && (prefix == null || name.StartsWith(prefix, StringComparison.Ordinal))));
    }

    private static JObject PopupRecoveryOverride(IMaaContext context, MaaProcessor processor, string? homeRetryPrefix,
        string? continueQueueFailureHit)
    {
        var overrides = MemberLoginOverride(processor);
        foreach (string name in context.Tasker.Resource.NodeList)
        {
            if (IsRecoveryBoundary(name) || !context.GetNodeData(name, out var raw)) continue;
            var node = JObject.Parse(raw);
            if (!IsBusinessWait(node)) continue;
            var policy = WaitPolicy.For(name, homeRetryPrefix);
            overrides[name] = RecoveryWaitOverride(policy, node, continueQueueFailureHit);
        }
        AddRecoveryActionOverrides(overrides);
        return overrides;
    }

    private static bool IsRecoveryBoundary(string name) =>
        name.StartsWith("TkfmRecovery", StringComparison.Ordinal)
        || name.StartsWith("AccountSwitch", StringComparison.Ordinal)
        || name is "GameLoginCheckExistingStartup" or "GameLoginExistingStartupAnnouncement"
            or "GameLoginStopAfterTimeout" or "TkfmTaskFailure";

    private static bool IsBusinessWait(JObject node)
    {
        if ((string)node["action"]?["param"]?["custom_action"] == "TkfmRunWithRecovery") return false;
        if (node["on_error"] is JArray { Count: > 0 }) return true;
        if (node["on_error"] is JToken error && error.Type is not (JTokenType.Array or JTokenType.Null)) return true;
        var next = NodeList(node["next"]);
        if (next.Count == 0) return false;
        return !(next.Count == 1 && RouteName(next[0]) == "TkfmTaskFailure" && (long?)node["timeout"] == 1);
    }

    // Permissions are properties of a wait, not of the task that happened to call it.
    // A form cannot borrow game navigation, and switching accounts owns the title dialog.
    private readonly record struct WaitPolicy(RecoveryStage Stage, bool FromHome)
    {
        internal static WaitPolicy For(string wait, string? homePrefix = null)
        {
            var stage = wait switch
            {
                AccountLoginWait => RecoveryStage.AccountLanding,
                "AccountSwitchNavigate" => RecoveryStage.AccountNavigation,
                "GameLoginDispatch" or "GameLoginExistingDispatch" or "GameLoginExistingReturnDispatch" => RecoveryStage.Startup,
                _ when wait.StartsWith("AccountSwitch", StringComparison.Ordinal) => RecoveryStage.AccountForm,
                _ => RecoveryStage.Business
            };
            return new WaitPolicy(stage, stage == RecoveryStage.Business && !string.IsNullOrWhiteSpace(homePrefix)
                && wait.StartsWith(homePrefix, StringComparison.Ordinal));
        }

        internal bool Landing => Stage == RecoveryStage.AccountLanding;
        internal bool LoginTakeover => Stage is RecoveryStage.Business or RecoveryStage.Startup;
        internal bool GameControls => Stage != RecoveryStage.AccountForm;
        internal bool AllowPopup(string name) => GameControls
            && !(Stage == RecoveryStage.AccountNavigation && name == "TkfmRecoveryReturnTitle");
        internal string? Recheck => !GameControls || FromHome ? null : Landing ? Reobserve : "[JumpBack]" + Reobserve;
        internal string Terminal => FromHome ? "TkfmRecoveryReturnHomeRequested" : "TkfmRecoveryUnhandled";

        internal int? Timeout(long? configured)
        {
            if (Landing) return 60000;
            // A short response window or an account form has its own time budget.
            if (LoginTakeover && (configured is null or < 0 or > 10000)) return 10000;
            return null;
        }
    }

    private static void AddPopupRoutes(JArray routes, WaitPolicy policy)
    {
        foreach (string popup in PopupActions)
            if (policy.AllowPopup(popup)) routes.Add("[JumpBack]" + popup);
    }

    private static JArray InterruptionRoutes(WaitPolicy policy)
    {
        var routes = new JArray(WebPageUnavailable);
        if (policy.LoginTakeover)
        {
            routes.Add("[JumpBack]" + MemberLoginObserved);
            routes.Add("[JumpBack]TkfmRecoverySessionExpired");
            routes.Add("[JumpBack]TkfmRecoveryLoginObserved");
        }
        if (policy.Landing) routes.Add("AccountSwitchLoginErrorCheck");
        AddPopupRoutes(routes, policy);
        if (policy.Landing) routes.Add("[JumpBack]" + VerifiedLoginSubmit);
        return routes;
    }

    private static void AddNavigationRoutes(JArray routes, WaitPolicy policy)
    {
        if (!policy.GameControls) return;
        routes.Add("[JumpBack]TkfmRecoveryReturnMap");
        if (policy.FromHome) return;
        routes.Add("[JumpBack]" + CastleRecovery);
        routes.Add("[JumpBack]TkfmRecoveryBackButton");
        // Only the explicit return-home procedure owns Android Back and its screen exclusions.
    }

    private static JArray NormalWaitRoutes(JArray next)
    {
        var normal = new JArray(LoadingRoute);
        foreach (var route in next)
        {
            string name = RouteName(route);
            if (name is "CommonWaitLoading" or "TkfmRecoveryWaitLoading") continue;
            // TOUCH SCREEN is a normal login action as well as a recovery rule.
            if (name != TouchReward && SharedRecoveryRoutes.Contains(name)) continue;
            normal.Add(route.DeepClone());
        }
        return normal;
    }

    private static bool IsExplicitExit(string name) => !SharedRecoveryRoutes.Contains(name)
        && name is not (Reobserve or VerifiedLoginSubmit or "TkfmRecoveryUnhandled" or "TkfmTaskFailure"
            or "TkfmRecoveryReturnHomeRequested" or "GameLoginStopAfterTimeout");

    private static JArray TimeoutRoutes(WaitPolicy policy, JArray original, bool hasNext, string? continueHit)
    {
        var errors = InterruptionRoutes(policy);
        // Explicit skip is checked before moving the screen. Only the policy can add shared
        // controls: copying them from an inherited on_error would undo the stage restrictions.
        if (!string.IsNullOrWhiteSpace(continueHit) && IsExplicitExit(continueHit))
            foreach (var route in original.Where(route => RouteName(route) == continueHit)) errors.Add(route.DeepClone());
        AddNavigationRoutes(errors, policy);
        foreach (var route in original)
        {
            string name = RouteName(route);
            if (name != continueHit && IsExplicitExit(name)) errors.Add(route.DeepClone());
        }
        if (hasNext && policy.Recheck is { } recheck) errors.Add(recheck);
        errors.Add(original.Any(route => RouteName(route) == "GameLoginStopAfterTimeout")
            ? "GameLoginStopAfterTimeout" : policy.Terminal);
        return errors;
    }

    private static JObject RecoveryWaitOverride(WaitPolicy policy, JObject node, string? continueHit = null)
    {
        var attach = node["attach"]?.DeepClone() as JObject ?? new JObject();
        var original = NodeList(attach[TimeoutRecoveryAttach]?["original"] ?? node["on_error"]);
        var next = NodeList(node["next"]);
        var errors = TimeoutRoutes(policy, original, next.Count > 0, continueHit);
        attach[TimeoutRecoveryAttach] = new JObject { ["timeout"] = errors, ["original"] = original };
        var patch = new JObject { ["attach"] = attach, ["on_error"] = errors.DeepClone() };
        if (next.Count == 0) return patch;
        patch["next"] = NormalWaitRoutes(next);
        if (policy.Timeout((long?)node["timeout"]) is { } timeout) patch["timeout"] = timeout;
        return patch;
    }

    private static void AddRecoveryActionOverrides(JObject overrides)
    {
        // Recoveries return to the current wait and keep the business stack and anchors.
        foreach (string popup in PopupActions)
            overrides[popup] = new JObject { ["next"] = new JArray(), ["on_error"] = new JArray() };
        overrides["GameMainReady"] = new JObject
        {
            ["action"] = new JObject { ["type"] = "DoNothing" }, ["next"] = new JArray()
        };
    }

    private static JObject AccountPopupRecoveryOverride(IMaaContext context, string entry)
    {
        // Launching or restarting the app leads to the same account-navigation wait.
        string wait = entry is "AccountSwitchLaunch" or "AccountSwitchRestart" ? "AccountSwitchNavigate" : entry;
        if (!context.GetNodeData(wait, out var raw))
            throw new InvalidOperationException("无法安装切号通用恢复分支：" + wait);
        var policy = WaitPolicy.For(wait);
        var waitOverride = RecoveryWaitOverride(policy, JObject.Parse(raw));
        var overrides = new JObject { [wait] = waitOverride };
        // Startup controls resume the owning account wait instead of entering the startup flow.
        foreach (string name in new[] { "GameSkipStartupAnimation", "GameWaitResourceCheck", "GameCloseAnnouncement",
            "GameCloseGift", "GameCloseEventSignIn", "GameCloseSignIn" })
            overrides[name] = new JObject { ["next"] = new JArray(), ["on_error"] = new JArray("TkfmTaskFailure") };
        if (policy.Landing)
        {
            // The first landing gets 60s. Repeat the same dispatch (never its submission action)
            // with short windows; JumpBack popups resume the current window, not a fresh minute.
            var probe = (JObject)waitOverride.DeepClone();
            probe["timeout"] = 2000;
            probe["rate_limit"] = 400;
            probe["attach"][TimeoutRecoveryAttach]["original"] = new JArray("TkfmTaskFailure");
            overrides[Reobserve] = probe;
        }
        AddRecoveryActionOverrides(overrides);
        return overrides;
    }

    internal static bool ResumeLogin(IMaaContext context, bool confirmedSessionError = false)
    {
        // This is a bounded child login, not a recursive business-task retry.
        // It remains available when ordinary popup/back budgets are exhausted.
        var processor = MaaProcessor.Processors.ToArray().FirstOrDefault(p => context.Tasker.Equals(p.MaaTasker));
        if (processor == null || Cancelled(context, processor) || AccountFault(processor)) return false;
        var queue = processor.CancellationTokenSource;
        if (queue == null || queue.IsCancellationRequested) return false;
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
                "GameLoginWaitTapScreen", "TkfmRecoveryReturnMap", "TkfmRecoveryBackButton", CastleRecovery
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
                var stopAccountQueue = AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.SessionRecoveryFailed.v1")
                    as Action<MaaProcessor, CancellationTokenSource>;
                stopAccountQueue?.Invoke(processor, queue);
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

    private static JObject RetryOverride(string entry)
    {
        var overrides = new JObject
        {
            ["TkfmRecoveryReturnHomeRequested"] = new JObject { ["enabled"] = false }
        };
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

    private static string GamePackage(MaaProcessor processor)
    {
        string resource = processor.ViewModel?.CurrentResource;
        return resource == "官服" ? "com.pinkcore.tkfm"
            : resource == "erolab服务器" ? "com.pinkcore.tkfm.erolabs"
            : throw new InvalidOperationException("无法确定资源类型对应的游戏包名：" + resource);
    }

    private static JObject LoginOverride(IMaaContext context, MaaProcessor processor)
    {
        string package = GamePackage(processor);
        var overrides = MemberLoginOverride(processor);
        overrides["TkfmRecoveryRestartGame"] = new JObject
        {
            ["action"] = new JObject { ["type"] = "StopApp", ["param"] = new JObject { ["package"] = package } }
        };
        foreach (string wait in new[] { "GameLoginDispatch", "GameLoginExistingDispatch", "GameLoginExistingReturnDispatch" })
        {
            if (!context.GetNodeData(wait, out var raw))
                throw new InvalidOperationException("缺少启动登录等待节点：" + wait);
            overrides[wait] = RecoveryWaitOverride(WaitPolicy.For(wait), JObject.Parse(raw));
        }
        AddRecoveryActionOverrides(overrides);
        return overrides;
    }

    private static bool GameInForeground(string adb, string serial, string package, CancellationToken token)
    {
        string activities = AdbOutput(adb, serial, "dumpsys activity activities", token);
        const string component = @"[ \t]*[:=][^\r\n]*?[ \t]([\w.]+)/";
        var current = Regex.Match(activities, @"(?m)^[ \t]*topResumedActivity" + component);
        if (!current.Success)
            current = Regex.Match(activities, @"(?m)^[ \t]*m?ResumedActivity" + component);
        if (!current.Success)
        {
            // Some emulator builds omit the resumed activity during the launcher transition.
            string windows = AdbOutput(adb, serial, "dumpsys window windows", token);
            current = Regex.Match(windows, @"(?m)^[ \t]*mCurrentFocus" + component);
        }
        return current.Success && current.Groups[1].Value == package;
    }

    private static bool OpenGameApp(IMaaContext context, MaaProcessor processor)
    {
        const int maxLaunchRetries = 2;
        try
        {
            var queueToken = processor.CancellationTokenSource?.Token
                ?? throw new InvalidOperationException("缺少当前队列取消令牌");
            var device = processor.Config.AdbDevice;
            string adb = device.AdbPath, serial = device.AdbSerial, package = GamePackage(processor);
            if (string.IsNullOrWhiteSpace(adb) || string.IsNullOrWhiteSpace(serial))
                throw new InvalidOperationException("请重新选择并连接 ADB 设备");

            // This child has no login or StopApp edge. Never replay either to retry a launch.
            var launch = new JObject
            {
                ["__GameLoginStartApp"] = new JObject
                {
                    ["action"] = new JObject { ["type"] = "StartApp", ["param"] = new JObject { ["package"] = package } }
                }
            };
            if (Cancelled(context, processor)) return false;
            processor.AddLog("[自动启动] 正在执行 StartApp，随后复查游戏前台。", changeColor: false);
            bool started = RunOnce(context, processor, "__GameLoginStartApp", launch.ToString(Formatting.None));
            if (!started && !Cancelled(context, processor))
                processor.AddLog("[自动启动] StartApp 未报告成功，正在复查游戏是否已切到前台。", "OrangeRed");

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(queueToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var token = deadline.Token;
            for (int attempt = 0; attempt <= maxLaunchRetries; attempt++)
            {
                // The native result may precede Android's foreground change in either direction.
                for (int probe = 0; probe < 5; probe++)
                {
                    if (probe > 0) Task.Delay(500, token).GetAwaiter().GetResult();
                    if (Cancelled(context, processor)) return false;
                    if (!GameInForeground(adb, serial, package, token)) continue;
                    processor.AddLog("[自动启动] 已确认所选游戏回到前台，继续识别画面。", changeColor: false);
                    return !Cancelled(context, processor);
                }
                if (Cancelled(context, processor)) return false;
                if (attempt == maxLaunchRetries) break;
                processor.AddLog($"[自动启动] 未确认游戏前台，通过 ADB 重试启动（{attempt + 1}/{maxLaunchRetries}）。",
                    changeColor: false);
                // Match the account-switch activity for the official client. Let Android resolve
                // the other channel's launcher within its own package. Neither path force-stops it.
                string target = package == "com.pinkcore.tkfm"
                    ? "-n " + package + "/com.unity3d.player.UnityPlayerActivity" : "-p " + package;
                string output = AdbOutput(adb, serial,
                    "am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER " + target
                    + " 2>&1; echo TKFM_LAUNCH_EXIT=$?", token);
                var result = Regex.Match(output, @"(?m)^TKFM_LAUNCH_EXIT=(\d+)\r?$");
                if (!result.Success) throw new InvalidOperationException("ADB 未返回完整启动结果");
                var error = Regex.Match(output, @"(?mi)^(?:Error\b|Exception\b|SecurityException\b)[^\r\n]*");
                if (error.Success || result.Groups[1].Value != "0")
                    throw new InvalidOperationException("Android 拒绝启动游戏，"
                        + (error.Success ? error.Value : "退出码 " + result.Groups[1].Value));
            }
            processor.AddLog("[自动启动] 两次补拉后仍未确认游戏前台，停止本次启动。", "OrangeRed");
        }
        catch (OperationCanceledException)
        {
            if (!Cancelled(context, processor)) processor.AddLog("[自动启动] 前台复查与重试超过 20 秒。", "OrangeRed");
        }
        catch (Exception ex)
        {
            if (!Cancelled(context, processor)) processor.AddLog("[自动启动] " + ex.Message, "OrangeRed");
        }
        return false;
    }

    private static bool EnsureGameRunning(IMaaContext context, MaaProcessor processor)
    {
        if (!Running.TryGetValue(processor, out var owner) || owner.Observe(context) != Interrupt.None) return false;
        var source = owner.Queue;
        if (Prepared.TryGetValue(source, out var runners) && runners.TryGetValue(owner.Tasker, out _)) return true;
        try
        {
            var overrides = LoginOverride(context, processor);
            string package = GamePackage(processor);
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
                if (!GameInForeground(adb, serial, package, source.Token))
                {
                    processor.AddLog("[自动启动] 游戏已运行，切回所选游戏。", changeColor: false);
                    // Resume without the cold-start login chain. LoginOverride has no GameLoginLaunch entry.
                    if (!OpenGameApp(context, processor)) return false;
                }
                // Existing processes can still be on a startup screen after returning to the foreground.
                if (!RunOnce(context, processor, "GameLoginCheckExistingStartup", overrides.ToString(Formatting.None)))
                {
                    if (!Cancelled(context, processor))
                        processor.AddLog("[自动启动] 游戏已在前台，当前启动画面处理失败。", "OrangeRed");
                    return false;
                }
                processor.AddLog("[自动启动] 已检查当前启动画面，继续执行队列任务。", changeColor: false);
            }
            if (Cancelled(context, processor)) return false;
            return MarkGamePrepared(processor);
        }
        catch (Exception ex)
        {
            if (!Cancelled(context, processor)) processor.AddLog("[自动启动] " + ex.Message, "OrangeRed");
            return false;
        }
    }

    private static bool MarkGamePrepared(MaaProcessor processor) =>
        Running.TryGetValue(processor, out var owner) && MarkPrepared(processor, owner.Tasker, owner.Queue);

    private static bool MarkPrepared(MaaProcessor processor, MaaTasker tasker, CancellationTokenSource queue)
    {
        if (queue.IsCancellationRequested || !ReferenceEquals(queue, processor.CancellationTokenSource)
            || !ReferenceEquals(tasker, processor.MaaTasker) || SkipRequested(processor) || tasker.IsStopping) return false;
        Prepared.GetValue(queue, _ => new ConditionalWeakTable<MaaTasker, object>())
            .GetValue(tasker, _ => new object());
        return true;
    }

    private static string AdbOutput(string adb, string serial, string shell, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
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

    private static bool FinishFailure(RunLifetime run, string reason, bool continueAfterFailure)
    {
        var processor = run.Processor;
        if (!run.OwnsQueue || run.Queue.IsCancellationRequested || SkipRequested(processor)) return false;
        processor.AddLog("[异常恢复] " + reason
            + (continueAfterFailure ? " 当前步骤记为失败，继续下一步骤。" : " 停止全部任务。"), "OrangeRed");
        if (!continueAfterFailure)
        {
            // Clear synchronously before returning failure, including on the first run of an old config
            // whose frontend task objects may already have captured ContinueOnError=true.
            if (run.OwnsQueue && !run.Queue.IsCancellationRequested && !SkipRequested(processor))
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
