using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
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
using SkiaSharp;

// Each account uses new top-level Maa jobs, so task options are reused without sharing hit counts or anchors.
public sealed class TkfmAccountSwitch : IMaaCustomAction
{
    internal const string ConfigKey = "TkfmAccountProfilesV1";
    internal const string TaskEntry = "AccountSwitchStart";
    internal const string WarningText =
        "多账号模式下停用最速派遣。常驻门票按账号和副本分别计算两天扫荡间隔。";
    internal const string ServerText = "每个账号可单独选服，同一配置可混用工口服和 erolab（E 服）。默认跟随资源类型。";
    internal static readonly string[] ServerLabels = { "跟随资源类型", "工口服", "erolab（E 服）" };
    internal static readonly string[] ServerValues = { "", "官服", "erolab服务器" };
    internal const string SingleAccountHint =
        "确认切号后，领取体力、日常本、全境征才和领奖前两次强化每天只完成一次（05:00 重置）。不切号或状态不明时照常执行。";
    internal const string NoSelectedAccountHint = "未选中账号时，不切换账号，直接执行后续。";
    private const string ServiceKey = "TKFMaa.AccountSwitch.UI";
    private const string ProgressKey = "TKFMaa.AccountSwitch.Progress.v1";
    private const string OfficialGamePackage = "com.pinkcore.tkfm";
    private const string ErolabsGamePackage = "com.pinkcore.tkfm.erolabs";
    private const string UnityActivitySuffix = "/com.unity3d.player.UnityPlayerActivity";
    private const string OfficialWebLoginActivity = OfficialGamePackage + "/games.coresdk.util.WebViewController";
    private const string StartupEntry = "GameLoginStart";
    private const int SliderSwipeDurationMs = 800;
    private const int SliderMoveDurationMs = 700;
    private const int MaxSliderAttempts = 50;

    private enum AccountRecoveryResult { Unconfirmed, BlankForm, LoginFailed }
    private enum ErolabsPage { Unknown, Selector, Form, Captcha }
    // The left puzzle piece and handle are static. These are their centers in the 720x1280 baseline.
    // The target coordinates use the square body's bottom-right corner, not the handle center.
    private const int SliderHandleCenterX = 268;
    private const int SliderHandleCenterY = 786;
    private const int SliderPuzzleSquareHalfWidth = 25;
    private const int SliderPuzzleSquareWidth = SliderPuzzleSquareHalfWidth * 2;
    // One eighth of the square body still under-travels on wider drags; apply two eighths.
    private const int SliderHorizontalCorrectionX = SliderPuzzleSquareWidth / 4;
    private const int SliderSourceCornerY = 717;
    private const int SliderFallbackEndX = 396;
    private const int SliderBaselineWidth = 720;
    private const int SliderBaselineHeight = 1280;
    // Recognition must never sample the static half of the captcha.
    private const int SliderDetectionMinX = SliderBaselineWidth / 2;
    private const int SliderTargetSearchMinX = 388;
    private const int SliderTargetSearchMaxX = 458;
    private const int SliderTargetSearchMinY = 650;
    private const int SliderTargetSearchMaxY = 728;
    private const int SliderPuzzleRingRadius = 2;
    private const int SliderScaledHandleMinWidth = 75;
    private const double SliderScaledLayoutScale = 1.7;
    private const int SliderScaledHandleCenterX = 205;
    private const int SliderScaledHandleCenterY = 875;
    private const int SliderScaledTargetSearchMinX = 330;
    private const int SliderScaledTargetSearchMaxX = 530;
    private const int SliderScaledTargetSearchMinY = 700;
    private const int SliderScaledTargetSearchMaxY = 850;
    private const int SliderScaledDetectionMinX = 300;
    private const double SliderHandleRetryThreshold = 0.9;
    private const string SliderPuzzleMaskFile = "SliderPuzzleMask.png";
    private const string SliderScaledPuzzleMaskFile = "SliderPuzzleMaskScaled720.png";
    // The overlay is semi-transparent white. The inner boundary ring must stay bright,
    // while the ring gain rejects similarly shaped contrast inside the artwork.
    private const double SliderPuzzleMinimumInnerMean = 190;
    private const double SliderPuzzleMinimumRingGain = 10;
    // Erolabs 图像验证：720 基准下拼图块右缘固定在 x≈249，手柄右移量约按 0.875 映射到拼图块位移。
    // 结束时略微上移 2 像素，确保浏览器收到的纵向轨迹不是全零。
    private const double ErolabsSliderHandleCenterX = 200;
    private const double ErolabsSliderHandleCenterY = 866;
    private const double ErolabsSliderHandleEndY = 864;
    private const double ErolabsSliderSourceRightX = 249;
    private const double ErolabsSliderPieceTravelRatio = 0.875;
    private const double ErolabsSliderRightCompensationX = 5;
    private const int ErolabsSliderSearchMinX = 330;
    private const int ErolabsSliderSearchMaxX = 525;
    private const int ErolabsSliderSearchMinY = 620;
    private const int ErolabsSliderSearchMaxY = 780;
    private const int ErolabsSliderDetectionMinX = 300;
    private const int ErolabsMaxSliderAttempts = 8;
    // Queue ownership is not the persisted instance id. Only the display snapshot
    // can outlive a run; credentials and faults belong to that run's cancellation source.
    private static readonly ConditionalWeakTable<MaaProcessor, ConditionalWeakTable<CancellationTokenSource, AccountExecution>> Executions = new();
    private static readonly ConditionalWeakTable<MaaProcessor, AccountDisplay> Displays = new();

    private sealed class AccountDisplay
    {
        internal volatile AccountRunProgress Progress;
    }

    private sealed class AccountExecution
    {
        internal readonly CancellationTokenSource Queue;
        internal readonly CancellationToken Token;
        internal readonly MaaTasker Tasker;
        internal volatile AccountProfile Profile;
        internal volatile bool LoginConfirmed;
        internal volatile bool AffairsConfirmed;
        internal volatile string TaskDay;
        private string fault;
        internal string Fault => Volatile.Read(ref fault);

        internal AccountExecution(MaaProcessor processor, CancellationTokenSource queue)
        {
            Queue = queue;
            Token = queue.Token;
            Tasker = processor.MaaTasker;
        }

        internal bool Owns(MaaProcessor processor) => ReferenceEquals(Queue, processor.CancellationTokenSource)
            && ReferenceEquals(Tasker, processor.MaaTasker);

        internal void Stop(string reason) => Interlocked.CompareExchange(ref fault, reason, null);

        internal void ClearPending(MaaProcessor processor)
        {
            if (Owns(processor) && !Token.IsCancellationRequested) processor.TaskQueue.Clear();
        }

        internal void Check(MaaProcessor processor)
        {
            Token.ThrowIfCancellationRequested();
            if (!Owns(processor)) throw new AccountGlobalFaultException("队列或设备已更换，停止旧的账号流程");
            if (Fault is { } reason) throw new AccountGlobalFaultException(reason);
        }
    }

    private static AccountExecution Execution(MaaProcessor processor, bool create = false)
    {
        var queue = processor.CancellationTokenSource;
        if (queue == null || queue.IsCancellationRequested) return null;
        if (create) return Executions.GetValue(processor, _ => new ConditionalWeakTable<CancellationTokenSource, AccountExecution>())
            .GetValue(queue, current => new AccountExecution(processor, current));
        return Executions.TryGetValue(processor, out var runs) && runs.TryGetValue(queue, out var execution) ? execution : null;
    }

    private static AccountProfile CurrentAccount(MaaProcessor processor)
    {
        var execution = Execution(processor);
        return execution != null && execution.Owns(processor) ? execution.Profile : null;
    }

    private static readonly ConcurrentDictionary<string, Lazy<SliderPuzzleMask>> SliderPuzzleMasks =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, double> SliderLayoutScales = new();

    private sealed record AccountProfile(string Id, string Email, string Password, bool SkipGuildReward,
        string Resource);
    private sealed record AccountRunProgress(string Account, int Current, int Total, int Failed);
    private sealed record SliderDrag(int StartX, int StartY, int EndX, int EndY);
    private sealed record SliderPuzzleMask(int[] InnerX, int[] InnerY, int[] OuterX, int[] OuterY,
        int SquareLeft, int SquareTop, int SquareRight, int SquareBottom);
    private sealed record SliderTarget(double Score, int X, int Y, double InnerMean, double OuterMean,
        double RingGain);

    private sealed record SliderLayout(double Scale, int HandleCenterX, int HandleCenterY,
        int TargetSearchMinX, int TargetSearchMaxX, int TargetSearchMinY, int TargetSearchMaxY,
        int DetectionMinX, string MaskFile);

    private static readonly SliderLayout BaseSliderLayout = new(
        1.0, SliderHandleCenterX, SliderHandleCenterY,
        SliderTargetSearchMinX, SliderTargetSearchMaxX, SliderTargetSearchMinY, SliderTargetSearchMaxY,
        SliderDetectionMinX, SliderPuzzleMaskFile);

    private static readonly SliderLayout ScaledSliderLayout = new(
        SliderScaledLayoutScale, SliderScaledHandleCenterX, SliderScaledHandleCenterY,
        SliderScaledTargetSearchMinX, SliderScaledTargetSearchMaxX,
        SliderScaledTargetSearchMinY, SliderScaledTargetSearchMaxY,
        SliderScaledDetectionMinX, SliderScaledPuzzleMaskFile);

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
                    CurrentAccount(processor)?.Id));
            AppDomain.CurrentDomain.SetData("TKFMaa.AccountSwitch.ActiveResource",
                (Func<MaaProcessor, string>)(processor => CurrentAccount(processor)?.Resource));
            AppDomain.CurrentDomain.SetData("TKFMaa.AccountSwitch.UpgradeDone",
                (Func<MaaProcessor, bool>)(processor => DailyDone(processor, UpgradeStep)));
            AppDomain.CurrentDomain.SetData("TKFMaa.AccountSwitch.DailySkipped",
                (Func<DragItemViewModel, bool>)(row => DailySkips.TryGetValue(row, out var skip) && skip.RunId == row.RunId));
            AppDomain.CurrentDomain.SetData("TKFMaa.AccountSwitch.SkipGuildReward",
                (Func<MaaProcessor, bool>)(processor =>
                    CurrentAccount(processor)?.SkipGuildReward == true));
            AppDomain.CurrentDomain.SetData("TKFMaa.AccountSwitch.SessionRecoveryFailed.v1",
                (Action<MaaProcessor, CancellationTokenSource>)MarkSessionRecoveryFailed);
            AppDomain.CurrentDomain.SetData("TKFMaa.AccountSwitch.HasGlobalFault",
                (Func<MaaProcessor, bool, bool, bool>)HasGlobalFault);
            AppDomain.CurrentDomain.SetData("TKFMaa.AccountSwitch.CanRecoverMemberLogin",
                (Func<MaaProcessor, bool>)CanRecoverMemberLogin);
            AppDomain.CurrentDomain.SetData("TKFMaa.AccountSwitch.IsSelected",
                (Func<MaaProcessor, bool>)IsAccountSwitchSelected);
            AppDomain.CurrentDomain.SetData(ProgressKey, (Func<MaaProcessor, (string Text, int Failed)>)ReadProgress);
            (AppDomain.CurrentDomain.GetData(ServiceKey) as IDisposable)?.Dispose();
            AppDomain.CurrentDomain.SetData(ServiceKey, new TkfmAccountSwitchUI());
        });
    }

    public bool Run<T>(T context, in RunArgs args, in RunResults results) where T : IMaaContext
    {
        var processor = MaaProcessor.Processors.ToArray().FirstOrDefault(p => context.Tasker.Equals(p.MaaTasker));
        if (processor == null || Cancelled(context, processor)) return false;
        AccountExecution execution = null;
        try
        {
            execution = Execution(processor, create: true);
            if (execution == null || !execution.Owns(processor) || execution.Fault != null) return false;
            return (string)JObject.Parse(args.ActionParam)["mode"] switch
            {
                "startup" => PrepareStartup(context, processor, execution),
                "queue" => PrepareAccountQueue(processor, execution),
                "authenticate" => Authenticate(context, processor),
                "upgrade_confirmed" => RecordDailySuccess(processor, UpgradeStep),
                "affairs_confirmed" => execution.AffairsConfirmed = true,
                "launch_game" => LaunchGame(processor),
                "drag_slider" => DragSlider(context, processor, args),
                "drag_slider_retry" => RunSliderRetry(context, processor),
                "login_error" => LoginError(processor, execution),
                "recover_member_login" => RecoverMemberLogin(context, processor),
                _ => false
            };
        }
        catch (AccountGlobalFaultException ex)
        {
            execution?.Stop(ex.Message);
            if (!Cancelled(context, processor))
                processor.AddLog("[切换账号] 全局设备故障：" + ex.Message, "OrangeRed");
            return false;
        }
        catch (Exception)
        {
            if (!Cancelled(context, processor))
                processor.AddLog("[切换账号] 当前步骤失败，请检查所选服务器、账号格式和 ADB 连接。", "OrangeRed");
            return false;
        }
    }

    internal static bool IsSelectedTask(DragItemViewModel item) => item?.InterfaceItem?.Entry == TaskEntry
        && (item.IsChecked || !item.IsCheckedWithNull.HasValue);

    private static bool IsAccountSwitchSelected(MaaProcessor processor)
    {
        var vm = processor.ViewModel;
        string resource = vm?.CurrentResource;
        if ((resource != "官服" && resource != "erolab服务器") || !vm.TaskItemViewModels.Any(IsSelectedTask)) return false;

        try { return ReadAccounts(processor).OfType<JObject>().Any(IsAccountSelected); }
        catch (Exception)
        {
            // Keep normal scheduling disabled if the checked switch task cannot read its configuration.
            return true;
        }
    }

    private static bool PrepareStartup(IMaaContext context, MaaProcessor processor, AccountExecution execution)
    {
        DragItemViewModel queuedRow = null;
        if (!processor.TaskQueue.Any(task =>
        {
            var source = task.SourceItem;
            if (!IsSelectedTask(source)) return false;
            queuedRow = source;
            return true;
        })) return true;
        AccountProfile[] profiles;
        try { profiles = ReadProfiles(processor, minimumCount: 0); }
        catch (Exception)
        {
            processor.AddLog("[切换账号] 账号配置读取失败，队列已停止。", "OrangeRed");
            execution.ClearPending(processor);
            return false;
        }
        if (profiles.Length == 0) return true;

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
            execution.ClearPending(processor);
            return false;
        }
        return PrepareAccountQueue(processor, execution, queuedRow, profiles);
    }

    private static bool IsErolabs(MaaProcessor processor) =>
        (CurrentAccount(processor)?.Resource ?? processor.ViewModel?.CurrentResource) == "erolab服务器";

    private static bool IsSupportedResource(MaaProcessor processor)
    {
        string resource = processor.ViewModel?.CurrentResource;
        return resource == "官服" || resource == "erolab服务器";
    }

    private static string GamePackage(MaaProcessor processor) =>
        IsErolabs(processor) ? ErolabsGamePackage : OfficialGamePackage;

    private static string UnityActivity(MaaProcessor processor) =>
        GamePackage(processor) + UnityActivitySuffix;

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
                throw new InvalidOperationException("无效的游戏账号配置");
            string resource = ServerValues[ServerIndex(item)];
            if (resource.Length == 0) resource = processor.ViewModel?.CurrentResource;
            if (resource is not ("官服" or "erolab服务器")) throw new InvalidOperationException("无效的账号服务器");
            profiles.Add(new AccountProfile(uid.ToString("N"), email, password, SkipsGuildReward(item), resource));
        }
        if (profiles.Count != selectedCount || profiles.Count < minimumCount)
            throw new InvalidOperationException("已勾选的账号配置不完整");
        return profiles.ToArray();
    }

    internal static bool ValidEmail(string text) => text.Length <= 128 && ValidInput(text)
        && Regex.IsMatch(text, @"^[^\s@<>]+@(?:[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\.)+[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?$");

    // Android's input utility accepts printable ASCII and transforms the literal sequence %s into a space.
    internal static bool ValidInput(string text) => text.Length > 0 && text.All(c => c >= ' ' && c <= '~')
        && !text.Contains("%s", StringComparison.Ordinal);

    // One immutable snapshot supplies both label and color, even if the account changes mid-refresh.
    private static (string Text, int Failed) ReadProgress(MaaProcessor processor)
    {
        if (!Displays.TryGetValue(processor, out var display) || display.Progress is not { } progress) return default;
        string text = $"当前账号：{progress.Account}  {progress.Current}/{progress.Total}";
        return (progress.Failed > 0 ? text + $" 失败{progress.Failed}" : text, progress.Failed);
    }

    private static bool PrepareAccountQueue(MaaProcessor processor, AccountExecution execution,
        DragItemViewModel queuedRow = null, AccountProfile[] queuedProfiles = null)
    {
        execution.Check(processor);
        Displays.Remove(processor);
        AccountProfile[] profiles;
        try { profiles = queuedProfiles ?? ReadProfiles(processor, minimumCount: 0); }
        catch (Exception)
        {
            processor.AddLog("[切换账号] 已勾选的账号配置不完整，队列已停止。", "OrangeRed");
            execution.ClearPending(processor);
            return false;
        }
        if (profiles.Length == 0)
        {
            processor.AddLog("[切换账号] " + NoSelectedAccountHint, changeColor: false);
            return true;
        }

        if (!IsSupportedResource(processor) || processor.ViewModel.CurrentController != MaaControllerTypes.Adb)
        {
            processor.AddLog("[切换账号] 仅支持通过 ADB 连接的工口服和 erolab 服务器，已停止队列。", "OrangeRed");
            execution.ClearPending(processor);
            return false;
        }

        var vm = processor.ViewModel;
        DragItemViewModel row = queuedRow
            ?? DispatcherHelper.RunOnMainThread(() => vm.TaskItemViewModels.FirstOrDefault(item =>
                item.InterfaceItem?.Entry == TaskEntry && item.RunState == TaskRunState.Running)
                ?? vm.TaskItemViewModels.FirstOrDefault(IsSelectedTask));
        if (row == null) return false;

        execution.Check(processor);
        var display = Displays.GetValue(processor, _ => new AccountDisplay());
        var daily = new List<MFATask>();
        var post = new List<MFATask>();
        while (execution.Owns(processor) && !execution.Token.IsCancellationRequested && processor.TaskQueue.TryDequeue(out var task))
        {
            string entry = task.SourceItem?.InterfaceItem?.Entry;
            if (entry == null) post.Add(task);
            else if (entry != TaskEntry && entry != StartupEntry) daily.Add(task);
        }

        execution.Check(processor);
        processor.TaskQueue.Enqueue(new MFATask
        {
            Name = row.InterfaceItem.Name,
            Type = MFATask.MFATaskType.MAAFW,
            OwnerViewModel = vm,
            SourceItem = row,
            RunId = row.RunId,
            ContinueOnError = false,
            MaaAction = () => RunAccounts(processor, profiles, daily, execution, display)
        });
        foreach (var task in post)
        {
            execution.Check(processor);
            processor.TaskQueue.Enqueue(task);
        }
        return true;
    }

    private enum AccountOutcome { Completed, Failed, StopQueue }

    private static async Task<MaaJobStatus> RunAccounts(MaaProcessor processor, AccountProfile[] profiles,
        List<MFATask> daily, AccountExecution execution, AccountDisplay display)
    {
        int failedAccounts = 0;
        for (int i = 0; i < profiles.Length; i++)
        {
            execution.Token.ThrowIfCancellationRequested();
            if (!execution.Owns(processor)) return MaaJobStatus.Failed;
            var profile = profiles[i];
            string server = profile.Resource == "官服" ? "工口服" : "erolab";
            string label = $"[切换账号] 第 {i + 1}/{profiles.Length} 个账号（{server}）";
            var progress = new AccountRunProgress(profile.Email, i + 1, profiles.Length, failedAccounts);
            display.Progress = progress;
            execution.Profile = profile;
            AccountOutcome outcome;
            try
            {
                outcome = await RunAccount(processor, daily, label, i + 1 < profiles.Length, execution);
                if (outcome != AccountOutcome.Completed) failedAccounts++;
            }
            finally
            {
                // Never remove a newer queue's profile or fault in an older continuation.
                execution.LoginConfirmed = false;
                execution.Profile = null;
                display.Progress = progress with { Failed = failedAccounts };
            }
            execution.Token.ThrowIfCancellationRequested();
            if (!execution.Owns(processor) || outcome == AccountOutcome.StopQueue) return MaaJobStatus.Failed;
        }
        if (failedAccounts == 0) processor.AddLog("[切换账号] 所有轮次已完成。", changeColor: false);
        else processor.AddLog("[切换账号] 所有轮次已处理，部分轮次失败。", "OrangeRed");
        return failedAccounts == 0 ? MaaJobStatus.Succeeded : MaaJobStatus.Failed;
    }

    private static async Task<AccountOutcome> RunAccount(MaaProcessor processor, List<MFATask> daily,
        string label, bool hasNext, AccountExecution execution)
    {
        try
        {
            execution.Check(processor);
            EnsureAdbResponsive(processor, execution.Token);
            execution.Check(processor);
            processor.AddLog(label + "，开始进入会员登录。", changeColor: false);
            var login = execution.Tasker.AppendTask("AccountSwitchAuthenticate", "{}");
            var status = await Task.Run(() => login.Wait(), execution.Token);
            execution.Check(processor);
            if (status != MaaJobStatus.Succeeded)
            {
                processor.AddLog(label + "未确认登录，跳过此账号的日常。", "OrangeRed");
                return AccountOutcome.Failed;
            }
            var prepared = AppDomain.CurrentDomain.GetData("TKFMaa.Runtime.MarkPrepared.v1")
                as Func<MaaProcessor, MaaTasker, CancellationTokenSource, bool>;
            if (prepared?.Invoke(processor, execution.Tasker, execution.Queue) != true)
                throw new AccountGlobalFaultException("无法绑定当前队列的游戏就绪状态，停止后续日常");
            processor.AddLog(label + (daily.Count > 0 ? "已进入主页，开始日常。" : "已进入主页，本轮完成。"),
                changeColor: false);
            execution.LoginConfirmed = true;
            return await RunAccountDailies(processor, daily, label, hasNext, execution);
        }
        catch (Exception ex) when (!execution.Token.IsCancellationRequested)
        {
            if (!execution.Owns(processor)) return AccountOutcome.StopQueue;
            string fault = execution.Fault ?? (ex as AccountGlobalFaultException)?.Message;
            if (fault == null)
            {
                processor.AddLog(label + "执行中断。", "OrangeRed");
                return AccountOutcome.Failed;
            }
            processor.AddLog(label + "遇到全局故障，队列停止：" + fault, "OrangeRed");
            return AccountOutcome.StopQueue;
        }
    }

    // Only the account coordinator can attest to the login. A checked row, previous account,
    // or the instance-wide task history is not evidence of the current in-game identity.
    private const string DailySetting = "TkfmAccountDailySuccessV1";
    private const string UpgradeStep = "DailyCharacterUpgradeBothConfirmed";
    private sealed record DailySkip(long RunId);
    private static readonly ConditionalWeakTable<DragItemViewModel, DailySkip> DailySkips = new();

    private static string ConfirmedKey(MaaProcessor processor)
    {
        var run = Execution(processor);
        if (run == null || !run.Owns(processor) || !run.LoginConfirmed || run.Fault != null
            || run.Profile is not { } account) return null;
        string identity = account.Id + "\n" + account.Resource + "\n" + account.Email;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    private static string CurrentTaskDay() =>
        DateTime.Now.AddHours(-5).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

    private static JObject DailyRecord(MaaProcessor processor, string day)
    {
        var stored = processor.InstanceConfiguration.GetValue(DailySetting, new JObject());
        return stored?["day"]?.Type == JTokenType.String && (string)stored["day"] == day
            ? stored : new JObject { ["day"] = day };
    }

    private static bool DailyDone(MaaProcessor processor, string step)
    {
        try
        {
            if (ConfirmedKey(processor) is not { } key || DailyRecord(processor, CurrentTaskDay())[key] is not JObject steps) return false;
            return steps[step]?.Type == JTokenType.Boolean && steps[step].Value<bool>();
        }
        catch (Exception)
        {
            processor.AddLog("[切换账号] 无法读取每日完成状态，照常执行。", "OrangeRed");
            return false;
        }
    }

    private static bool RecordDailySuccess(MaaProcessor processor, string step)
    {
        try
        {
            // If a step straddles 05:00 its game-side receipt may belong to yesterday.
            string day = CurrentTaskDay();
            if (Execution(processor)?.TaskDay != day || ConfirmedKey(processor) is not { } key) return true;
            var record = (JObject)DailyRecord(processor, day).DeepClone();
            if (record[key] is not JObject steps) record[key] = steps = new JObject();
            steps[step] = true;
            processor.InstanceConfiguration.SetValue(DailySetting, record);
        }
        catch (Exception)
        {
            processor.AddLog("[切换账号] 无法保存每日完成状态，下次未确认时将照常执行。", "OrangeRed");
        }
        // Bookkeeping failure must not fail the task or replay a confirmed potion use.
        return true;
    }

    private static async Task<AccountOutcome> RunAccountDailies(MaaProcessor processor, List<MFATask> daily,
        string label, bool hasNext, AccountExecution execution)
    {
        var outcome = AccountOutcome.Completed;
        foreach (var original in daily)
        {
            execution.Check(processor);
            execution.TaskDay = CurrentTaskDay();
            execution.AffairsConfirmed = false;
            var row = original.SourceItem;
            string entry = row?.InterfaceItem?.Entry;
            bool once = entry is "DailyFriendStaminaStart" or "DailyAffairsStart" or "DailyRecruitmentStart";
            if (once && DailyDone(processor, entry))
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    execution.Check(processor);
                    if (row.RunId != original.RunId) return;
                    DailySkips.AddOrUpdate(row, new DailySkip(row.RunId));
                    row.RunState = TaskRunState.Skipped;
                });
                processor.AddLog(label + $"：{original.Name} 在本任务日已完成，跳过。", changeColor: false);
                continue;
            }
            if (once) DailySkips.Remove(row);
            var result = await RunDailyCopy(processor, original, execution.Token);
            execution.Check(processor);
            if (result.Status == MFATask.MFATaskStatus.SUCCEEDED)
            {
                if (once && (entry != "DailyAffairsStart" || execution.AffairsConfirmed))
                    RecordDailySuccess(processor, entry);
                continue;
            }
            outcome = AccountOutcome.Failed;
            if (result.ContinueQueue) continue;
            processor.AddLog(label + (hasNext ? "的日常失败，开始处理下一账号。" : "的日常失败。"), "OrangeRed");
            break;
        }
        return outcome;
    }

    private static async Task<MFATask.RunResult> RunDailyCopy(MaaProcessor processor, MFATask original,
        CancellationToken token)
    {
        // Run mutates Count. Never reuse the preceding account's task or its skip/continue flags.
        var task = new MFATask
        {
            Name = original.Name, Type = original.Type, Count = original.Count,
            MaaAction = original.MaaAction, OwnerViewModel = original.OwnerViewModel,
            SourceItem = original.SourceItem, RunId = original.RunId, ContinueOnError = false
        };
        var wrap = AppDomain.CurrentDomain.GetData("TKFMaa.TaskPause.WrapAccountTask") as Action<MaaProcessor, MFATask>;
        wrap?.Invoke(processor, task);
        return await task.Run(token);
    }

    private static void EnsureAdbResponsive(MaaProcessor processor, CancellationToken token)
    {
        // dumpsys reaches the selected device and fails fast when the ADB transport is gone.
        _ = Foreground(processor, token);
    }

    private static bool Authenticate(IMaaContext context, MaaProcessor processor)
    {
        if (CurrentAccount(processor) is not { } profile) return false;
        if (!ResetCommonRecovery(context)) return false;
        if (IsErolabs(processor)) return AuthenticateErolabs(context, processor);
        bool restartNavigation = RestartAllowed(processor);
        if (!ReachBlankForm(context, processor, launchIfNeeded: true))
        {
            if (CannotRecover(context, processor)) return false;
            var recovered = RecoverAccountForm(context, processor, "进入会员登录页", restartNavigation);
            if (CannotRecover(context, processor)) return false;
            if (recovered != AccountRecoveryResult.BlankForm)
            {
                processor.AddLog("[切换账号] 恢复未确认登录表单，重新识别并尝试当前步骤一次。", changeColor: false);
                if (!ReachBlankForm(context, processor))
                {
                    if (!CannotRecover(context, processor)) HasGlobalFault(processor, probeDevice: true, requireGame: true);
                    return false;
                }
            }
        }

        // Form navigation and login submission are separate steps. Only reaching the
        // blank form or the unobstructed home page advances the corresponding step.
        bool restartLogin = RestartAllowed(processor);
        if (!ResetCommonRecovery(context)) return false;
        if (CompleteMemberLogin(context, processor, profile, out bool verifiedForm)) return true;
        if (CannotRecover(context, processor)) return false;
        var recoveredLogin = RecoverAccountForm(context, processor, "会员登录并进入主页", restartLogin, verifiedForm);
        if (recoveredLogin == AccountRecoveryResult.LoginFailed || CannotRecover(context, processor)) return false;
        processor.AddLog("[切换账号] 重新尝试当前账号登录一次。", changeColor: false);
        return (recoveredLogin == AccountRecoveryResult.BlankForm || ReachBlankForm(context, processor))
            && CompleteMemberLogin(context, processor, profile, out _);
    }

    private static bool RestartAllowed(MaaProcessor processor) =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.RestartAllowed") as Func<MaaProcessor, bool>)
            ?.Invoke(processor) ?? processor.InstanceConfiguration.GetValue("TkfmRestartFailedStep", true);

    private static bool CannotRecover(IMaaContext context, MaaProcessor processor) =>
        Cancelled(context, processor) || Execution(processor)?.Fault != null;

    private static bool ReachBlankForm(IMaaContext context, MaaProcessor processor, bool launchIfNeeded = false)
    {
        var token = processor.CancellationTokenSource?.Token ?? CancellationToken.None;
        string current = Foreground(processor, token);
        if (current == OfficialWebLoginActivity)
            return RunTo(context, processor, "AccountSwitchRecoverForm", "AccountSwitchBlankForm");
        if (current.StartsWith(GamePackage(processor) + "/", StringComparison.Ordinal))
            return RunTo(context, processor, "AccountSwitchNavigate", "AccountSwitchBlankForm");
        return launchIfNeeded && LaunchToBlankForm(context, processor, "AccountSwitchLaunch");
    }

    private static AccountRecoveryResult RecoverAccountForm(IMaaContext context, MaaProcessor processor, string step,
        bool restartAllowed, bool verifiedForm = false)
    {
        if (CannotRecover(context, processor)) return AccountRecoveryResult.Unconfirmed;
        if (restartAllowed)
        {
            processor.AddLog("[切换账号] " + step + "未完成，重启工口服恢复当前步骤（仅一次）。", changeColor: false);
            return LaunchToBlankForm(context, processor, "AccountSwitchRestart")
                ? AccountRecoveryResult.BlankForm : AccountRecoveryResult.Unconfirmed;
        }
        if (verifiedForm) return AccountRecoveryResult.LoginFailed;
        processor.AddLog("[切换账号] " + step + "失败，尝试恢复空白会员表单。", changeColor: false);

        var token = processor.CancellationTokenSource?.Token ?? CancellationToken.None;
        if (Foreground(processor, token) == OfficialWebLoginActivity
            && RunTo(context, processor, "AccountSwitchRecoverFilledForm", "AccountSwitchBlankForm"))
            return AccountRecoveryResult.BlankForm;
        return !CannotRecover(context, processor) && ReachBlankForm(context, processor)
            ? AccountRecoveryResult.BlankForm : AccountRecoveryResult.Unconfirmed;
    }

    private static bool LaunchToBlankForm(IMaaContext context, MaaProcessor processor, string entry) =>
        RunTo(context, processor, entry, "AccountSwitchBlankForm");

    private static bool LaunchGame(MaaProcessor processor)
    {
        var token = processor.CancellationTokenSource?.Token ?? CancellationToken.None;
        processor.AddLog("[切换账号] 正在所选设备上启动游戏。", changeColor: false);
        // Capture Activity Manager's exit code and Android diagnostics separately from the ADB transport.
        string output = Adb(processor, token,
            "am start -W -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n " + UnityActivity(processor)
            + " 2>&1\nprintf '\\nTKFM_LAUNCH_EXIT=%s\\n' \"$?\"\nexit 0\n", timeoutSeconds: 20);
        var result = Regex.Match(output, @"(?m)^TKFM_LAUNCH_EXIT=(\d+)\r?$");
        if (!result.Success) throw new AccountGlobalFaultException("ADB 未返回完整的游戏启动结果");

        string status = Regex.Match(output, @"(?mi)^Status:[ \t]*([^\r\n]+)").Groups[1].Value.Trim();
        string rejection = Regex.Match(output, @"(?mi)^(?:Error\b|Exception\b|SecurityException\b)[^\r\n]*").Value.Trim();
        if (result.Groups[1].Value != "0" || rejection.Length > 0
            || (status.Length > 0 && status != "ok" && status != "timeout"))
        {
            string reason = rejection.Length > 0 ? rejection
                : status.Length > 0 ? "Status: " + status : "退出码 " + result.Groups[1].Value;
            throw new AccountGlobalFaultException("Android 启动游戏失败：" + reason);
        }

        processor.AddLog(status == "timeout" ? "[切换账号] Android 等待启动超时，继续识别当前页面。"
            : "[切换账号] 游戏启动命令已完成，等待账号登录页面。", changeColor: false);
        return true;
    }

    private static void MarkSessionRecoveryFailed(MaaProcessor processor, CancellationTokenSource queue)
    {
        var execution = Execution(processor);
        if (execution?.Profile != null && ReferenceEquals(queue, execution.Queue) && execution.Owns(processor))
            execution.Stop("游戏要求重新连线，但未能恢复当前账号的会话");
    }

    // A probe records the first fault against the queue that issued it. It cannot
    // poison a replacement queue even when ADB returns after cancellation.
    private static bool HasGlobalFault(MaaProcessor processor, bool probeDevice, bool requireGame)
    {
        var execution = Execution(processor);
        if (execution == null) return false;
        if (!execution.Owns(processor) || execution.Fault != null) return true;
        if (!probeDevice) return false;
        try
        {
            if (requireGame)
            {
                string output = Adb(processor, execution.Token, "pidof " + GamePackage(processor) + "\nexit 0\n");
                if (string.IsNullOrWhiteSpace(output)) execution.Stop("游戏在启动和恢复后没有运行进程");
            }
            else EnsureAdbResponsive(processor, execution.Token);
        }
        catch (AccountGlobalFaultException ex) { execution.Stop(ex.Message); }
        return !execution.Owns(processor) || execution.Fault != null;
    }

    private static AccountProfile RecoveryProfile(MaaProcessor processor)
    {
        if (!IsSupportedResource(processor)
            || processor.ViewModel?.CurrentController != MaaControllerTypes.Adb) return null;
        if (CurrentAccount(processor) is { } current) return current;
        // Ordinary recovery must never submit credentials saved for the other client.
        return ReadProfiles(processor, minimumCount: 0).FirstOrDefault(p => p.Resource == processor.ViewModel.CurrentResource);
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
        if (IsErolabs(processor)) return RecoverErolabsMemberLogin(context, processor, profile);
        processor.AddLog(CurrentAccount(processor) != null
            ? "[异常恢复] 检测到工口会员登录页，重新登录本轮账号。"
            : "[异常恢复] 检测到工口会员登录页，使用账号列表首项。", changeColor: false);
        string entry = CurrentAccount(processor) != null
            ? "AccountSwitchRecoverFilledForm" : "AccountSwitchRecoverForm";
        if (!RunTo(context, processor, entry, "AccountSwitchBlankForm"))
        {
            processor.AddLog("[异常恢复] 未确认空白会员登录表单。", "OrangeRed");
            return false;
        }
        return CompleteMemberLogin(context, processor, profile, out _);
    }

    private static bool CompleteMemberLogin(IMaaContext context, MaaProcessor processor, AccountProfile profile,
        out bool verifiedForm)
    {
        verifiedForm = false;
        var token = processor.CancellationTokenSource?.Token ?? CancellationToken.None;
        if (Cancelled(context, processor) || Foreground(processor, token) != OfficialWebLoginActivity) return false;

        // Send secrets through stdin of the selected ADB shell, never through Maa overrides, logs or host arguments.
        string input = "set -e\ninput keyevent 61\nsleep 0.25\ninput text " + Quote(profile.Email)
            + "\nsleep 0.25\ninput keyevent 61\nsleep 0.25\ninput text " + Quote(profile.Password) + "\nexit\n";
        Adb(processor, token, input);
        Task.Delay(500, token).GetAwaiter().GetResult();
        for (int attempt = 1; attempt <= MaxSliderAttempts; attempt++)
        {
            if (Cancelled(context, processor)) return false;
            // The handle turns blue after a failed drag. Re-recognize both supported layouts
            // before each retry and keep the drag anchor tied to the actual control box.
            var webFaultsBefore = AccountWebFaultCount(context);
            bool dragged = attempt == 1
                ? RunTo(context, processor, "AccountSwitchWaitSlider", "AccountSwitchSlideCaptcha")
                : DragRetrySlider(context);
            if (CannotRecover(context, processor) || AccountWebFaultCount(context) > webFaultsBefore) return false;
            if (!dragged)
            {
                processor.AddLog($"[切换账号] 第 {attempt}/{MaxSliderAttempts} 次滑动未确认，交给当前登录步骤恢复。", "Orange");
                return false;
            }

            context.GetHitCount("AccountSwitchSliderRetryPrompt", out var retryBefore);
            bool solved = RunTo(context, processor, "AccountSwitchWaitSliderResult", "AccountSwitchSliderSolved");
            if (CannotRecover(context, processor) || AccountWebFaultCount(context) > webFaultsBefore) return false;
            bool retryPrompt = context.GetHitCount("AccountSwitchSliderRetryPrompt", out var retryAfter)
                && retryAfter > retryBefore;
            if (retryPrompt)
            {
                processor.AddLog($"[切换账号] 第 {attempt}/{MaxSliderAttempts} 次检测到“再試一次”，立即重新检测并重试。", "Orange");
                continue;
            }

            if (!solved)
            {
                processor.AddLog($"[切换账号] 第 {attempt}/{MaxSliderAttempts} 次未识别到对勾或“再試一次”，交给当前登录步骤恢复。", "Orange");
                return false;
            }

            processor.AddLog($"[切换账号] 第 {attempt}/{MaxSliderAttempts} 次拖动后已确认对勾，查找登入按钮。", changeColor: false);
            verifiedForm = true;
            if (CannotRecover(context, processor)) return false;
            bool ready = RunTo(context, processor, "AccountSwitchAfterLogin", "GameMainReady");
            if (!ready && !CannotRecover(context, processor))
                processor.AddLog("[切换账号] 登入后未确认主页。", "OrangeRed");
            return ready;
        }
        if (!Cancelled(context, processor))
            processor.AddLog($"[切换账号] 滑块验证尝试 {MaxSliderAttempts} 次后仍未确认对勾，停止本次登录。", "OrangeRed");
        return false;
    }

    private static bool AuthenticateErolabs(IMaaContext context, MaaProcessor processor)
    {
        if (CurrentAccount(processor) is not { } profile) return false;
        var token = processor.CancellationTokenSource?.Token ?? CancellationToken.None;
        processor.AddLog("[切换账号] erolab 服务器：进入账号登录页面。", changeColor: false);
        EnsureErolabsForeground(processor, token);
        if (!RunTo(context, processor, "AccountSwitchNavigate", "ErolabsLoginSurface"))
        {
            processor.AddLog("[切换账号] erolab 未能通过游戏内导航进入账号登录选择页。", "OrangeRed");
            return false;
        }
        return ResetCommonRecovery(context) && CompleteErolabsMemberLogin(context, processor, profile, token);
    }

    private static bool RecoverErolabsMemberLogin(IMaaContext context, MaaProcessor processor, AccountProfile profile)
    {
        var token = processor.CancellationTokenSource?.Token ?? CancellationToken.None;
        processor.AddLog("[异常恢复] 检测到 erolab 登录页，使用已保存账号重新登录。", changeColor: false);
        return CompleteErolabsMemberLogin(context, processor, profile, token);
    }

    private static bool ReportErolabsFailure(IMaaContext context, MaaProcessor processor, string stage)
    {
        if (Cancelled(context, processor)) return false;
        string message = "erolab 登录阶段失败：" + stage + "。";
        processor.AddLog("[切换账号] " + message, "OrangeRed");
        RecordRecoveryFailure(context, processor, message);
        return false;
    }

    private static void RecordRecoveryFailure(IMaaContext context, MaaProcessor processor, string reason)
    {
        var record = AppDomain.CurrentDomain.GetData("TKFMaa.Recovery.RecordFailure")
            as Action<IMaaContext, string, Action<MaaImageBuffer>>;
        if (record == null)
        {
            LoggerHelper.Warning("切换账号故障记录器未加载：" + reason);
            return;
        }
        record(context, reason, IsErolabs(processor) ? image =>
            processor.AddLog("[切换账号] erolab 故障现场：" + ErolabsPageName(RecognizeErolabsPage(context, image)) + "。", "Orange")
            : null);
    }

    private static string ErolabsPageName(ErolabsPage page) => page switch
    {
        ErolabsPage.Selector => "选择登录方式",
        ErolabsPage.Form => "账号登录表单",
        ErolabsPage.Captcha => "图像验证页",
        _ => "未识别的画面"
    };

    private static bool CompleteErolabsMemberLogin(IMaaContext context, MaaProcessor processor,
        AccountProfile profile, CancellationToken token)
    {
        var (width, height) = ErolabsScreenSize(processor, token);
        if (!PrepareErolabsLoginForm(context, processor, token, width, height))
        {
            return ReportErolabsFailure(context, processor, "表单确认");
        }
        if (!FillErolabsCredentials(context, processor, token, width, height, profile))
            return ReportErolabsFailure(context, processor, "账号输入");
        if (!EnterErolabsCaptcha(context, processor, token, width, height))
        {
            return ReportErolabsFailure(context, processor, "未确认进入图像验证页面");
        }
        if (!SolveErolabsCaptcha(context, processor, token, width, height))
        {
            return ReportErolabsFailure(context, processor, "图像验证未在限定次数内通过");
        }
        ErolabsTap(processor, token, width, height, 360, 991);
        ErolabsDelay(token, 900);
        if (!WaitForErolabsWebViewClosed(context, processor, token))
        {
            return ReportErolabsFailure(context, processor, "提交登录后仍停留在登录页，请检查账号密码与验证码");
        }
        bool ready = RunTo(context, processor, "AccountSwitchAfterLogin", "GameMainReady");
        if (!ready)
            processor.AddLog("[切换账号] erolab 登录已提交，但未确认无遮挡主页。", "OrangeRed");
        return ready;
    }

    private static bool PrepareErolabsLoginForm(IMaaContext context, MaaProcessor processor, CancellationToken token,
        int width, int height)
    {
        bool freshFormRequested = false;
        for (int i = 0; i < 90; i++)
        {
            token.ThrowIfCancellationRequested();
            var page = RecognizeErolabsPage(context);
            if (page == ErolabsPage.Form && freshFormRequested)
            {
                if (ErolabsFieldsBlank(context)) return true;
                ErolabsDelay(token, 400);
                continue;
            }
            if (page == ErolabsPage.Form)
            {
                // 进入时已有旧表单（可能是上次失败后残留），返回选择页再取一张空白表单，
                // 保证 TAB 焦点顺序从邮箱框重新开始。
                TapErolabsBack(context, processor, token, width, height);
                ErolabsDelay(token, 1200);
                freshFormRequested = false;
                continue;
            }
            if (page == ErolabsPage.Selector)
            {
                ErolabsTap(processor, token, width, height, 240, 612);
                ErolabsDelay(token, 1500);
                freshFormRequested = true;
                continue;
            }
            if (page == ErolabsPage.Captcha)
            {
                TapErolabsBack(context, processor, token, width, height);
                ErolabsDelay(token, 1200);
                freshFormRequested = false;
                continue;
            }
            ErolabsDelay(token, 300);
        }
        return false;
    }

    private static void EnsureErolabsForeground(MaaProcessor processor, CancellationToken token)
    {
        string current = Foreground(processor, token);
        if (current.StartsWith(ErolabsGamePackage + "/", StringComparison.Ordinal)) return;
        processor.AddLog("[切换账号] erolab 游戏未在前台，正在启动游戏。", changeColor: false);
        Adb(processor, token,
            "am start -W -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n "
            + UnityActivity(processor) + "\nexit 0\n", 25);
        ErolabsDelay(token, 1200);
    }

    private static bool FillErolabsCredentials(IMaaContext context, MaaProcessor processor, CancellationToken token,
        int width, int height, AccountProfile profile)
    {
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            token.ThrowIfCancellationRequested();
            // Erolabs 与工口服相同：空白 WebView 表单从第一个 TAB 焦点开始依次接收邮箱和密码。
            // 隐藏一次软键盘再 TAB，避免不同输入法把第二次 TAB 留在邮箱框。
            string script = "set -e\n"
                + "input keyevent 61\nsleep 0.3\n"
                + $"input text {Quote(profile.Email)}\nsleep 0.3\n"
                + "input keyevent 4\nsleep 0.35\n"
                + "input keyevent 61\nsleep 0.3\n"
                + $"input text {Quote(profile.Password)}\nsleep 0.3\n"
                + "input keyevent 4\nexit\n";
            Adb(processor, token, script, 20);
            ErolabsDelay(token, 700);
            if (ErolabsCredentialsFilled(context, out var page)) return true;
            if (attempt == 2) return false;
            // Let the current page decide whether a back tap is needed. The selector is already a valid entry.
            processor.AddLog($"[切换账号] erolab 输入后画面：{ErolabsPageName(page)}，未确认填写完成，重新获取空白表单一次。", "Orange");
            if (!PrepareErolabsLoginForm(context, processor, token, width, height)) return false;
        }
        return false;
    }

    private static bool ErolabsFieldsBlank(IMaaContext context)
    {
        using var image = ErolabsCapture(context);
        return image != null && RecognizeErolabsPage(context, image) == ErolabsPage.Form
            && ErolabsRecognitionHit(context, "ErolabsEmailField", image)
            && ErolabsRecognitionHit(context, "ErolabsPasswordField", image);
    }

    private static bool ErolabsCredentialsFilled(IMaaContext context, out ErolabsPage page)
    {
        using var image = ErolabsCapture(context);
        page = image == null ? ErolabsPage.Unknown : RecognizeErolabsPage(context, image);
        return image != null && page == ErolabsPage.Form
            && !ErolabsRecognitionHit(context, "ErolabsEmailField", image)
            && !ErolabsRecognitionHit(context, "ErolabsPasswordField", image);
    }

    private static void TapErolabsBack(IMaaContext context, MaaProcessor processor, CancellationToken token,
        int width, int height)
    {
        using var image = ErolabsCapture(context);
        if (image != null
            && ErolabsRecognitionCenter(context, "ErolabsBackButton", image, out double x, out double y))
        {
            ErolabsTap(processor, token, width, height, x, y);
            return;
        }
        ErolabsTap(processor, token, width, height, 360, 1065);
    }

    private static bool EnterErolabsCaptcha(IMaaContext context, MaaProcessor processor, CancellationToken token,
        int width, int height)
    {
        for (int i = 0; i < 50; i++)
        {
            token.ThrowIfCancellationRequested();
            using (var image = ErolabsCapture(context))
            {
                if (image != null)
                {
                    if (ErolabsRecognitionHit(context, "ErolabsCaptchaTitle", image)) return true;
                    if (ErolabsRecognitionCenter(context, "ErolabsAccountSwitchLink", image,
                            out double linkX, out double linkY))
                    {
                        ErolabsTap(processor, token, width, height, linkX, linkY);
                        ErolabsDelay(token, 1200);
                        for (int j = 0; j < 24; j++)
                        {
                            using var captchaImage = ErolabsCapture(context);
                            if (captchaImage != null
                                && ErolabsRecognitionHit(context, "ErolabsCaptchaTitle", captchaImage)) return true;
                            ErolabsDelay(token, 250);
                        }
                        return false;
                    }
                }
            }
            ErolabsDelay(token, 300);
        }
        return false;
    }

    private static bool SolveErolabsCaptcha(IMaaContext context, MaaProcessor processor, CancellationToken token,
        int width, int height)
    {
        string maskPath = Path.Combine(SliderResourceRoot(processor), "image", "AccountSwitch",
            SliderScaledPuzzleMaskFile);
        for (int attempt = 1; attempt <= ErolabsMaxSliderAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (ErolabsLoginButtonEnabled(context)) return true;
            if (attempt > 1)
            {
                ErolabsTap(processor, token, width, height, 527, 464);
                ErolabsDelay(token, 1500);
            }
            var controller = context.Tasker.Controller;
            if (controller == null) return false;
            if (controller.Screencap().Wait() != MaaJobStatus.Succeeded)
            {
                ErolabsDelay(token, 300);
                continue;
            }
            if (!TryGetSliderGray(controller, out byte[] gray, out int imageWidth, out int imageHeight))
            {
                ErolabsDelay(token, 300);
                continue;
            }
            if (!TryFindErolabsSliderTarget(gray, imageWidth, imageHeight, maskPath, out double targetX, out _))
            {
                ErolabsDelay(token, 300);
                continue;
            }
            double endX = ErolabsSliderHandleCenterX
                + (targetX + ErolabsSliderRightCompensationX - ErolabsSliderSourceRightX)
                / ErolabsSliderPieceTravelRatio;
            if (endX <= ErolabsSliderHandleCenterX + 4 || endX >= 540) continue;
            processor.AddLog($"[切换账号] erolab 滑块第 {attempt}/{ErolabsMaxSliderAttempts} 次："
                + $"目标右下角 x={targetX:F1}，拖动到 x={endX:F1}。", changeColor: false);
            ErolabsSwipe(processor, token, width, height, ErolabsSliderHandleCenterX, ErolabsSliderHandleCenterY,
                endX, ErolabsSliderHandleEndY);
            for (int poll = 0; poll < 24; poll++)
            {
                ErolabsDelay(token, 250);
                if (!ErolabsLoginButtonEnabled(context)) continue;
                processor.AddLog("[切换账号] erolab 图像验证已通过，登录按钮恢复可用。", changeColor: false);
                return true;
            }
        }
        return false;
    }

    private static bool ErolabsLoginButtonEnabled(IMaaContext context)
    {
        using var shot = ErolabsCaptureScreenshot(context);
        if (shot == null) return false;
        int x = (int)Math.Round(360.0 * shot.Width / 720.0);
        int y = (int)Math.Round(991.0 * shot.Height / 1280.0);
        if (x < 0 || x >= shot.Width || y < 0 || y >= shot.Height) return false;
        SKColor color = shot.GetPixel(x, y);
        return color.Red >= 170 && color.Red - color.Green >= 60;
    }

    private static bool WaitForErolabsWebViewClosed(IMaaContext context, MaaProcessor processor, CancellationToken token)
    {
        for (int i = 0; i < 60; i++)
        {
            token.ThrowIfCancellationRequested();
            var page = RecognizeErolabsPage(context);
            if (page == ErolabsPage.Unknown) return true;
            if (page == ErolabsPage.Selector) return false;
            ErolabsDelay(token, 300);
        }
        return false;
    }

    private static ErolabsPage RecognizeErolabsPage(IMaaContext context)
    {
        using var image = ErolabsCapture(context);
        return image == null ? ErolabsPage.Unknown : RecognizeErolabsPage(context, image);
    }

    private static ErolabsPage RecognizeErolabsPage(IMaaContext context, MaaImageBuffer image)
    {
        if (ErolabsRecognitionHit(context, "ErolabsCaptchaTitle", image)) return ErolabsPage.Captcha;
        if (ErolabsRecognitionHit(context, "ErolabsAccountFormTitle", image)) return ErolabsPage.Form;
        if (ErolabsRecognitionHit(context, "ErolabsSelectorAccount", image)) return ErolabsPage.Selector;
        return ErolabsPage.Unknown;
    }

    private static bool ErolabsRecognitionHit(IMaaContext context, string node, MaaImageBuffer image)
    {
        using var result = context.RunRecognition(node, image);
        return result?.Hit == true;
    }

    private static bool ErolabsRecognitionCenter(IMaaContext context, string node, MaaImageBuffer image,
        out double x720, out double y1280)
    {
        x720 = y1280 = 0;
        using var result = context.RunRecognition(node, image);
        if (result?.Hit != true || result.HitBox == null) return false;
        x720 = (result.HitBox.X + result.HitBox.Width / 2.0) * 720.0 / Math.Max(1, image.Width);
        y1280 = (result.HitBox.Y + result.HitBox.Height / 2.0) * 1280.0 / Math.Max(1, image.Height);
        return true;
    }

    private static MaaImageBuffer ErolabsCapture(IMaaContext context)
    {
        var controller = context.Tasker.Controller;
        if (controller == null || controller.Screencap().Wait() != MaaJobStatus.Succeeded) return null;
        var image = new MaaImageBuffer();
        if (controller.GetCachedImage(image) && !image.IsEmpty) return image;
        image.Dispose();
        return null;
    }

    private static SKBitmap ErolabsCaptureScreenshot(IMaaContext context)
    {
        var controller = context.Tasker.Controller;
        if (controller == null || controller.Screencap().Wait() != MaaJobStatus.Succeeded) return null;
        using var image = new MaaImageBuffer();
        if (!controller.GetCachedImage(image) || image.IsEmpty
            || !image.TryGetEncodedData(out Stream encoded)) return null;
        using (encoded) return SKBitmap.Decode(encoded);
    }

    private static bool TryFindErolabsSliderTarget(byte[] gray, int imageWidth, int imageHeight,
        string maskPath, out double targetX, out double targetY)
    {
        targetX = targetY = 0;
        if (gray == null || imageWidth <= 0 || imageHeight <= 0
            || gray.Length < imageWidth * imageHeight
            || string.IsNullOrWhiteSpace(maskPath) || !File.Exists(maskPath)) return false;
        SliderPuzzleMask puzzle;
        try
        {
            string fullPath = Path.GetFullPath(maskPath);
            puzzle = SliderPuzzleMasks.GetOrAdd(fullPath,
                path => new Lazy<SliderPuzzleMask>(() => LoadSliderPuzzleMask(path))).Value;
        }
        catch { return false; }

        double scaleX = imageWidth / (double)SliderBaselineWidth;
        double scaleY = imageHeight / (double)SliderBaselineHeight;
        double bestScore = double.NegativeInfinity;
        for (int y = ErolabsSliderSearchMinY; y <= ErolabsSliderSearchMaxY; y++)
        {
            for (int x = ErolabsSliderSearchMinX; x <= ErolabsSliderSearchMaxX; x++)
            {
                int maskLeft = x - puzzle.SquareRight;
                int maskTop = y - puzzle.SquareBottom;
                long innerSum = 0, outerSum = 0;
                int innerCount = 0, outerCount = 0;
                for (int i = 0; i < puzzle.InnerX.Length; i++)
                {
                    int nx = maskLeft + puzzle.InnerX[i];
                    int ny = maskTop + puzzle.InnerY[i];
                    if (nx < ErolabsSliderDetectionMinX || nx >= SliderBaselineWidth
                        || ny < 0 || ny >= SliderBaselineHeight) continue;
                    int gx = (int)Math.Round(nx * scaleX);
                    int gy = (int)Math.Round(ny * scaleY);
                    if (gx < 0 || gx >= imageWidth || gy < 0 || gy >= imageHeight) continue;
                    innerSum += gray[gy * imageWidth + gx];
                    innerCount++;
                }
                for (int i = 0; i < puzzle.OuterX.Length; i++)
                {
                    int nx = maskLeft + puzzle.OuterX[i];
                    int ny = maskTop + puzzle.OuterY[i];
                    if (nx < ErolabsSliderDetectionMinX || nx >= SliderBaselineWidth
                        || ny < 0 || ny >= SliderBaselineHeight) continue;
                    int gx = (int)Math.Round(nx * scaleX);
                    int gy = (int)Math.Round(ny * scaleY);
                    if (gx < 0 || gx >= imageWidth || gy < 0 || gy >= imageHeight) continue;
                    outerSum += gray[gy * imageWidth + gx];
                    outerCount++;
                }
                if (innerCount == 0 || outerCount == 0) continue;
                double innerMean = innerSum / (double)innerCount;
                double outerMean = outerSum / (double)outerCount;
                double ringGain = innerMean - outerMean;
                if (innerMean < SliderPuzzleMinimumInnerMean
                    || ringGain < SliderPuzzleMinimumRingGain
                    || ringGain <= bestScore) continue;
                bestScore = ringGain;
                targetX = x;
                targetY = y;
            }
        }
        return bestScore > double.NegativeInfinity;
    }

    private static (int Width, int Height) ErolabsScreenSize(MaaProcessor processor, CancellationToken token)
    {
        string output = Adb(processor, token, "wm size\nexit 0\n");
        Match match = Regex.Match(output, @"Override size:\s*(\d+)x(\d+)");
        if (!match.Success) match = Regex.Match(output, @"Physical size:\s*(\d+)x(\d+)");
        if (!match.Success) throw new AccountGlobalFaultException("无法读取模拟器分辨率");
        return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
    }

    private static (int X, int Y) ErolabsRawPoint(int width, int height, double x720, double y1280) =>
        ((int)Math.Round(x720 * width / 720.0), (int)Math.Round(y1280 * height / 1280.0));

    private static void ErolabsTap(MaaProcessor processor, CancellationToken token, int width, int height,
        double x720, double y1280)
    {
        var point = ErolabsRawPoint(width, height, x720, y1280);
        Adb(processor, token, $"input tap {point.X} {point.Y}\nexit 0\n");
    }

    private static void ErolabsSwipe(MaaProcessor processor, CancellationToken token, int width, int height,
        double x1, double y1, double x2, double y2)
    {
        var start = ErolabsRawPoint(width, height, x1, y1);
        var end = ErolabsRawPoint(width, height, x2, y2);
        Adb(processor, token, $"input swipe {start.X} {start.Y} {end.X} {end.Y} 900\nexit 0\n", 12);
    }

    private static void ErolabsDelay(CancellationToken token, int milliseconds) =>
        Task.Delay(milliseconds, token).GetAwaiter().GetResult();

    private static bool DragRetrySlider(IMaaContext context)
    {
        var overrides = new JObject
        {
            ["AccountSwitchSlideCaptchaRetry"] = new JObject { ["next"] = new JArray() }
        };
        return context.RunTask("AccountSwitchSlideCaptchaRetry", overrides.ToString(Formatting.None))?.Status
            == MaaJobStatus.Succeeded;
    }

    private static bool DragSlider(IMaaContext context, MaaProcessor processor, in RunArgs args)
    {
        return DragSliderFromBox(context, processor, args.RecognitionBox, null);
    }

    private static bool RunSliderRetry(IMaaContext context, MaaProcessor processor)
    {
        using var image = context.GetImage();
        if (image != null)
        {
            if (context.TemplateMatch("AccountSwitch/SliderHandleRetryScaled720.png", image,
                    out var scaledHandle, SliderHandleRetryThreshold,
                    x: 155, y: 745, w: 155, h: 180, order: "Score")
                && scaledHandle?.HitBox != null)
            {
                return DragSliderFromBox(context, processor, scaledHandle.HitBox, SliderScaledLayoutScale);
            }
            if (context.TemplateMatch("AccountSwitch/SliderHandleRetry720.png", image,
                    out var standardHandle, SliderHandleRetryThreshold,
                    x: 200, y: 720, w: 180, h: 120, order: "Score")
                && standardHandle?.HitBox != null)
            {
                return DragSliderFromBox(context, processor, standardHandle.HitBox, 1.0);
            }
        }

        double fallbackScale = SliderLayoutScales.GetValueOrDefault(processor.InstanceId, 1.0);
        processor.AddLog($"[切换账号] 重试手柄未识别，沿用登录布局比例 {fallbackScale:F2} 的固定起点。", "Orange");
        return DragSliderFromBox(context, processor, null, fallbackScale);
    }

    private static bool DragSliderFromBox(IMaaContext context, MaaProcessor processor,
        IMaaRectBuffer recognitionBox, double? layoutScaleOverride)
    {
        if (context.Tasker.Controller == null) return false;
        if (!TryGetSliderGray(context.Tasker.Controller, out var gray, out var imageWidth, out var imageHeight))
            return false;

        double imageScaleX = imageWidth / (double)SliderBaselineWidth;
        double imageScaleY = imageHeight / (double)SliderBaselineHeight;
        double layoutScale = layoutScaleOverride
            ?? SliderLayoutScales.GetValueOrDefault(processor.InstanceId, 1.0);
        int startX;
        int startY;
        if (recognitionBox != null
            && recognitionBox.TryGetValues(out int x, out int y, out int width, out int height))
        {
            startX = x + width / 2;
            startY = y + height / 2;
            if (layoutScaleOverride == null)
            {
                int normalizedWidth = (int)Math.Round(width / imageScaleX);
                layoutScale = normalizedWidth >= SliderScaledHandleMinWidth
                    ? SliderScaledLayoutScale : 1.0;
            }
        }
        else
        {
            var fallbackLayout = SliderLayoutFor(layoutScale);
            startX = (int)Math.Round(fallbackLayout.HandleCenterX * imageScaleX);
            startY = (int)Math.Round(fallbackLayout.HandleCenterY * imageScaleY);
        }

        SliderLayoutScales[processor.InstanceId] = layoutScale;
        var layout = SliderLayoutFor(layoutScale);
        string maskPath;
        try
        {
            maskPath = Path.Combine(SliderResourceRoot(processor), "image", "AccountSwitch", layout.MaskFile);
        }
        catch
        {
            maskPath = null;
        }
        if (!TryFindSliderTarget(gray, imageWidth, imageHeight, maskPath, layout, out var target))
        {
            int fallbackOffset = (int)Math.Round(
                (SliderFallbackEndX - SliderHandleCenterX) * layout.Scale * imageScaleX);
            int fallbackEndX = startX + fallbackOffset;
            if (fallbackEndX <= startX)
            {
                processor.AddLog("[切换账号] 未找到拼图边界环匹配目标，且缩放兜底终点不位于手柄右侧。", "Orange");
                return false;
            }
            processor.AddLog(
                $"[切换账号] 未找到拼图边界环匹配目标，按布局比例 {layout.Scale:F2} 兜底拖动到 " +
                $"({fallbackEndX},{startY})。", "Orange");
            return DragWithEasing(context, processor, new SliderDrag(startX, startY, fallbackEndX, startY));
        }

        int sourceCornerX = startX + (int)Math.Round(
            SliderPuzzleSquareHalfWidth * layout.Scale * imageScaleX);
        int sourceCornerY = startY - (int)Math.Round(
            (SliderHandleCenterY - SliderSourceCornerY) * layout.Scale * imageScaleY);
        int correctionX = (int)Math.Round(
            SliderHorizontalCorrectionX * layout.Scale * imageScaleX);
        int deltaX = target.X - sourceCornerX + correctionX;
        int deltaY = target.Y - sourceCornerY;
        int endX = startX + deltaX;
        int endY = startY + deltaY;
        if (endX <= startX)
        {
            processor.AddLog(
                $"[切换账号] 拼图目标位于起点左侧（手柄 {startX},{startY}，目标 {target.X},{target.Y}），本次不拖动。",
                "Orange");
            return false;
        }

        var drag = new SliderDrag(startX, startY, endX, endY);
        processor.AddLog(
            $"[切换账号] 布局比例 {layout.Scale:F2}，拼图目标 ({target.X},{target.Y})，" +
            $"手柄 ({startX},{startY}) -> ({endX},{endY})，拖动 ({deltaX},{deltaY})，" +
            $"图像 {imageWidth}x{imageHeight}，边界环得分 {target.Score:F1}，" +
            $"环内/环外 {target.InnerMean:F1}/{target.OuterMean:F1}。", changeColor: false);
        return DragWithEasing(context, processor, drag);
    }

    private static SliderLayout SliderLayoutFor(double scale) =>
        scale >= 1.25 ? ScaledSliderLayout : BaseSliderLayout;

    private static bool TryGetSliderGray(IMaaController controller, out byte[] gray, out int width, out int height)
    {
        gray = null;
        width = 0;
        height = 0;
        using var image = new MaaImageBuffer();
        if (!controller.GetCachedImage(image) || image.IsEmpty || !image.TryGetEncodedData(out Stream encoded))
            return false;
        using var stream = encoded;
        using var bitmap = SKBitmap.Decode(stream);
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0) return false;
        width = bitmap.Width;
        height = bitmap.Height;
        gray = new byte[width * height];
        int firstX = (int)Math.Round(
            Math.Min(SliderDetectionMinX, SliderScaledDetectionMinX) * width / (double)SliderBaselineWidth);
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            for (int x = firstX; x < width; x++)
            {
                SKColor color = bitmap.GetPixel(x, y);
                gray[row + x] = (byte)((color.Red + color.Green + color.Blue) / 3);
            }
        }
        return true;
    }

    private static string SliderResourceRoot(MaaProcessor processor)
    {
        var resource = processor.ViewModel?.CurrentResources.FirstOrDefault(
            item => item.Name == processor.ViewModel.CurrentResource);
        var paths = resource?.ResolvedPath ?? resource?.Path;
        var path = paths?.LastOrDefault(candidate =>
            File.Exists(Path.Combine(candidate, "custom", "TkfmAccountSwitch.cs")));
        if (path == null) throw new InvalidOperationException("找不到当前资源的切换账号目录");
        return Path.GetFullPath(path);
    }

    private static SliderPuzzleMask LoadSliderPuzzleMask(string path)
    {
        using var bitmap = SKBitmap.Decode(path);
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            throw new InvalidOperationException("滑块拼图轮廓模板无法解码");

        int minX = int.MaxValue;
        int minY = int.MaxValue;
        int maxX = -1;
        int maxY = -1;
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.GetPixel(x, y).Alpha < 128) continue;
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
            }
        }
        if (maxX < minX || maxY < minY)
            throw new InvalidOperationException("滑块拼图轮廓模板没有非透明区域");

        int sourceWidth = maxX - minX + 1;
        int sourceHeight = maxY - minY + 1;
        int margin = SliderPuzzleRingRadius;
        int width = sourceWidth + margin * 2;
        int height = sourceHeight + margin * 2;
        var interior = new bool[width * height];
        for (int y = 0; y < sourceHeight; y++)
        {
            for (int x = 0; x < sourceWidth; x++)
            {
                interior[(y + margin) * width + x + margin] =
                    bitmap.GetPixel(x + minX, y + minY).Alpha >= 128;
            }
        }

        int squareBottom = margin + sourceHeight - 1;
        int squareLeft = width;
        int squareRight = -1;
        for (int x = 0; x < width; x++)
        {
            if (!interior[squareBottom * width + x]) continue;
            squareLeft = Math.Min(squareLeft, x);
            squareRight = Math.Max(squareRight, x);
        }
        if (squareLeft > squareRight)
            throw new InvalidOperationException("滑块拼图轮廓模板缺少平直底边");

        int squareWidth = squareRight - squareLeft + 1;
        int squareTop = squareBottom;
        for (int y = 0; y <= squareBottom; y++)
        {
            int count = 0;
            for (int x = 0; x < width; x++) if (interior[y * width + x]) count++;
            if (count < squareWidth * 0.8) continue;
            squareTop = y;
            break;
        }

        var innerRing = new bool[width * height];
        var outerRing = new bool[width * height];
        int radiusSquared = SliderPuzzleRingRadius * SliderPuzzleRingRadius;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int index = y * width + x;
                bool isInterior = interior[index];
                for (int dy = -SliderPuzzleRingRadius; dy <= SliderPuzzleRingRadius; dy++)
                {
                    for (int dx = -SliderPuzzleRingRadius; dx <= SliderPuzzleRingRadius; dx++)
                    {
                        if (dx * dx + dy * dy > radiusSquared) continue;
                        int nx = x + dx;
                        int ny = y + dy;
                        if (nx < 0 || nx >= width || ny < 0 || ny >= height) continue;
                        bool neighborInterior = interior[ny * width + nx];
                        if (isInterior && !neighborInterior) innerRing[index] = true;
                        if (!isInterior && neighborInterior) outerRing[index] = true;
                    }
                }
            }
        }

        var innerX = new List<int>();
        var innerY = new List<int>();
        var outerX = new List<int>();
        var outerY = new List<int>();
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int index = y * width + x;
                if (innerRing[index])
                {
                    innerX.Add(x);
                    innerY.Add(y);
                }
                if (outerRing[index])
                {
                    outerX.Add(x);
                    outerY.Add(y);
                }
            }
        }

        return new SliderPuzzleMask(innerX.ToArray(), innerY.ToArray(), outerX.ToArray(), outerY.ToArray(),
            squareLeft, squareTop, squareRight, squareBottom);
    }

    private static bool TryFindSliderTarget(byte[] gray, int imageWidth, int imageHeight,
        string maskPath, SliderLayout layout, out SliderTarget target)
    {
        target = null;
        if (gray == null || imageWidth <= 0 || imageHeight <= 0
            || gray.Length < imageWidth * imageHeight
            || string.IsNullOrWhiteSpace(maskPath) || !File.Exists(maskPath)) return false;

        SliderPuzzleMask puzzle;
        try
        {
            string fullPath = Path.GetFullPath(maskPath);
            puzzle = SliderPuzzleMasks.GetOrAdd(fullPath,
                path => new Lazy<SliderPuzzleMask>(() => LoadSliderPuzzleMask(path))).Value;
        }
        catch
        {
            return false;
        }

        double imageScaleX = imageWidth / (double)SliderBaselineWidth;
        double imageScaleY = imageHeight / (double)SliderBaselineHeight;
        int searchMinX = (int)Math.Round(layout.TargetSearchMinX * imageScaleX);
        int searchMaxX = (int)Math.Round(layout.TargetSearchMaxX * imageScaleX);
        int searchMinY = (int)Math.Round(layout.TargetSearchMinY * imageScaleY);
        int searchMaxY = (int)Math.Round(layout.TargetSearchMaxY * imageScaleY);
        int detectionMinX = (int)Math.Round(layout.DetectionMinX * imageScaleX);
        double bestScore = double.NegativeInfinity;
        SliderTarget best = null;
        for (int y = searchMinY; y <= searchMaxY; y++)
        {
            for (int x = searchMinX; x <= searchMaxX; x++)
            {
                int maskLeft = x - puzzle.SquareRight;
                int maskTop = y - puzzle.SquareBottom;
                long innerSum = 0;
                long outerSum = 0;
                int innerCount = 0;
                int outerCount = 0;
                for (int i = 0; i < puzzle.InnerX.Length; i++)
                {
                    int gy = maskTop + puzzle.InnerY[i];
                    int gx = maskLeft + puzzle.InnerX[i];
                    if (gy < 0 || gy >= imageHeight || gx < detectionMinX || gx >= imageWidth) continue;
                    innerSum += gray[gy * imageWidth + gx];
                    innerCount++;
                }
                for (int i = 0; i < puzzle.OuterX.Length; i++)
                {
                    int gy = maskTop + puzzle.OuterY[i];
                    int gx = maskLeft + puzzle.OuterX[i];
                    if (gy < 0 || gy >= imageHeight || gx < detectionMinX || gx >= imageWidth) continue;
                    outerSum += gray[gy * imageWidth + gx];
                    outerCount++;
                }
                if (innerCount == 0 || outerCount == 0) continue;

                double innerMean = innerSum / (double)innerCount;
                double outerMean = outerSum / (double)outerCount;
                double ringGain = innerMean - outerMean;
                if (innerMean < SliderPuzzleMinimumInnerMean
                    || ringGain < SliderPuzzleMinimumRingGain
                    || ringGain <= bestScore)
                    continue;
                bestScore = ringGain;
                best = new SliderTarget(ringGain, x, y, innerMean, outerMean, ringGain);
            }
        }

        if (best == null || best.Score < SliderPuzzleMinimumRingGain) return false;
        target = best;
        return true;
    }

    private static bool LoginError(MaaProcessor processor, AccountExecution execution)
    {
        if (!execution.Owns(processor) || execution.Token.IsCancellationRequested) return false;
        execution.Stop("登录错误，请检查当前账号配置");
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
                int routeY = drag.StartY + (int)Math.Round((drag.EndY - drag.StartY) * eased);
                int jitterLimit = Math.Max(1, (drag.EndX - drag.StartX) / 60);
                int x = routeX + random.Next(-jitterLimit, jitterLimit + 1);
                x = Math.Max(previousX, Math.Min(drag.EndX - 1, x));
                int y = routeY + random.Next(-1, 2);
                y = Math.Max(Math.Min(drag.StartY, drag.EndY), Math.Min(Math.Max(drag.StartY, drag.EndY), y));
                if (controller.TouchMove(0, x, y, 1).Wait() != MaaJobStatus.Succeeded) return false;
                previousX = x;

                int remaining = SliderMoveDurationMs - (int)clock.ElapsedMilliseconds;
                if (remaining <= 10) break;
                Task.Delay(Math.Min(remaining, random.Next(30, 61)), token).GetAwaiter().GetResult();
            }

            int moveRemaining = SliderMoveDurationMs - (int)clock.ElapsedMilliseconds;
            if (moveRemaining > 0) Task.Delay(moveRemaining, token).GetAwaiter().GetResult();
            if (controller.TouchMove(0, drag.EndX, drag.EndY, 1).Wait() != MaaJobStatus.Succeeded)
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

    private static bool Cancelled(IMaaContext context, MaaProcessor processor)
    {
        var interrupted = AppDomain.CurrentDomain.GetData("TKFMaa.Runtime.Cancelled.v1")
            as Func<IMaaContext, MaaProcessor, bool>;
        // The native stop signals still work during resource loading or extension teardown.
        return interrupted?.Invoke(context, processor) ?? (context.IsCancellationRequested
            || processor.CancellationTokenSource?.IsCancellationRequested == true
            || processor.MaaTasker?.IsStopping == true);
    }

    private static ulong AccountWebFaultCount(IMaaContext context)
    {
        context.GetHitCount("TkfmRecoveryWebPageUnavailable", out var fallback);
        context.GetHitCount("TkfmRecoveryWebPageUnavailablePriority", out var priority);
        return fallback + priority;
    }

    private static bool ResetCommonRecovery(IMaaContext context) =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.Recovery.ResetAccountStage") as Func<IMaaContext, bool>)
            ?.Invoke(context) == true;

    private static readonly string[] NavigationHits =
    {
        "AccountSwitchFormReady", "AccountSwitchBackFromFilledForm", "AccountSwitchChooseMember",
        "AccountSwitchConfirmSignOut", "AccountSwitchConfirmTitle", "AccountSwitchOpenSignOut",
        "AccountSwitchOpenProviders", "AccountSwitchConfirmRollover", "AccountSwitchDismissProgressLock",
        "AccountSwitchReturnTitle", "AccountSwitchOtherTab", "AccountSwitchOpenSettings", "AccountSwitchOpenMenu",
        "GameSkipStartupAnimation", "GameWaitResourceCheck", "GameCloseAnnouncement", "GameCloseGift", "GameCloseEventSignIn",
        "AccountSwitchAuthenticatedTitle", "AccountSwitchSubmitVerifiedLogin", "TkfmRecoverySessionStillBlocked", "GameMainReady"
    };

    private static bool RunTo(IMaaContext context, MaaProcessor processor, string entry, string marker)
    {
        if (Cancelled(context, processor)) return false;
        var execution = Execution(processor);
        if (execution == null || !execution.Owns(processor)) return false;
        var wait = AppDomain.CurrentDomain.GetData("TKFMaa.Recovery.RunAccountWait.v1")
            as Func<IMaaContext, MaaProcessor, string, string, string[], (bool Succeeded, bool Unhandled)>;
        if (wait == null)
        {
            processor.AddLog("[切换账号] 通用故障恢复未加载，无法继续切号登录。", "OrangeRed");
            return false;
        }
        var reset = entry is "AccountSwitchWaitSlider" or "AccountSwitchWaitSliderResult"
            ? Array.Empty<string>() : NavigationHits;
        var result = wait(context, processor, entry, marker, reset);
        if (!execution.Owns(processor) || Cancelled(context, processor)) return false;
        if (result.Succeeded) return true;
        if (marker is "ErolabsLoginSurface" or "GameMainReady" || result.Unhandled)
            RecordRecoveryFailure(context, processor, entry + "：未确认目标 " + marker);
        if (marker is "GameMainReady" or "AccountSwitchBlankForm")
        {
            context.GetHitCount("AccountSwitchConfirmRollover", out var networkConfirms);
            context.GetHitCount("TkfmRecoverySessionStillBlocked", out var sessionBlocks);
            if (networkConfirms > 0 || sessionBlocks > 0) MarkSessionRecoveryFailed(processor, execution.Queue);
        }
        return false;
    }

    private static string Foreground(MaaProcessor processor, CancellationToken token) => Regex.Match(
        Adb(processor, token, "dumpsys activity activities\nexit\n"),
        @"(?m)^\s*(?:topResumedActivity|mResumedActivity)\s*[:=][^\r\n]*?\s([\w.]+/[\w.$]+)").Groups[1].Value;

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    private static string Adb(MaaProcessor processor, CancellationToken token, string command, int timeoutSeconds = 8)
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
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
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
            catch (OperationCanceledException ex)
            {
                if (!process.HasExited) process.Kill();
                throw new AccountGlobalFaultException($"ADB 命令超过 {timeoutSeconds} 秒未返回", ex);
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

    internal static int ServerIndex(JObject account) => (string)account["server"] switch
    {
        null or "" => 0,
        "官服" => 1,
        "erolab服务器" => 2,
        _ => throw new InvalidOperationException("账号服务器设置无效")
    };

    internal static bool SkipsGuildReward(JObject account) => account["skip_guild_reward"]?.Type switch
    {
        null or JTokenType.Null => false,
        JTokenType.Boolean => account["skip_guild_reward"].Value<bool>(),
        _ => throw new InvalidOperationException("账号的协会奖励设置格式无效")
    };

    internal static void WriteAccounts(MaaProcessor processor, JArray accounts)
    {
        // Persist the legacy default on the next normal save, never during a read or UI refresh.
        var saved = (JArray)accounts.DeepClone();
        foreach (var account in saved.OfType<JObject>())
            if (account["skip_guild_reward"]?.Type is null or JTokenType.Null)
                account["skip_guild_reward"] = false;
        processor.InstanceConfiguration.SetValue(ConfigKey, new JObject
        {
            ["version"] = 1,
            ["accounts"] = saved
        });
    }

}

internal static class TkfmAccountCsv
{
    // Account and password validation excludes line breaks and tabs. This also makes
    // a protective tab before spreadsheet formula prefixes unambiguous on round trip.
    private static bool FormulaPrefix(string value) => Regex.IsMatch(value, @"^ *[=+@-]");

    private static string Quote(string value) => "\"" + (FormulaPrefix(value) ? "\t" : "")
        + value.Replace("\"", "\"\"") + "\"";

    private static string[] Fields(string line, int number)
    {
        var fields = new List<string>();
        int pos = 0;
        while (true)
        {
            if (fields.Count == 5) throw new InvalidDataException($"第 {number} 行超过五列。");
            var match = Regex.Match(line.Substring(pos), @"^(?:""((?:[^""]|"""")*)""|([^,""]*))(?:,|$)");
            if (!match.Success) throw new InvalidDataException($"第 {number} 行的双引号格式有误。");
            string value = match.Groups[1].Success ? match.Groups[1].Value.Replace("\"\"", "\"") : match.Groups[2].Value;
            if (value.StartsWith("\t", StringComparison.Ordinal) && FormulaPrefix(value.Substring(1)))
                value = value.Substring(1);
            fields.Add(value);
            pos += match.Length;
            if (pos == line.Length && !match.Value.EndsWith(",", StringComparison.Ordinal)) break;
        }
        if (fields.Count < 2) throw new InvalidDataException($"第 {number} 行缺少账号或密码列。");
        return fields.ToArray();
    }

    private static bool Flag(string[] cells, int index, bool fallback, int number) =>
        (cells.Length <= index ? "" : cells[index].Trim().ToLowerInvariant()) switch
        {
            "" => fallback,
            "1" or "true" or "是" or "勾选" => true,
            "0" or "false" or "否" or "未勾选" => false,
            _ => throw new InvalidDataException($"第 {number} 行第 {index + 1} 列请填写 1 或 0。")
        };

    internal static JArray Read(string path)
    {
        var result = new JArray();
        using var reader = new StreamReader(path, new UTF8Encoding(false, true));
        int number = 0;
        bool first = true;
        while (reader.ReadLine() is string line)
        {
            number++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            var cells = Fields(line, number);
            string email = cells[0].Trim(), secret = cells[1];
            if (first && (email.ToLowerInvariant() is "账号" or "邮箱" or "account" or "email")
                && (secret.Trim().ToLowerInvariant() is "密码" or "password"))
            {
                first = false;
                continue;
            }
            first = false;
            if (!TkfmAccountSwitch.ValidEmail(email)) throw new InvalidDataException($"第 {number} 行的邮箱无效。");
            if (secret.Length > 256 || !TkfmAccountSwitch.ValidInput(secret))
                throw new InvalidDataException($"第 {number} 行的密码须为 1–256 个可输入的 ASCII 字符，且不能包含 %s。");
            string server = (cells.Length > 4 ? cells[4].Trim().ToLowerInvariant() : "") switch
            {
                "" or "跟随资源类型" => "",
                "官服" or "工口服" or "工口服务器" or "工口" => "官服",
                "e" or "e服" or "erolab" or "erolabs" or "erolab服务器" or "erolab（e 服）" => "erolab服务器",
                _ => throw new InvalidDataException($"第 {number} 行服务器请填工口服、erolab 或留空。")
            };
            result.Add(new JObject
            {
                ["server"] = server,
                ["id"] = Guid.NewGuid().ToString("N"), ["account"] = email,
                ["password"] = secret, ["selected"] = Flag(cells, 2, true, number),
                ["skip_guild_reward"] = Flag(cells, 3, false, number)
            });
        }
        if (result.Count == 0) throw new InvalidDataException("CSV 中没有账号。请至少填写账号和密码两列。");
        return result;
    }

    internal static void Write(string path, JArray accounts)
    {
        var csv = new StringBuilder("账号,密码,勾选,不要协会奖励,服务器\r\n");
        foreach (var item in accounts)
        {
            if (item is not JObject account || account["account"]?.Type != JTokenType.String
                || account["password"]?.Type != JTokenType.String)
                throw new InvalidDataException("存在无效账号，已取消导出。");
            csv.Append(Quote((string)account["account"])).Append(',').Append(Quote((string)account["password"]))
                .Append(TkfmAccountSwitch.IsAccountSelected(account) ? ",1" : ",0")
                .Append(TkfmAccountSwitch.SkipsGuildReward(account) ? ",1," : ",0,")
                .Append(TkfmAccountSwitch.ServerIndex(account) switch { 1 => "工口服", 2 => "erolab", _ => "" }).Append("\r\n");
        }
        File.WriteAllText(path, csv.ToString(), new UTF8Encoding(true));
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
    internal Button ImportCsv;
    internal Button ExportCsv;
    internal TextBlock CsvStatus;
    internal bool CsvBusy;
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
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Margin = new Thickness(0, 6, 0, 0)
        };
        var add = new Button { Content = "添加新账号", MinWidth = 0 };
        var import = new Button { Content = "导入 CSV", MinWidth = 0 };
        var export = new Button { Content = "导出 CSV", MinWidth = 0 };
        actions.Children.Add(add);
        actions.Children.Add(import);
        actions.Children.Add(export);
        var csvStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var panel = new StackPanel { Spacing = 7 };
        panel.Children.Add(new TextBlock { Text = TkfmAccountSwitch.ServerText, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock
        {
            Text = TkfmAccountSwitch.SingleAccountHint,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Gray,
            FontSize = 12
        });
        panel.Children.Add(new TextBlock
        {
            Text = TkfmAccountSwitch.NoSelectedAccountHint,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Gray,
            FontSize = 12
        });
        panel.Children.Add(warning);
        panel.Children.Add(status);
        panel.Children.Add(selectAll);
        panel.Children.Add(accountList);
        panel.Children.Add(actions);
        panel.Children.Add(new TextBlock
        {
            Text = "CSV：账号、密码、勾选、不要协会奖励、服务器。后三列可省略；开关填 1 或 0，服务器填工口服、erolab 或留空跟随资源类型。导入追加并保留重复账号。导出包含全部账号和明文密码，请妥善保管。",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brushes.Gray
        });
        panel.Children.Add(csvStatus);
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
            AddAccount = add, ImportCsv = import, ExportCsv = export, CsvStatus = csvStatus
        };
        selectAll.Click += (_, __) => SetAllAccounts(card);
        add.Click += (_, __) => OpenEditor(processor, null);
        import.Click += async (_, __) => await TransferCsv(card, false);
        export.Click += async (_, __) => await TransferCsv(card, true);
        return card;
    }

    private async Task TransferCsv(TkfmAccountSwitchCard card, bool export)
    {
        var processor = card.Processor;
        if (disposed || card.CsvBusy || EditingBlocked(processor)) return;
        card.CsvBusy = true;
        card.ImportCsv.IsEnabled = card.ExportCsv.IsEnabled = false;
        card.CsvStatus.IsVisible = false;
        void Notice(string text, bool failed = false)
        {
            card.CsvStatus.Text = text;
            card.CsvStatus.Foreground = failed ? Brushes.Red : Brushes.LimeGreen;
            card.CsvStatus.IsVisible = true;
        }
        try
        {
            var storage = Instances.TopLevel?.StorageProvider;
            if (storage == null) throw new InvalidDataException("当前无法打开文件选择器。");
            var types = new[] { new FilePickerFileType("CSV 文件") { Patterns = new[] { "*.csv" } } };
            if (export)
            {
                var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "导出所有账号及明文密码，请妥善保管", SuggestedFileName = "TKFMaaR-账号.csv",
                    DefaultExtension = "csv", FileTypeChoices = types, ShowOverwritePrompt = true
                });
                if (file == null || disposed || EditingBlocked(processor)) return;
                if (!file.Path.IsFile || !file.Path.LocalPath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("请选择本地 .csv 文件。");
                var accounts = TkfmAccountSwitch.ReadAccounts(processor);
                if (accounts.Count == 0) throw new InvalidDataException("没有可导出的账号。");
                string path = file.Path.LocalPath;
                await Task.Run(() => TkfmAccountCsv.Write(path, accounts));
                Notice($"已导出 {accounts.Count} 个账号，文件包含明文密码。");
            }
            else
            {
                var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "选择要追加的账号 CSV", FileTypeFilter = types, AllowMultiple = false
                });
                var file = files.FirstOrDefault();
                if (file == null || disposed || EditingBlocked(processor)) return;
                if (!file.Path.IsFile) throw new InvalidDataException("请选择本地 CSV 文件。");
                string path = file.Path.LocalPath;
                var imported = await Task.Run(() => TkfmAccountCsv.Read(path));
                if (disposed || EditingBlocked(processor)) return;
                var accounts = TkfmAccountSwitch.ReadAccounts(processor);
                foreach (var item in imported) accounts.Add(item);
                TkfmAccountSwitch.WriteAccounts(processor, accounts);
                InvalidateProcessorCards(processor);
                Notice($"已追加 {imported.Count} 个账号，现有 {accounts.Count} 个账号。");
            }
        }
        catch (InvalidDataException ex) { Notice(ex.Message, true); }
        catch (DecoderFallbackException) { Notice("无法读取编码，请将文件另存为 UTF-8 CSV。", true); }
        catch (Exception) { Notice(export ? "导出失败，请检查文件是否被占用及写入权限。" : "导入失败，请检查文件和当前实例配置。", true); }
        finally
        {
            card.CsvBusy = false;
            if (!disposed) Dispatcher.UIThread.Post(() => Tick(null, EventArgs.Empty));
        }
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
                        TkfmAccountSwitch.IsAccountSelected(account), TkfmAccountSwitch.SkipsGuildReward(account),
                        TkfmAccountSwitch.ServerIndex(account))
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
                ? "尚未添加账号。"
                : $"已选择 {selected}/{total} 个账号。只有勾选账号会登录并执行日常。";
            card.Status.Foreground = total > 0 && selected > 0 ? Brushes.LimeGreen : Brushes.Orange;
            card.Status.FontWeight = FontWeight.Normal;
            card.AddAccount.IsEnabled = !EditingBlocked(processor);
            card.ImportCsv.IsEnabled = !card.CsvBusy && card.AddAccount.IsEnabled;
            card.ExportCsv.IsEnabled = card.ImportCsv.IsEnabled && total > 0;
        }
        catch (Exception ex)
        {
            card.Signature = null;
            card.AccountsHost.Children.Clear();
            card.ImportCsv.IsEnabled = card.ExportCsv.IsEnabled = false;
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
                Content = "[" + TkfmAccountSwitch.ServerLabels[TkfmAccountSwitch.ServerIndex(account)] + "] "
                    + name + (TkfmAccountSwitch.SkipsGuildReward(account) ? "（不要协会奖励）" : ""),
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
        Watermark = "游戏账号邮箱（必填）",
        MaxLength = 128
    };
    private readonly TextBox password = new TextBox
    {
        Watermark = "密码（必填）",
        MaxLength = 256,
        PasswordChar = '●'
    };
    private readonly CheckBox reveal = new CheckBox { Content = "显示密码" };
    private readonly ComboBox server = new ComboBox
    {
        ItemsSource = TkfmAccountSwitch.ServerLabels, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly CheckBox skipGuildReward = new CheckBox { Content = "不要协会奖励" };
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
        Height = 530;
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
                server.SelectedIndex = TkfmAccountSwitch.ServerIndex(current);
                skipGuildReward.IsChecked = TkfmAccountSwitch.SkipsGuildReward(current);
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
        form.Children.Add(new TextBlock { Text = "服务器" });
        form.Children.Add(server);
        form.Children.Add(new TextBlock { Text = "账号" });
        form.Children.Add(account);
        form.Children.Add(new TextBlock { Text = "密码" });
        form.Children.Add(password);
        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18 };
        options.Children.Add(reveal);
        options.Children.Add(skipGuildReward);
        ToolTip.SetTip(skipGuildReward, "切换到这个账号时跳过魔核共建，其他账号不受影响。");
        form.Children.Add(options);
        form.Children.Add(status);

        var buttons = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(Button("保存", Save));
        buttons.Children.Add(Button("取消", Close));
        delete = Button("删除账号", Delete);
        delete.IsVisible = existing;
        buttons.Children.Add(delete);
        form.Children.Add(buttons);

        Content = new ScrollViewer { Content = new Border { Padding = new Thickness(20), Child = form } };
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
                throw new InvalidOperationException("账号须为有效的邮箱地址，长度不超过 128 字符");
            if (secret.Length == 0) throw new InvalidOperationException("密码不能为空");
            if (secret.Length > 256 || !TkfmAccountSwitch.ValidInput(secret))
                throw new InvalidOperationException("密码须为 1–256 个可由 ADB 输入的 ASCII 字符，且不能包含 %s");

            string resource = TkfmAccountSwitch.ServerValues[server.SelectedIndex];
            var accounts = TkfmAccountSwitch.ReadAccounts(processor);
            int index = FindAccount(accounts);
            if (index >= 0)
            {
                if (accounts[index] is not JObject current)
                    throw new InvalidOperationException("账号配置项格式无效");
                current["server"] = resource;
                current["account"] = name;
                current["password"] = secret;
                current["selected"] = TkfmAccountSwitch.IsAccountSelected(current);
                current["skip_guild_reward"] = skipGuildReward.IsChecked == true;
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
                    ["server"] = resource,
                    ["account"] = name,
                    ["password"] = secret,
                    ["selected"] = true,
                    ["skip_guild_reward"] = skipGuildReward.IsChecked == true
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
