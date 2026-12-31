using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Rectangle = Avalonia.Controls.Shapes.Rectangle;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MaaFramework.Binding;
using MaaFramework.Binding.Buffers;
using MaaFramework.Binding.Custom;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.ViewModels.Pages;
using MFAAvalonia.Views.Pages;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.Views.UserControls.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SkiaSharp;

// MFA compiles each custom source separately; keep this feature self-contained.
public sealed class TkfmCustomStage : IMaaCustomAction
{
    public string Name { get; set; } = "TkfmCustomStage";
    internal const string ConfigKey = "TkfmCustomStageProfilesV1";
    internal const string ChristmasProfileId = "tkfm-christmas-45";
    internal const string ChristmasProfileName = "圣诞45体";
    internal const string MealProfileId = "tkfm-demon-meal-35";
    internal const string MealProfileName = "魔界饭";
    internal const string MealSeedKey = "demon_meal_35_seeded";
    internal const int MealCost = 35;
    internal const string MealEntry = PresetImagesFolder + "/" + MealProfileId + "/entry.png";
    internal const int CardLeft = 70, CardTop = 653, CardWidth = 580, CardHeight = 103;
    private const string PresetImagesFolder = "CustomStage/Presets";
    private const string UserImagesFolder = "UserStages";
    private const string ChristmasPresetFolder = PresetImagesFolder + "/" + ChristmasProfileId;
    private static readonly (string Field, string OldPath, string NewPath)[] PresetImageMigrations =
    {
        ("entry", "DailyStamina/ChristmasEvent720.png", ChristmasPresetFolder + "/entry.png"),
        ("intermediate", "DailyStamina/ChristmasHouse720.png", ChristmasPresetFolder + "/intermediate.png"),
        ("stage", "DailyStamina/ChristmasTraining03_720.png", ChristmasPresetFolder + "/stage.png")
    };
    private const string LegacyChristmasList = "DailyStamina/ChristmasStageList720.png";
    internal const int DefaultStageCost = 35;
    private const string ServiceKey = "TKFMaa.CustomStage.UI";
    private static readonly string[] StageSearchNodes =
    {
        "CustomStageOpenTarget", "CustomStageRandomSearchBatch",
        "CustomStageSearchRightFirst", "CustomStageSearchDownFirst", "CustomStageSearchLeft",
        "CustomStageSearchUp", "CustomStageSearchRightAgain", "CustomStageSearchDownAgain"
    };
    private const int RandomSearchSwipeDurationMs = 700;
    private const int RandomSearchSwipeIntervalMs = 350;
    private static readonly (int BeginX, int BeginY, int EndX, int EndY)[] RandomSearchSwipes =
    {
        (545, 640, 175, 640), (545, 640, 175, 640),
        (360, 940, 360, 570), (360, 940, 360, 570), (360, 940, 360, 570),
        (360, 940, 360, 570), (360, 940, 360, 570), (360, 940, 360, 570),
        (175, 640, 545, 640), (175, 640, 545, 640),
        (360, 570, 360, 940), (360, 570, 360, 940), (360, 570, 360, 940),
        (360, 570, 360, 940), (360, 570, 360, 940), (360, 570, 360, 940),
        (545, 640, 175, 640), (545, 640, 175, 640),
        (360, 940, 360, 570), (360, 940, 360, 570), (360, 940, 360, 570),
        (360, 940, 360, 570), (360, 940, 360, 570), (360, 940, 360, 570)
    };
    private static readonly ConditionalWeakTable<IMaaTasker, RandomSearchState> RandomSearchStates =
        new ConditionalWeakTable<IMaaTasker, RandomSearchState>();

    public TkfmCustomStage()
    {
        Dispatcher.UIThread.Post(() =>
        {
            (AppDomain.CurrentDomain.GetData(ServiceKey) as IDisposable)?.Dispose();
            AppDomain.CurrentDomain.SetData(ServiceKey, new CustomStageUI());
        });
    }

    public bool Run<T>(T context, in RunArgs args, in RunResults results) where T : IMaaContext
    {
        var processor = MaaProcessor.Processors.ToArray().FirstOrDefault(p => context.Tasker.Equals(p.MaaTasker));
        if (processor == null) return false;
        try
        {
            if (Cancelled(context, processor)) return false;
            var parameters = JObject.Parse(string.IsNullOrWhiteSpace(args.ActionParam) ? "{}" : args.ActionParam);
            return (string)parameters["mode"] switch
            {
                "confirm_selection" => CustomStageUI.ConfirmSelection(context, processor),
                "random_search" => RunRandomSearchBatch(context, processor),
                "direct" => RunDirectBattle(context, processor),
                "score" => CheckActivityScore(context, processor, (string)parameters["phase"],
                    (bool?)parameters["from_intermediate"] == true),
                "score_direct" => context.OverridePipeline(DirectBattleOverrides(scoreProtected: true).ToString(Formatting.None)),
                null or "" => StartStage(context, processor),
                _ => throw new InvalidOperationException("未知自定义关卡动作，拒绝开始刷图")
            };
        }
        catch (Exception ex)
        {
            if (Cancelled(context, processor)) return false;
            processor.AddLog("[自定义关卡] " + ex.Message + "。未能完成关卡任务。", "OrangeRed");
            // Configuration errors are caught before recovery, so missing images never restart the game.
            var activeAccount = AppDomain.CurrentDomain.GetData("TKFMaa.AccountSwitch.ActiveAccount") as Func<MaaProcessor, string>;
            if (activeAccount?.Invoke(processor) == null
                && !processor.InstanceConfiguration.GetValue(ConfigurationKeys.ContinueRunningWhenError, false))
                processor.TaskQueue.Clear();
            return false;
        }
    }

    private static JObject ResolveStageProfile(IMaaContext context, MaaProcessor processor)
    {
        var config = ReadConfig(processor);
        if (!context.GetNodeData("CustomStageConfig", out var raw))
            throw new InvalidOperationException("缺少自定义关卡配置节点");
        var node = JObject.Parse(raw);
        string requestedId = ((string)node["attach"]?["profile_id"] ?? "").Trim();
        string requested = ((string)node["attach"]?["profile_name"] ?? "").Trim();
        if (context.GetNodeData("DailyStaminaExpectedCase", out var selectionRaw))
        {
            var expectedStage = JObject.Parse(selectionRaw)["attach"];
            if (!string.IsNullOrEmpty((string)expectedStage?["case_name"])
                && ((string)expectedStage["case_name"] != CustomStageUI.CaseName || requestedId.Length == 0
                    || (string)expectedStage["profile_id"] != requestedId))
                throw new InvalidOperationException("关卡配置已变化，请重新选择体力消耗关卡");
        }
        if (requestedId.Length == 0 && requested.Length == 0)
            throw new InvalidOperationException("当前消耗体力步骤没有指定自定义关卡，请重新选择");
        var profiles = (config["profiles"] as JArray ?? new JArray()).OfType<JObject>().ToArray();
        var matches = requestedId.Length > 0
            ? profiles.Where(p => (string)p["id"] == requestedId).ToArray()
            : profiles.Where(p => string.Equals((string)p["name"], requested, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException(requested.Length == 0
                ? "所选自定义关卡未配置或已删除，请在消耗体力中重新选择关卡"
                : "找不到唯一的配置“" + requested + "”，请检查配置名");
        return matches[0];
    }

    private enum StageRoute { ByCost, ByImage, LegacyList }

    private sealed class StagePlan
    {
        internal readonly string Resource, Entry, Stage, Page, Intermediate;
        internal readonly int Cost;
        internal readonly StageRoute Route;
        internal bool HasIntermediate => !string.IsNullOrWhiteSpace(Intermediate);

        internal StagePlan(MaaProcessor processor, JObject profile)
        {
            Resource = ResourceRoot(processor);
            Entry = TemplatePath(Resource, (string)profile["entry"]);
            Stage = (string)profile["stage"];
            Page = (string)profile["page"];
            Intermediate = (string)profile["intermediate"];
            Cost = (int?)profile["cost"] ?? 0;
            Route = SelectRoute();
            if (!ValidStageCost(Cost)) throw new InvalidOperationException("请填写关卡每次消耗的体力（1-999）");
            if (Route == StageRoute.ByCost && !SupportsStageCost(Cost))
                throw new InvalidOperationException(UnsupportedStageCostMessage(Cost));
        }

        private StageRoute SelectRoute()
        {
            if (string.IsNullOrWhiteSpace(Stage)) return StageRoute.ByCost;
            if (HasIntermediate || string.IsNullOrWhiteSpace(Page)) return StageRoute.ByImage;
            return StageRoute.LegacyList;
        }

        internal string Description => Route switch
        {
            StageRoute.ByCost => $"寻找 {Cost} 体力关卡，按右2、下6、左2、上6、右2、下6顺序随机截断，截断后识别",
            StageRoute.ByImage => "寻找关卡截图，按当前画面识别中间入口或目标关卡，超时交由任务异常恢复处理",
            _ => "寻找关卡截图，按右2、下6、左2、上6、右2、下6搜索，每步识别"
        };
    }

    private static bool StartStage(IMaaContext context, MaaProcessor processor)
    {
        var profile = ResolveStageProfile(context, processor);
        var plan = new StagePlan(processor, profile);
        // The original Christmas preset used a banner. Its bundled normal card is still available to old copies.
        bool christmas = string.Equals(plan.Entry, ChristmasPresetFolder + "/entry.png", StringComparison.OrdinalIgnoreCase);
        bool meal = string.Equals(plan.Entry, MealEntry, StringComparison.OrdinalIgnoreCase);
        string entry = christmas ? TemplatePath(plan.Resource, ChristmasPresetFolder + "/normal_card.png") : plan.Entry;
        bool cardOnly = meal || christmas || (bool?)profile["entry_card"] == true;
        var overrides = ActivityEntryOverrides(entry, cardOnly);
        if (plan.HasIntermediate)
        {
            overrides["CustomStageIntermediateImage"] = StageImage(plan.Resource, plan.Intermediate);
            overrides["CustomStageOpenIntermediate"] = new JObject { ["enabled"] = true };
        }
        ApplySelectionRoute(context, overrides, plan);
        if (meal)
        {
            // The counter in the score ROI is an exchange item balance, not an event score.
            overrides["CustomStageScoreConfig"] = new JObject { ["attach"] = new JObject { ["skip_score"] = true } };
            processor.AddLog("[自定义关卡] 魔界饭：不读取活动分数，不按积分限制刷取。", changeColor: false);
        }
        ApplyStaminaRules(context, overrides, plan.Cost);
        processor.AddLog($"[自定义关卡] 使用配置“{(string)profile["name"]}”，ID={(string)profile["id"]}，入口={entry}" +
            $"，中间入口={(plan.HasIntermediate ? plan.Intermediate : "无")}，关卡={(plan.Route == StageRoute.ByCost ? "随机搜索" : plan.Stage)}。" +
            plan.Description + "。", changeColor: false);
        return RunStageTask(context, processor, "CustomStageWithRecovery", overrides);
    }

    private static bool RunStageTask(IMaaContext context, MaaProcessor processor, string entry, JObject overrides)
    {
        if (Cancelled(context, processor)) return false;
        var result = context.RunTask(entry, overrides.ToString(Formatting.None));
        if (Cancelled(context, processor)) return false;
        if (result == null)
            throw new InvalidOperationException("MaaFramework 未返回子任务 " + entry + "，请查看底层日志中的运行时节点覆盖错误");
        return result.Status == MaaJobStatus.Succeeded;
    }

    private static JObject ActivityEntryOverrides(string entry, bool cardOnly)
    {
        var overrides = new JObject
        {
            // After the score check, resume the verified list or reopen the activity.
            ["DailyStaminaBattleStartAttempt"] = new JObject
            {
                ["next"] = new JArray("CustomStageScoreResumeList", "CustomStageActivityRouter")
            },
            ["DailyStaminaPresetRouteStart"] = new JObject { ["next"] = new JArray("CustomStageActivityRouter") },
            ["CustomStageOpenLimitedActivities"] = new JObject { ["enabled"] = true },
            ["__CustomStageEntryCardMatch"] = ImageRecognition(entry, new JArray(CardLeft, CardTop, CardWidth, CardHeight)),
            // Old recordings have no crop coordinates. Try the card row first, then their original image route.
            ["CustomStageAttackEntry"] = new JObject { ["enabled"] = !cardOnly },
            ["CustomStageOpenEntry"] = new JObject { ["enabled"] = !cardOnly },
            ["CustomStageProbeFirstActivityCard"] = new JObject { ["enabled"] = !cardOnly },
            ["DailyStaminaReturnMainFromStageList"] = new JObject
            {
                ["recognition"] = new JObject
                {
                    ["type"] = "And", ["param"] = new JObject
                    {
                        ["all_of"] = new JArray("CustomStageListPage", "CommonReturnMainByBackButton"), ["box_index"] = 1
                    }
                },
                ["action"] = new JObject { ["param"] = new JObject { ["target"] = true } }
            },
            // Finish this nested task naturally; StopTask would also stop the wrapper.
            ["CommonStopOnMain"] = new JObject
            {
                ["action"] = new JObject { ["type"] = "DoNothing" }, ["next"] = new JArray()
            }
        };
        if (!cardOnly)
        {
            overrides["CustomStageEntryImage"] = ImageRecognition(entry, new JArray(0, 160, 720, 1000));
            overrides["__CustomStageEntryBannerMatch"] = ImageRecognition(entry, new JArray(70, 252, 580, 397));
            overrides["__CustomStageEntrySelectedTitleMatch"] = ImageRecognition(entry, new JArray(70, 750, 580, 100));
        }
        return overrides;
    }

    private static JObject StageImage(string resource, string path) =>
        ImageRecognition(TemplatePath(resource, path), new JArray(0, 160, 720, 1000));

    private static void ApplySelectionRoute(IMaaContext context, JObject overrides, StagePlan plan)
    {
        if (plan.Route == StageRoute.ByCost)
        {
            ResetRandomSearchState(context);
            ApplyCostSearch(overrides, plan.Cost);
            return;
        }
        // Adjacent stages can share the entire caption except for the last digit.
        var roi = new JArray(0, 160, 720, 1000);
        var target = ImageRecognition(TemplatePath(plan.Resource, plan.Stage), roi, threshold: 0.97);
        target["recognition"]["param"]["order_by"] = "Score";
        overrides["CustomStageTargetImage"] = target;
        overrides["CustomStageOpenTarget"] = new JObject
        {
            ["action"] = new JObject
            {
                ["param"] = new JObject { ["custom_action_param"] = new JObject { ["recheck_roi"] = roi.DeepClone() } }
            }
        };
        if (plan.Route == StageRoute.LegacyList)
        {
            overrides["CustomStageListPage"] = ImageRecognition(TemplatePath(plan.Resource, plan.Page), new JArray(50, 60, 600, 80));
            return;
        }
        overrides["CustomStageListPage"] = new JObject { ["enabled"] = true, ["recognition"] = AllOf("CustomStageTargetImage") };
        ApplyImageRoute(overrides, plan.HasIntermediate);
    }

    private static void ApplyCostSearch(JObject overrides, int cost)
    {
        overrides["CustomStageListPage"] = new JObject
        {
            ["enabled"] = true, ["recognition"] = AllOf("__CustomStageListBack", "__CustomStageEventExchange")
        };
        var target = ImageRecognition($"CustomStage/Cost{cost}720.png", new JArray(0, 232, 720, 916), 0.94);
        target["recognition"]["param"]["order_by"] = "Random";
        overrides["CustomStageTargetImage"] = target;
        // Only cost-based searches have a red (insufficient stamina) digit variant.
        overrides["CustomStageLowAtHome"] = new JObject { ["enabled"] = true };
        overrides["CustomStageLowOnMap"] = new JObject { ["enabled"] = true };
        overrides["CustomStageOpenTarget"] = new JObject
        {
            ["recognition"] = new JObject
            {
                ["type"] = "And", ["param"] = new JObject
                {
                    ["all_of"] = new JArray("CustomStageListPage", "__CustomStageCostTarget"), ["box_index"] = 1
                }
            }
        };
        overrides["CustomStageScoreResumeList"] = new JObject
        {
            ["next"] = new JArray("[JumpBack]CommonWaitLoading", "CustomStageLowOnMap", "CustomStageRandomSearchBatch")
        };
        overrides["CustomStageScoreSelect"] = new JObject
        {
            ["next"] = new JArray(
                "[JumpBack]CommonWaitLoading",
                "CustomStageLowOnMap",
                "CustomStageOpenTarget",
                "CustomStageRandomSearchBatch"),
            ["timeout"] = 60000
        };
        overrides["CustomStageStageNotFound"] = new JObject
        {
            ["focus"] = new JObject
            {
                ["Node.Recognition.Succeeded"] = $"自定义关卡：已完成24次随机截断搜索，未找到可选中的 {cost} 体力关卡。"
            }
        };
    }

    private static void ApplyStaminaRules(IMaaContext context, JObject overrides, int cost)
    {
        PrependRoute(context, overrides, "DailyStaminaDone", "CustomStageScoreAfter");
        PrependRoute(context, overrides, "DailyStaminaBattleExitToMain", "CustomStageScoreAfter");
        foreach (string name in new[] { "DailyStaminaPresetStaminaEnough", "DailyStaminaPresetStaminaLow" })
        {
            if (!context.GetNodeData(name, out var data)) throw new InvalidOperationException("缺少体力判断节点");
            var staminaNode = JObject.Parse(data);
            staminaNode["recognition"]["param"]["custom_recognition_param"]["cost"] = cost;
            overrides[name] = staminaNode;
        }
    }

    private static void PrependRoute(IMaaContext context, JObject overrides, string node, string route)
    {
        if (!context.GetNodeData(node, out var raw) || JObject.Parse(raw)["next"] is not JArray next)
            throw new InvalidOperationException("缺少关卡路由：" + node);
        // GetNodeData can return NodeAttr objects for routes written as strings.
        // Keep the original tokens so anchor and jump-back behavior survive the override.
        bool hasRoute = next.Any(item => item is JObject attributes
            ? (string)attributes["name"] == route && (bool?)attributes["anchor"] != true
                && (bool?)attributes["jump_back"] != true
            : item.Type == JTokenType.String && (string)item == route);
        if (!hasRoute) next.AddFirst(route);
        overrides[node] = new JObject { ["next"] = next };
    }

    private static JObject AllOf(params string[] nodes) => new JObject
    {
        ["type"] = "And", ["param"] = new JObject { ["all_of"] = new JArray(nodes), ["box_index"] = 0 }
    };

    private static void ApplyImageRoute(JObject overrides, bool scoreAtIntermediate)
    {
        // Recognize the two configured destinations again after every click or interruption.
        var next = new JArray("[JumpBack]CommonWaitLoading", "[JumpBack]CommonCloseMainGift", "CustomStageScoreBefore");
        if (scoreAtIntermediate)
        {
            next.Add("CustomStageReturnToActivityTab");
            next.Add("CustomStageOpenIntermediate");
        }
        next.Add("CustomStageScoreResumeList");
        next.Add("CustomStageOpenExpedition");
        next.Add("CustomStageOpenCard");
        next.Add("CustomStageAttackEntry");
        next.Add("CustomStageOpenEntry");
        next.Add("CustomStageOpenLimitedActivities");
        next.Add("CustomStageProbeFirstActivityCard");
        ApplyActivityCardProbe(overrides);

        foreach (string router in new[] { "CustomStageActivityRouter", "CustomStageLimitedListRouter" })
            overrides[router] = new JObject
            {
                ["next"] = next.DeepClone(),
                ["on_error"] = new JArray("CustomStageImageRouteNotFound")
            };
        overrides["DailyStaminaBattleStartAttempt"]["next"] = new JArray("CustomStageActivityRouter");
        overrides["CustomStageOpenTarget"]["recognition"] = AllOf("CustomStageTargetImage");
        overrides["CustomStageScoreSelect"] = new JObject
        {
            ["next"] = new JArray("[JumpBack]CommonWaitLoading", "CustomStageOpenTarget"),
            ["on_error"] = new JArray("CustomStageImageRouteNotFound")
        };
        if (!scoreAtIntermediate) return;

        overrides["__CommonTopCastlePage"] = new JObject
        {
            ["recognition"] = new JObject
            {
                ["type"] = "Or",
                ["param"] = new JObject { ["any_of"] = new JArray("CustomStageIntermediateImage", "__CommonStaminaStageEnemies") }
            }
        };
        // In three-image routes, the configured intermediate image identifies the score screen.
        overrides["CustomStageScoreBefore"] = new JObject
        {
            ["recognition"] = AllOf("CustomStageIntermediateImage"),
            ["action"] = new JObject
            {
                ["param"] = new JObject
                {
                    ["custom_action_param"] = new JObject
                    {
                        ["mode"] = "score", ["phase"] = "before", ["from_intermediate"] = true
                    }
                }
            }
        };
        overrides["CustomStageScoreStop"] = new JObject { ["recognition"] = AllOf("CustomStageIntermediateImage") };
        overrides["CustomStageScoreAfter"] = new JObject
        {
            ["recognition"] = AllOf("CustomStageIntermediateImage"),
            ["next"] = new JArray("CustomStageScoreStop", "CommonEnsureMain")
        };
        overrides["CustomStageScoreAfterRound"] = new JObject
        {
            ["recognition"] = AllOf("CustomStageIntermediateImage"),
            ["next"] = new JArray("CustomStageScoreStop", "CustomStageScoreReopenIntermediate")
        };
        foreach (string node in new[] { "CustomStageScoreBattleReturn", "CustomStageScoreBackToList", "CustomStageScoreSweepReturn" })
        {
            var roundNext = new JArray("[JumpBack]CommonWaitLoading", "CustomStageScoreAfterRound", "CustomStageScoreBackToIntermediate");
            if (node == "CustomStageScoreBattleReturn") roundNext.Add("CustomStageScoreBackToList");
            overrides[node] = new JObject { ["next"] = roundNext };
        }
    }

    private static bool CheckActivityScore(IMaaContext context, MaaProcessor processor, string phase, bool fromIntermediate)
    {
        if (!context.GetNodeData("CustomStageScoreConfig", out var raw)) return false;
        var settings = JObject.Parse(raw)["attach"];
        bool skipScore = (bool?)settings?["skip_score"] == true;
        bool protect = !skipScore && ((bool?)settings?["enabled"] ?? true);
        int limit = (int?)settings?["limit_thousands"] ?? 150;
        if (limit < 1 || limit > 999) limit = 150;
        int? score = skipScore ? null : ReadActivityScore(context);
        if (Cancelled(context, processor)) return false;
        if (!skipScore)
        {
            string label = phase == "before" ? "刷取前" : "刷取后";
            processor.AddLog("[自定义关卡] " + label + "分数："
                + (score?.ToString("N0", CultureInfo.InvariantCulture) ?? "未识别到分数，本次不设分数上限"), changeColor: false);
        }

        // A scoreless start uses the normal battle/sweep route. A protected round must
        // replace the previous budget even when the current screen has no readable score.
        int cost = 0;
        int? maxSweeps = null;
        if (protect && (score.HasValue || phase == "round"))
        {
            if (!context.GetNodeData("DailyStaminaPresetStaminaEnough", out var staminaRaw)) return false;
            cost = (int?)JObject.Parse(staminaRaw)["recognition"]?["param"]?["custom_recognition_param"]?["cost"] ?? 0;
            if (!ValidStageCost(cost)) return false;
            maxSweeps = ScoreSweepLimit(score, limit * 1000, cost);
        }
        bool nearLimit = maxSweeps == 0;
        if (nearLimit)
            processor.AddLog("分数快满了，不再执行消耗体力任务，可在设置关闭。", "OrangeRed");

        var overrides = new JObject
        {
            ["CustomStageScoreStop"] = new JObject { ["enabled"] = nearLimit }
        };
        if (phase == "before" && fromIntermediate)
            overrides["CustomStageReturnToActivityTab"] = new JObject { ["enabled"] = false };
        if (maxSweeps is int budget && budget > 0 && (phase == "before" || phase == "round"))
        {
            overrides["DailyStaminaClickSweepMax"] = ProtectedSweepNode("max", cost, budget);
            overrides["DailyStaminaStartSweep"] = ProtectedSweepNode("submit", cost, budget);
            if (phase == "before") EnableScoreRechecks(context, overrides);
        }
        if (phase == "round" && !nearLimit && !ResetStageSearch(context)) return false;
        return context.OverridePipeline(overrides.ToString(Formatting.None));
    }

    private static bool ResetStageSearch(IMaaContext context)
    {
        // A new round renews navigation only, not stamina consumption or purchase quotas.
        foreach (string node in StageSearchNodes)
            if (context.GetHitCount(node, out var hits) && hits > 0 && !context.ClearHitCount(node)) return false;
        ResetRandomSearchState(context);
        return true;
    }

    private static int ScoreSweepLimit(int? score, int limit, int cost)
    {
        // The agent compares this bound to the selected count; it never requests this many runs.
        if (score is not int points) return int.MaxValue;
        int cutoff = limit - 3000;
        if (points >= cutoff) return 0;
        int gain = cost * 10;
        // Include the run that first reaches the stop line, without exceeding the actual cap.
        return Math.Min((cutoff - points + gain - 1) / gain, (limit - points) / gain);
    }

    private static void EnableScoreRechecks(IMaaContext context, JObject overrides)
    {
        overrides["CustomStageScoreBattleReturn"] = new JObject { ["enabled"] = true };
        overrides["DailyStaminaBattleContinueWhenEnough"] = new JObject { ["enabled"] = false };
        // Protected rounds reenter the same pipeline. Do not create a nested task for each battle.
        foreach (string node in new[] { "DailyStaminaNormalBattle", "CustomStageDirectBattle" })
            overrides[node] = new JObject
            {
                ["action"] = new JObject
                {
                    ["type"] = "Custom",
                    ["param"] = new JObject
                    {
                        ["custom_action"] = "TkfmCustomStage",
                        ["custom_action_param"] = new JObject { ["mode"] = "score_direct" }
                    }
                },
                ["next"] = new JArray("CustomStageDirectInitial")
            };
        overrides["CustomStageScoreSweepReturn"] = new JObject { ["enabled"] = true };
        PrependRoute(context, overrides, "DailyStaminaWaitBattleResult", "CustomStageScoreBattleReturn");
        overrides["DailyStaminaStageDetailAfterSweep"] = new JObject { ["next"] = new JArray("CustomStageScoreSweepReturn") };
        overrides["DailyStaminaSweepDialog"] = new JObject
        {
            ["next"] = new JArray("DailyStaminaSweepTicketFallback", "DailyStaminaSweepTicketSufficient")
        };
        overrides["DailyStaminaSweepTicketFallback"] = new JObject { ["enabled"] = true };
        // Try MAX before the initial selection. Both branches share the submission guard.
        overrides["DailyStaminaSweepTicketSufficient"] = new JObject
        {
            ["enabled"] = true,
            ["next"] = new JArray("DailyStaminaClickSweepMax", "DailyStaminaStartSweep")
        };
    }

    private static JObject ProtectedSweepNode(string mode, int cost, int maxSweeps) => new JObject
    {
        ["recognition"] = new JObject
        {
            ["type"] = "Custom",
            ["param"] = new JObject
            {
                ["custom_recognition"] = "CustomStageSweepBudget",
                ["custom_recognition_param"] = new JObject
                {
                    ["mode"] = mode, ["cost"] = cost, ["max_sweeps"] = maxSweeps
                }
            }
        },
        ["focus"] = new JObject
        {
            ["Node.Action.Starting"] = (mode, maxSweeps) switch
            {
                ("max", int.MaxValue) => "[自定义关卡] 本批不设分数上限，按可用体力选择 MAX。",
                (_, int.MaxValue) => "[自定义关卡] 已复核扫荡次数和扫荡券，提交后重新读取分数。",
                ("max", _) => $"[自定义关卡] 每次消耗 {cost} 体力，预计获得 {cost * 10} 分。当前体力可用 MAX，选择后复核。",
                _ => "[自定义关卡] 本批扫荡次数在分数保护范围内，提交后返回复查活动分数。"
            }
        },
        ["action"] = new JObject
        {
            ["param"] = new JObject
            {
                ["custom_action_param"] = new JObject { ["recheck_roi"] = new JArray(0, 0, 720, 1280) }
            }
        }
    };

    private static int? ReadActivityScore(IMaaContext context)
    {
        using var image = new MaaImageBuffer();
        if (context.Tasker.Controller?.GetCachedImage(image) != true) return null;
        using var result = context.RunRecognition("__CustomStageScoreText", image);
        if (result?.Hit != true || JObject.Parse(result.Detail)["filtered"] is not JArray matches) return null;
        var grouped = new List<int>();
        var plain = new List<int>();
        foreach (var match in matches.OfType<JObject>())
        {
            string text = Regex.Replace(((string)match["text"] ?? "").Replace('，', ','), @"\s+", "");
            if (Regex.IsMatch(text, @"^[0-9]{1,3},[0-9]{3}$"))
            {
                grouped.Add(int.Parse(text.Replace(",", ""), CultureInfo.InvariantCulture));
                continue;
            }
            // Short scores need the position of the score counter: stage costs and
            // timers can also contain standalone numbers elsewhere in the OCR band.
            if (match["box"] is JArray box && box.Count == 4 && Regex.IsMatch(text, @"^[0-9]{1,3}$"))
            {
                int right = (int)box[0] + (int)box[2];
                int centerY = (int)box[1] + (int)box[3] / 2;
                if (right >= 425 && right <= 470 && centerY >= 179 && centerY <= 221)
                    plain.Add(int.Parse(text, CultureInfo.InvariantCulture));
            }
        }
        var values = grouped.Count > 0 ? grouped : plain;
        return values.Count == 1 ? values[0] : null;
    }

    private static bool RunRandomSearchBatch(IMaaContext context, MaaProcessor processor)
    {
        var controller = context.Tasker.Controller;
        if (controller == null) return false;
        var state = GetRandomSearchState(context);
        if (state.NextIndex >= RandomSearchSwipes.Length)
        {
            processor.AddLog("[自定义关卡] 24次随机截断搜索已全部执行，当前画面仍未找到目标。", "OrangeRed");
            return false;
        }

        int start = state.NextIndex;
        int count = state.Random.Next(1, RandomSearchSwipes.Length - start + 1);
        int end = start + count;
        processor.AddLog(
            $"[自定义关卡] 本轮随机截断：执行第{start + 1}至第{end}次滑动（共{count}次），完成后立即识别目标。",
            changeColor: false);

        int width = 720;
        int height = 1280;
        using (var image = new MaaImageBuffer())
            if (controller.GetCachedImage(image) && image.Width > 0 && image.Height > 0)
            {
                width = image.Width;
                height = image.Height;
            }

        var token = processor.CancellationTokenSource?.Token ?? CancellationToken.None;
        for (int index = state.NextIndex; index < end; index++)
        {
            if (Cancelled(context, processor)) return false;
            var step = RandomSearchSwipes[index];
            int beginX = step.BeginX * width / 720;
            int beginY = step.BeginY * height / 1280;
            int endX = step.EndX * width / 720;
            int endY = step.EndY * height / 1280;
            if (controller.Swipe(beginX, beginY, endX, endY, RandomSearchSwipeDurationMs, 0, 1).Wait()
                != MaaJobStatus.Succeeded)
            {
                processor.AddLog($"[自定义关卡] 第{index + 1}次随机截断搜索滑动失败。", "OrangeRed");
                return false;
            }
            state.NextIndex = index + 1;
            try { Task.Delay(RandomSearchSwipeIntervalMs, token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { return false; }
        }

        if (controller.Screencap().Wait() != MaaJobStatus.Succeeded) return false;
        processor.AddLog($"[自定义关卡] 第{end}次滑动结束，开始识别当前画面。", changeColor: false);
        return true;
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

    private sealed class RandomSearchState
    {
        internal int NextIndex { get; set; }
        internal Random Random { get; } = new Random(Guid.NewGuid().GetHashCode());
    }

    private static RandomSearchState GetRandomSearchState(IMaaContext context) =>
        RandomSearchStates.GetValue(context.Tasker, _ => new RandomSearchState());

    private static void ResetRandomSearchState(IMaaContext context)
    {
        RandomSearchStates.Remove(context.Tasker);
        RandomSearchStates.Add(context.Tasker, new RandomSearchState());
    }

    private static bool RunDirectBattle(IMaaContext context, MaaProcessor processor)
    {
        try
        {
            var overrides = DirectBattleOverrides(scoreProtected: false);
            processor.AddLog("[自定义关卡] 已识别开始页，直接战斗；战斗后复用再次挑战和体力不足返回。", changeColor: false);
            return RunStageTask(context, processor, "CustomStageDirectInitial", overrides);
        }
        catch (Exception ex)
        {
            processor.AddLog("[自定义关卡] 直接战斗失败：" + ex.Message, "OrangeRed");
            return false;
        }
    }

    private static JObject DirectBattleOverrides(bool scoreProtected)
    {
        var overrides = new JObject
        {
            ["DailyStaminaTrainingResumeStart"] = new JObject { ["enabled"] = !scoreProtected },
            ["DailyStaminaTrainingFinishWhenLow"] = new JObject { ["enabled"] = true },
            ["DailyStaminaUsePotionPopup"] = new JObject
            {
                ["next"] = new JArray("[JumpBack]CommonWaitLoading", "DailyStaminaCloseStaminaPurchasePopupAfterRefill", "CustomStageDirectInitial")
            },
            ["DailyStaminaCloseStaminaPurchasePopupAfterRefill"] = new JObject
            {
                ["next"] = new JArray("[JumpBack]CommonWaitLoading", "CustomStageDirectInitial")
            },
            ["DailyStaminaCurrencyPurchasedState"] = new JObject
            {
                ["next"] = new JArray("[JumpBack]CommonWaitLoading", "DailyStaminaCloseStaminaPurchasePopupAfterRefill", "CustomStageDirectInitial")
            }
        };
        foreach (string name in new[] { "DailyStaminaRefillWithPotionWhenLow", "DailyStaminaRefillWithCurrencyWhenLow" })
            overrides[name] = new JObject
            {
                // Keep enabled and consumption limits from the task's explicit options.
                ["recognition"] = new JObject
                {
                    ["type"] = "And", ["param"] = new JObject
                    {
                        ["all_of"] = new JArray("DailyStaminaPresetStaminaLow", "__DailyStaminaTrainingStartButton"), ["box_index"] = 1
                    }
                },
                ["action"] = new JObject { ["param"] = new JObject { ["target"] = true } },
                ["post_wait_freezes"] = new JObject { ["time"] = 300, ["target"] = new JArray(270, 1090, 180, 85), ["timeout"] = 1000 }
            };
        if (!scoreProtected)
            overrides["DailyStaminaStageDetailInitialDecision"] = new JObject
            {
                ["next"] = new JArray("CustomStageDirectInitial")
            };
        return overrides;
    }

    internal static bool ValidStageCost(int cost) => cost is >= 1 and <= 999;

    internal static bool SupportsStageCost(int cost) => cost is 15 or 25 or 35;

    internal static string UnsupportedStageCostMessage(int cost) =>
        $"当前作者还没有提供 {cost} 体力关卡的识别支持，请更新 Maa 版本。";

    private static JObject ImageRecognition(string path, JArray roi, double threshold = 0.85) => new JObject
    {
        ["enabled"] = true,
        ["recognition"] = new JObject
        {
            ["type"] = "TemplateMatch", ["param"] = new JObject
            {
                ["template"] = new JArray(path), ["roi"] = roi, ["threshold"] = threshold
            }
        }
    };

    internal static bool Busy(MaaProcessor processor) => processor.IsClosed || processor.IsConnecting
        || processor.IsTaskRunActive || processor.ViewModel?.IsRunning == true || processor.TaskQueue.Count > 0;

    // Editing only changes saved configuration. Running tasks already own their overrides
    // and immutable image paths; device connection/reconfiguration remains unavailable.
    internal static bool EditingBlocked(MaaProcessor processor) => processor.IsClosed || processor.IsConnecting;

    private static void ApplyActivityCardProbe(JObject overrides)
    {
        overrides["__DailyStaminaActivityListReady"] = new JObject
        {
            ["recognition"] = AllOf("__CustomStageActivityCardsAvailable")
        };
        string[] slots = { "DailyStaminaRouteActivityListSelectSlot2", "DailyStaminaRouteActivityListSelectSlot3" };
        for (int index = 0; index < slots.Length; index++)
        {
            var next = new JArray("[JumpBack]CommonWaitLoading", "CustomStageAttackEntry");
            if (index + 1 < slots.Length) next.Add(slots[index + 1]);
            overrides[slots[index]] = new JObject
            {
                ["next"] = next,
                ["max_hit"] = 3,
                ["timeout"] = 6000,
                ["pre_wait_freezes"] = new JObject
                {
                    ["time"] = 300, ["target"] = new JArray(266 + 192 * index, 655, 190, 98), ["timeout"] = 1000
                },
                ["on_error"] = new JArray("CustomStageImageRouteNotFound")
            };
        }
    }

    internal static JObject ReadConfig(MaaProcessor processor)
    {
        var config = (JObject)processor.InstanceConfiguration.GetValue(ConfigKey, new JObject()).DeepClone();
        if (config.HasValues && (int?)config["version"] != 1)
            throw new InvalidOperationException("配置版本不受支持，请使用对应版本的助手");
        bool changed = false;
        if (config["profiles"] is JArray savedProfiles)
            foreach (var profile in savedProfiles.OfType<JObject>())
            {
                foreach (var image in PresetImageMigrations)
                {
                    if (((string)profile[image.Field])?.Replace('\\', '/') != image.OldPath) continue;
                    profile[image.Field] = image.NewPath;
                    changed = true;
                }
                if (((string)profile["page"])?.Replace('\\', '/') == LegacyChristmasList)
                    changed |= profile.Remove("page");
            }
        if ((bool?)config[MealSeedKey] != true)
        {
            config["version"] = 1;
            config[MealSeedKey] = true;
            var profiles = config["profiles"] as JArray ?? new JArray();
            if (config["profiles"] is not JArray) config["profiles"] = profiles;

            // Seeding a new preset must not select it for an existing task with an expired choice.
            if (!profiles.OfType<JObject>().Any(p => (string)p["id"] == MealProfileId))
            {
                var names = profiles.OfType<JObject>().Select(p => ((string)p["name"])?.Trim())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                string name = MealProfileName;
                for (int suffix = 2; names.Contains(name); suffix++) name = $"{MealProfileName} ({suffix})";
                profiles.AddFirst(new JObject
                {
                    ["id"] = MealProfileId, ["name"] = name, ["cost"] = MealCost, ["entry"] = MealEntry
                });
            }
            changed = true;
        }
        if (changed) processor.InstanceConfiguration.SetValue(ConfigKey, (JObject)config.DeepClone());
        return config;
    }

    internal static string ResourceRoot(MaaProcessor processor)
    {
        var resource = processor.ViewModel?.CurrentResources.FirstOrDefault(r => r.Name == processor.ViewModel.CurrentResource);
        var paths = resource?.ResolvedPath ?? resource?.Path;
        var path = paths?.LastOrDefault(p => File.Exists(Path.Combine(p, "custom", "TkfmCustomStage.cs")));
        if (path == null) throw new InvalidOperationException("找不到当前资源的自定义关卡目录，请先加载本资源");
        return Path.GetFullPath(path);
    }

    internal static string TemplatePath(string resource, string relative)
    {
        TemplateFile(resource, relative);
        return relative.Replace('\\', '/');
    }

    internal static string TemplateFile(string resource, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
            throw new InvalidOperationException("入口或关卡截图尚未设置，请重新截取并保存配置");
        string image = relative.Replace('\\', '/');
        bool bundled = image.StartsWith(PresetImagesFolder + "/", StringComparison.OrdinalIgnoreCase);
        string imageRoot = Path.Combine(bundled ? resource : UserResourceRoot, "image");
        string allowedFolder = Path.GetFullPath(Path.Combine(imageRoot, bundled ? PresetImagesFolder : UserImagesFolder))
            + Path.DirectorySeparatorChar;
        string path = Path.GetFullPath(Path.Combine(imageRoot, relative));
        if (!path.StartsWith(allowedFolder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("配置截图路径无效，请重新选择关卡");
        if (!File.Exists(path))
            throw new InvalidOperationException(bundled
                ? $"缺少预置关卡图片 {image}，请重新加载资源或更新完整包"
                : $"配置截图缺失：{image}，请重新截取并保存配置");
        using (var bitmap = SKBitmap.Decode(path))
            if (bitmap == null || bitmap.Width < 16 || bitmap.Height < 16 || bitmap.Width > 720 || bitmap.Height > 1280)
                throw new InvalidOperationException("配置截图损坏或大小无效，请重新截取");
        return path;
    }

    internal static string UserResourceRoot => Path.Combine(AppContext.BaseDirectory, "userdata", "resource");

    internal static byte[] Crop(byte[] png, int x, int y, int width, int height)
    {
        using (var source = SKBitmap.Decode(png))
        using (var target = new SKBitmap())
        {
            if (source == null || !source.ExtractSubset(target, new SKRectI(x, y, x + width, y + height)))
                throw new InvalidOperationException("裁剪区域无效");
            using (var image = SKImage.FromBitmap(target))
            using (var data = image.Encode(SKEncodedImageFormat.Png, 100)) return data.ToArray();
        }
    }
}

// Only the stamina select row is extended. The native task and its other options stay in place.
internal sealed class CustomStageChoice
{
    internal string Label, ProfileId, StaminaCase;
    internal bool Add;
    public override string ToString() => Label;
}

internal sealed class CustomStageSelectRow
{
    internal CustomStageUI Owner;
    internal MaaProcessor Processor;
    internal DragItemViewModel Task;
    internal ComboBox Combo;
    internal Button Manage;
    internal string Signature;
    internal bool Updating;
}

internal sealed class CustomStageUI : IDisposable
{
    private static bool TaskListBusy() =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.TaskListGuard.IsBusy") as Func<bool>)?.Invoke() == true;

    internal const string CaseName = "__TKFM_CUSTOM_STAGE__";
    private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly Dictionary<TaskQueueViewModel, Action<DragItemViewModel, bool>> subscriptions =
        new Dictionary<TaskQueueViewModel, Action<DragItemViewModel, bool>>();
    private readonly Dictionary<TaskQueueViewModel, DragItemViewModel> active = new Dictionary<TaskQueueViewModel, DragItemViewModel>();
    private Window editor;
    private bool disposed;
    internal CustomStageUI() { timer.Tick += Tick; timer.Start(); Tick(null, EventArgs.Empty); }

    internal static void Persist(MaaProcessor processor)
    {
        processor.InstanceConfiguration.SetValue(ConfigurationKeys.TaskItems,
            processor.ViewModel.TaskItemViewModels.Where(t => !t.IsResourceOptionItem).Select(t => t.InterfaceItem).ToList());
    }

    private static MaaInterface.MaaInterfaceSelectOption StageOption(DragItemViewModel task) =>
        task?.InterfaceItem?.Option?.FirstOrDefault(o => o.Name == "体力消耗关卡");

    private const string ProfileDataKey = "custom_stage_profile_id";
    private const string StaminaCaseDataKey = "stamina_case_name";
    private const string StaminaSelectionNode = "DailyStaminaExpectedCase";
    private const string RowKey = "stamina_row_id";
    private const string ProfileOptionName = "自定义关卡编号";
    private const string ProfileInputKey = "profile_id";
    private const string ProfileInputLabel = "自定义关卡编号（自动）";
    private const string UnresolvedStaminaCase = "__TKFM_STAMINA_RESELECT__";

    private static string Field(MaaInterface.MaaInterfaceSelectOption option, string key) =>
        option?.Data != null && option.Data.TryGetValue(key, out var value) ? (value ?? "").Trim() : "";

    // The frontend replaces task-level overrides when reloading interface.json. Keep the
    // confirmation outside TaskItems and never derive it from the default case index.
    private static string BackupPath(MaaProcessor processor, string rowId)
    {
        if (string.IsNullOrWhiteSpace(processor.InstanceId) || !Guid.TryParseExact(rowId, "N", out _))
            throw new InvalidOperationException("缺少关卡选择记录");
        return Path.Combine(AppContext.BaseDirectory, "userdata", "stamina",
            Convert.ToHexString(Encoding.UTF8.GetBytes(processor.InstanceId)), rowId + ".json");
    }

    private static JObject SelectionRecord(MaaProcessor processor, string caseName, string profileId)
    {
        var record = new JObject { ["version"] = 1, ["case_name"] = caseName, ["profile_id"] = profileId ?? "" };
        if (caseName == CaseName)
        {
            var profiles = TkfmCustomStage.ReadConfig(processor)["profiles"] as JArray;
            var matches = profiles?.OfType<JObject>().Where(p => (string)p["id"] == profileId).ToArray();
            if (string.IsNullOrWhiteSpace(profileId) || matches == null || matches.Length != 1)
                throw new InvalidOperationException("自定义关卡已丢失或编号重复");
            // Renames are harmless. Changed cost or image paths can redirect a battle.
            foreach (var key in new[] { "cost", "entry", "intermediate", "stage", "page" })
                record[key] = matches[0][key]?.DeepClone();
            if ((bool?)matches[0]["entry_card"] == true) record["entry_card"] = true;
        }
        else if (!string.IsNullOrEmpty(profileId) || string.IsNullOrEmpty(caseName) || caseName == UnresolvedStaminaCase)
            throw new InvalidOperationException("关卡选择缺失或冲突");
        return record;
    }

    private static void SaveSelection(MaaProcessor processor, MaaInterface.MaaInterfaceSelectOption option,
        string caseName, string profileId)
    {
        var record = SelectionRecord(processor, caseName, profileId);
        string id = Field(option, RowKey);
        if (!Guid.TryParseExact(id, "N", out _) || processor.ViewModel.TaskItemViewModels.Any(t =>
            StageOption(t) is { } other && !ReferenceEquals(option, other) && Field(other, RowKey) == id))
            id = Guid.NewGuid().ToString("N");
        string path = BackupPath(processor, id);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(record.ToString(Formatting.Indented));
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temp, path, path + ".bak");
            else File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        option.Data ??= new Dictionary<string, string>();
        option.Data[RowKey] = id;
        UiSelections.Remove(option);
    }

    private static JObject ReadSelection(MaaProcessor processor, MaaInterface.MaaInterfaceSelectOption option)
    {
        string path = BackupPath(processor, Field(option, RowKey));
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return JObject.Parse(reader.ReadToEnd());
    }

    internal static bool ConfirmSelection(IMaaContext context, MaaProcessor processor)
    {
        try
        {
            var task = (AppDomain.CurrentDomain.GetData("TKFMaa.Runtime.ActiveItem.v1")
                as Func<MaaProcessor, DragItemViewModel?>)?.Invoke(processor);
            if (task?.InterfaceItem?.Entry is not ("DailyStaminaStart" or "CustomStageStart"))
                throw new InvalidOperationException("无法确认当前运行的体力任务行");
            var option = StageOption(task);
            string name = Field(option, StaminaCaseDataKey), id = Field(option, ProfileDataKey);
            var saved = ReadSelection(processor, option);
            if (!JToken.DeepEquals(saved, SelectionRecord(processor, name, id))
                || !context.GetNodeData("DailyStaminaAppliedCase", out var applied)
                || (string)JObject.Parse(applied)["attach"]?["case_name"] != name
                || (name == CaseName && (!context.GetNodeData("CustomStageConfig", out var config)
                    || (string)JObject.Parse(config)["attach"]?["profile_id"] != id)))
                throw new InvalidOperationException("任务、关卡备份与本轮实际加载的关卡不一致");
            var expected = new JObject { ["case_name"] = name, ["profile_id"] = id };
            return context.OverridePipeline(new JObject
            {
                [StaminaSelectionNode] = new JObject { ["attach"] = expected }
            }.ToString(Formatting.None));
        }
        catch (Exception ex)
        {
            processor.AddLog("[消耗体力] " + ex.Message + "。已停止，请在“体力消耗关卡”中重新选择。", "OrangeRed");
            return false;
        }
    }

    internal static string SelectedId(DragItemViewModel task)
    {
        var option = StageOption(task);
        // The task option Data is written atomically by the selector and editor. The generated
        // child input is only a transport copy and can be recreated late by the native UI.
        if (option?.Data != null && option.Data.TryGetValue(ProfileDataKey, out var saved)
            && !string.IsNullOrWhiteSpace(saved)) return saved.Trim();
        string child = ProfileChildId(task);
        if (child.Length > 0) return child;
        if (task.InterfaceItem?.PipelineOverride == null
            || !task.InterfaceItem.PipelineOverride.TryGetValue("CustomStageConfig", out var config)) return "";
        return ((string)config["attach"]?["profile_id"] ?? "").Trim();
    }

    private static string ProfileChildId(DragItemViewModel task)
    {
        var option = StageOption(task);
        var subOption = option?.SubOptions?.FirstOrDefault(o => o.Name == ProfileOptionName);
        return subOption?.Data != null && subOption.Data.TryGetValue(ProfileInputKey, out var child)
            ? (child ?? "").Trim() : "";
    }

    private static bool SetProfileSubOption(MaaInterface.MaaInterfaceSelectOption option, string profileId)
    {
        option.SubOptions ??= new List<MaaInterface.MaaInterfaceSelectOption>();
        var subOption = option.SubOptions.FirstOrDefault(o => o.Name == ProfileOptionName);
        string normalized = (profileId ?? "").Trim();
        if (normalized.Length == 0)
        {
            if (subOption == null) return false;
            option.SubOptions.Remove(subOption);
            return true;
        }

        bool changed = subOption == null || subOption.Index != 0;
        if (subOption == null)
        {
            subOption = new MaaInterface.MaaInterfaceSelectOption { Name = ProfileOptionName, Index = 0 };
            option.SubOptions.Add(subOption);
        }
        if (subOption.Data == null)
        {
            subOption.Data = new Dictionary<string, string>();
            changed = true;
        }
        if (!subOption.Data.TryGetValue(ProfileInputKey, out var current) || current != normalized)
        {
            subOption.Data[ProfileInputKey] = normalized;
            changed = true;
        }
        return changed;
    }

    private static bool RemoveTaskProfileOverride(DragItemViewModel task) =>
        task.InterfaceItem?.PipelineOverride?.Remove("CustomStageConfig") == true;

    private static void Select(MaaProcessor processor, DragItemViewModel task, CustomStageChoice choice)
    {
        var option = StageOption(task);
        if (option == null || TkfmCustomStage.EditingBlocked(processor)) return;
        if (MaaProcessor.Interface?.Option == null
            || !MaaProcessor.Interface.Option.TryGetValue("体力消耗关卡", out var definition)) return;
        int index = definition.Cases?.FindIndex(c => c.Name == choice.StaminaCase) ?? -1;
        if (index < 0) return;
        try { SaveSelection(processor, option, choice.StaminaCase, choice.ProfileId); }
        catch (Exception ex)
        {
            SetStaminaChoice(option, UnresolvedStaminaCase, -1);
            Persist(processor);
            processor.AddLog("[消耗体力] 关卡选择无法保存，已禁止执行，请重新选择。" + ex.Message, "OrangeRed");
            return;
        }
        SetStaminaChoice(option, choice.StaminaCase, index);
        if (string.IsNullOrEmpty(choice.ProfileId)) option.Data.Remove(ProfileDataKey);
        else option.Data[ProfileDataKey] = choice.ProfileId;
        SetProfileSubOption(option, choice.ProfileId);
        RemoveTaskProfileOverride(task);
        Persist(processor);
        processor.AddLog($"[自定义关卡] 已选择“{choice.Label}”，ID={choice.ProfileId}。", changeColor: false);
    }

    private static void Migrate(MaaProcessor processor, int customIndex)
    {
        bool changed = false;
        foreach (var task in processor.ViewModel.TaskItemViewModels.Where(t => t.InterfaceItem?.Entry == "CustomStageStart"))
        {
            var config = TkfmCustomStage.ReadConfig(processor);
            var old = task.InterfaceItem.Option?.FirstOrDefault(o => o.Name == "自定义关卡配置名");
            string oldName = old?.Data != null && old.Data.TryGetValue("配置名", out var text) ? (text ?? "").Trim() : "";
            var profiles = (config["profiles"] as JArray ?? new JArray()).OfType<JObject>();
            var profile = oldName.Length == 0 ? null
                : profiles.FirstOrDefault(p => string.Equals((string)p["name"], oldName, StringComparison.OrdinalIgnoreCase));
            string profileId = (string)profile?["id"] ?? "__MISSING_PROFILE__";
            task.InterfaceItem.Entry = "DailyStaminaStart";
            task.InterfaceItem.Name = "消耗体力";
            task.Name = "消耗体力";
            task.InterfaceItem.Option ??= new List<MaaInterface.MaaInterfaceSelectOption>();
            task.InterfaceItem.Option.RemoveAll(o => o.Name == "自定义关卡配置名");
            var staminaOption = new MaaInterface.MaaInterfaceSelectOption
            {
                Name = "体力消耗关卡", Index = customIndex,
                Data = new Dictionary<string, string> { [ProfileDataKey] = profileId }
            };
            SetProfileSubOption(staminaOption, profileId);
            task.InterfaceItem.Option.Insert(0, staminaOption);
            RemoveTaskProfileOverride(task);
            changed = true;
        }
        if (changed) Persist(processor);
    }

    private static bool SetStaminaChoice(MaaInterface.MaaInterfaceSelectOption option, string name, int index)
    {
        option.Data ??= new Dictionary<string, string>();
        bool changed = option.Index != index || Field(option, StaminaCaseDataKey) != name;
        option.Index = index;
        option.Data[StaminaCaseDataKey] = name;
        return changed;
    }

    // The UI timer runs every 400 ms. Cache only the UI copy. Every actual run reads the file again.
    private static readonly ConditionalWeakTable<MaaInterface.MaaInterfaceSelectOption, JObject> UiSelections = new();

    private static void NormalizeStaminaChoices(MaaProcessor processor, MaaInterface.MaaInterfaceOption definition)
    {
        bool changed = false;
        foreach (var task in processor.ViewModel.TaskItemViewModels.Where(t => t.InterfaceItem?.Entry == "DailyStaminaStart"))
        {
            var option = StageOption(task);
            if (option == null)
            {
                task.InterfaceItem.Option ??= new List<MaaInterface.MaaInterfaceSelectOption>();
                option = new MaaInterface.MaaInterfaceSelectOption { Name = "体力消耗关卡" };
                task.InterfaceItem.Option.Insert(0, option);
                changed = true;
            }
            changed |= task.InterfaceItem.PipelineOverride?.Remove(StaminaSelectionNode) == true;
            string name = Field(option, StaminaCaseDataKey);
            if (name == UnresolvedStaminaCase) continue;
            string id = SelectedId(task);
            try
            {
                if (Field(option, RowKey).Length == 0)
                {
                    // A newly added task gets a distinct preset case. Never reinterpret old index 0 or 1.
                    if (name.Length == 0 && id.Length == 0 && option.Data is not { Count: > 0 }
                        && definition.DefaultCase == TkfmCustomStage.MealProfileName
                        && option.Index is int initial && initial >= 0
                        && definition.Cases.ElementAtOrDefault(initial)?.Name == definition.DefaultCase)
                    {
                        name = TkfmCustomStage.MealProfileName;
                    }
                    if (name == TkfmCustomStage.MealProfileName && (id.Length == 0 || id == TkfmCustomStage.MealProfileId))
                    {
                        var preset = SelectionRecord(processor, CaseName, TkfmCustomStage.MealProfileId);
                        if ((int?)preset["cost"] != TkfmCustomStage.MealCost || (string)preset["entry"] != TkfmCustomStage.MealEntry
                            || !string.IsNullOrWhiteSpace((string)preset["intermediate"])
                            || !string.IsNullOrWhiteSpace((string)preset["stage"]))
                            throw new InvalidOperationException("预置魔界饭已更改，无法确认是随机 35 体关卡");
                        name = CaseName;
                        id = TkfmCustomStage.MealProfileId;
                    }
                    // Old versions stamped the default daily case even when the real choice was lost.
                    // Only a named legacy preset or an explicit custom profile can migrate safely.
                    if (name == TkfmCustomStage.ChristmasProfileName && (id.Length == 0 || id == TkfmCustomStage.ChristmasProfileId))
                    {
                        name = CaseName;
                        id = TkfmCustomStage.ChristmasProfileId;
                    }
                    if (name.Length == 0 && id.Length > 0) name = CaseName;
                    if (name != CaseName || id.Length == 0 || (ProfileChildId(task).Length > 0 && ProfileChildId(task) != id))
                        throw new InvalidOperationException("原关卡选择无法确认");
                    SaveSelection(processor, option, name, id);
                    changed = true;
                }
                var saved = UiSelections.GetValue(option, key => ReadSelection(processor, key));
                if (name.Length == 0) name = (string)saved["case_name"];
                if (id.Length == 0) id = (string)saved["profile_id"] ?? "";
                int index = definition.Cases.FindIndex(c => c.Name == name);
                if (index < 0 || !JToken.DeepEquals(saved, SelectionRecord(processor, name, id)))
                    throw new InvalidOperationException("关卡配置与独立备份不一致");
                changed |= SetStaminaChoice(option, name, index);
                if (id.Length > 0 && Field(option, ProfileDataKey) != id)
                {
                    option.Data[ProfileDataKey] = id;
                    changed = true;
                }
                changed |= SetProfileSubOption(option, id);
                changed |= RemoveTaskProfileOverride(task);
            }
            catch (Exception ex)
            {
                changed |= SetStaminaChoice(option, UnresolvedStaminaCase, -1);
                processor.AddLog("[消耗体力] " + ex.Message + "。请重新选择体力消耗关卡，确认前不会执行。", "OrangeRed");
            }
        }
        if (changed) Persist(processor);
    }

    private void Tick(object sender, EventArgs args)
    {
        if (disposed || Instances.TopLevel == null || TaskListBusy() || MaaProcessor.Interface?.Option == null
            || !MaaProcessor.Interface.Option.TryGetValue("体力消耗关卡", out var definition) || definition.Cases == null) return;
        int customIndex = definition.Cases.FindIndex(c => c.Name == CaseName);
        if (customIndex < 0) return;
        try
        {
            // Remove the previous global placements if this source is reloaded in the same frontend.
            foreach (var old in Instances.TopLevel.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Name == "TkfmCustomStageSettings").ToArray())
                (old.Parent as Panel)?.Children.Remove(old);
            foreach (var old in Instances.TopLevel.GetVisualDescendants().OfType<Border>()
                .Where(b => b.Name == "TkfmCustomStageSettingsCard").ToArray())
                (old.Parent as Panel)?.Children.Remove(old);

            foreach (var processor in MaaProcessor.Processors.ToArray())
            {
                var vm = processor.ViewModel;
                if (vm == null || TkfmCustomStage.EditingBlocked(processor)) continue;
                if (!TkfmCustomStage.Busy(processor))
                {
                    Migrate(processor, customIndex);
                    NormalizeStaminaChoices(processor, definition);
                }
                if (subscriptions.ContainsKey(vm)) continue;
                Action<DragItemViewModel, bool> handler = (task, visible) =>
                {
                    if (visible) active[vm] = task;
                    else if (active.TryGetValue(vm, out var selected) && ReferenceEquals(selected, task)) active.Remove(vm);
                    Dispatcher.UIThread.Post(() => Tick(null, EventArgs.Empty));
                };
                subscriptions[vm] = handler; vm.SetOptionRequested += handler;
                var opened = vm.TaskItemViewModels.LastOrDefault(t => t.EnableSetting);
                if (opened != null) active[vm] = opened;
            }
            foreach (var view in Instances.TopLevel.GetVisualDescendants().OfType<TaskQueueView>())
            {
                var vm = view.DataContext as TaskQueueViewModel;
                if (vm == null) continue;
                if (active.TryGetValue(vm, out var selectedTask) && selectedTask.InterfaceItem?.Entry == "DailyStaminaStart")
                {
                    ShowScoreLimitSuffix(view);
                    HideProfileInput(view);
                }
                foreach (var combo in view.GetVisualDescendants().OfType<ComboBox>().ToArray())
                {
                    var row = combo.Tag as CustomStageSelectRow;
                    if (row != null)
                    {
                        // Existing rows belong to the task that created their panel, including hidden caches.
                        Refresh(row, definition);
                        continue;
                    }
                    if (!combo.IsVisible || combo.GetVisualAncestors().OfType<Control>().Any(parent => !parent.IsVisible)) continue;
                    if (!ReferenceEquals(combo.ItemsSource, definition.Cases)
                        || !active.TryGetValue(vm, out var task) || task.InterfaceItem?.Entry != "DailyStaminaStart") continue;
                    if (TkfmCustomStage.EditingBlocked(vm.Processor)) continue;
                    Install(combo, vm.Processor, task, definition);
                }
            }
        }
        catch (Exception ex) { LoggerHelper.Error("TKFMaa 消耗体力关卡选择：" + ex.Message); }
    }

    private static void ShowScoreLimitSuffix(TaskQueueView view)
    {
        var options = view.FindControl<StackPanel>("CommonOptionSettings");
        if (options == null) return;
        foreach (var input in options.GetVisualDescendants().OfType<TextBox>())
        {
            if (input.InnerRightContent != null || input.Parent is not Grid row) continue;
            if (!row.Children.OfType<StackPanel>().SelectMany(label => label.Children.OfType<TextBlock>())
                .Any(label => label.Text == "活动分数上限")) continue;

            // Keep the native value and its bindings so existing settings retain their meaning.
            input.MinWidth = 0;
            input.Width = 88;
            input.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            input.TextAlignment = TextAlignment.Right;
            input.InnerRightContent = new TextBlock
            {
                Text = "000",
                FontSize = input.FontSize,
                Foreground = input.Foreground,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
        }
    }

    private static void HideProfileInput(TaskQueueView view)
    {
        var options = view.FindControl<StackPanel>("CommonOptionSettings");
        if (options == null) return;
        foreach (var input in options.GetVisualDescendants().OfType<TextBox>())
        {
            if (input.Parent is not Grid row) continue;
            if (!row.Children.OfType<StackPanel>().SelectMany(label => label.Children.OfType<TextBlock>())
                .Any(label => label.Text == ProfileInputLabel)) continue;
            // The profile ID is maintained by the custom selector and stored in the
            // child option; exposing the raw GUID would only invite accidental edits.
            row.IsVisible = false;
        }
    }

    private void Install(ComboBox original, MaaProcessor processor, DragItemViewModel task,
        MaaInterface.MaaInterfaceOption definition)
    {
        if (!(original.Parent is Grid grid) || !(grid.Parent is StackPanel wrapper)) return;
        var combo = new ComboBox
        {
            MinWidth = original.MinWidth, Margin = original.Margin,
            HorizontalAlignment = original.HorizontalAlignment, VerticalAlignment = original.VerticalAlignment,
            MaxHeight = original.MaxHeight
        };
        foreach (var name in original.Classes)
            if (!name.StartsWith(":", StringComparison.Ordinal)) combo.Classes.Add(name);
        Grid.SetColumn(combo, Grid.GetColumn(original)); Grid.SetRow(combo, Grid.GetRow(original));
        var row = new CustomStageSelectRow { Owner = this, Processor = processor, Task = task, Combo = combo };
        combo.Tag = row;
        int index = grid.Children.IndexOf(original); grid.Children.RemoveAt(index); grid.Children.Insert(index, combo);
        var manage = new Button { Content = "管理自定义关卡", Margin = new Thickness(10, 4, 10, 6),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        row.Manage = manage; wrapper.Children.Add(manage);
        manage.Click += (_, __) => row.Owner.Open(row, false);
        combo.SelectionChanged += (_, __) =>
        {
            if (row.Updating || row.Owner.disposed || TkfmCustomStage.EditingBlocked(processor)) return;
            var choice = combo.SelectedItem as CustomStageChoice;
            if (choice == null) return;
            if (choice.Add)
            {
                row.Signature = null; row.Owner.Refresh(row, definition); row.Owner.Open(row, true); return;
            }
            Select(processor, task, choice); row.Signature = null;
            row.Owner.Refresh(row, definition);
        };
        Refresh(row, definition);
    }

    private void Refresh(CustomStageSelectRow row, MaaInterface.MaaInterfaceOption definition)
    {
        row.Owner = this;
        bool busy = TkfmCustomStage.EditingBlocked(row.Processor);
        row.Combo.IsEnabled = row.Manage.IsEnabled = !busy;
        if (busy) return;
        var config = TkfmCustomStage.ReadConfig(row.Processor);
        var option = StageOption(row.Task);
        if (option == null) return;
        string id = SelectedId(row.Task);
        string caseName = Field(option, StaminaCaseDataKey);
        string signature = config.ToString(Formatting.None) + "|" + caseName + "|" + id;
        if (row.Signature == signature) return;
        var choices = definition.Cases.Where(item => item.Name != CaseName && item.Name != TkfmCustomStage.MealProfileName)
            .Select(item => new CustomStageChoice
        {
            Label = string.IsNullOrEmpty(item.DisplayName) ? item.Name : item.DisplayName, StaminaCase = item.Name
        }).ToList();
        foreach (var profile in (config["profiles"] as JArray ?? new JArray()).OfType<JObject>())
            choices.Add(new CustomStageChoice
            {
                Label = (string)profile["name"] + "（自定义）", ProfileId = (string)profile["id"], StaminaCase = CaseName
            });
        CustomStageChoice selected;
        if (caseName == CaseName)
        {
            selected = choices.FirstOrDefault(c => c.ProfileId == id && !string.IsNullOrEmpty(id));
            if (selected == null)
            {
                selected = new CustomStageChoice { Label = "自定义关卡已删除或未配置，请重新选择", ProfileId = id, StaminaCase = CaseName };
                choices.Add(selected);
            }
        }
        else
        {
            selected = choices.FirstOrDefault(c => c.StaminaCase == caseName);
            if (selected == null)
            {
                selected = new CustomStageChoice { Label = "关卡未确认，请重新选择" };
                choices.Add(selected);
            }
        }
        choices.Add(new CustomStageChoice { Label = "＋ 添加自定义关卡…", Add = true });
        row.Updating = true;
        try { row.Combo.ItemsSource = choices; row.Combo.SelectedItem = selected; row.Signature = signature; }
        finally { row.Updating = false; }
    }

    private async void Open(CustomStageSelectRow row, bool add)
    {
        if (disposed || TkfmCustomStage.EditingBlocked(row.Processor)) return;
        if (editor != null) { editor.Activate(); return; }
        try
        {
            var window = new CustomStageEditor(row.Processor, SelectedId(row.Task), add);
            window.Saved += id =>
            {
                if (disposed || string.IsNullOrEmpty(id) || TkfmCustomStage.EditingBlocked(row.Processor)) return;
                var cases = MaaProcessor.Interface.Option["体力消耗关卡"].Cases;
                int index = cases.FindIndex(c => c.Name == CaseName);
                if (index < 0) return;
                Select(row.Processor, row.Task, new CustomStageChoice { ProfileId = id, StaminaCase = CaseName });
                row.Signature = null; Refresh(row, MaaProcessor.Interface.Option["体力消耗关卡"]);
            };
            editor = window;
            await window.ShowDialog((Window)Instances.TopLevel);
        }
        catch (Exception ex) { row.Processor.AddLog("[自定义关卡] 无法打开设置：" + ex.Message, "OrangeRed"); }
        finally { editor = null; }
    }

    public void Dispose()
    {
        disposed = true; timer.Stop(); timer.Tick -= Tick;
        foreach (var pair in subscriptions) pair.Key.SetOptionRequested -= pair.Value;
        subscriptions.Clear(); active.Clear(); editor?.Close();
    }
}

internal enum CustomStageImageRole { Entry, Intermediate, Stage }

// Examples are compressed excerpts of device captures, never recognition templates.
internal static class CustomStageExamples
{
    internal static Button Help(Window owner, string resource, CustomStageImageRole role)
    {
        string label = CustomStageCapture.ImageLabel(role) + "截图示例";
        var button = new Button
        {
            Content = "?", Width = 28, Height = 28, MinWidth = 0, MinHeight = 0, CornerRadius = new CornerRadius(14),
            FontSize = 16, FontWeight = FontWeight.SemiBold, Padding = new Thickness(0),
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        ToolTip.SetTip(button, label);
        Avalonia.Automation.AutomationProperties.SetName(button, label);
        button.Click += async (_, __) =>
        {
            try { await Show(owner, resource, role, label); }
            catch (Exception ex) { LoggerHelper.Error("TKFMaa 截图示例：" + ex.Message); }
        };
        return button;
    }

    private static async Task Show(Window owner, string resource, CustomStageImageRole role, string label)
    {
        // Coordinates are in the 720p excerpt's local space. Scale frame and image as a single visual.
        var (file, width, height, box, tip) = role switch
        {
            CustomStageImageRole.Intermediate => ("intermediate", 480, 320, new Rect(317, 100, 84, 88),
                "进入活动后，还要再点一次才能看到关卡列表时，框选按钮上的固定图案，例如红框里的小屋。直接进入地图的活动请留空。"),
            CustomStageImageRole.Stage => ("stage", 560, 300, new Rect(92, 204, 122, 40),
                "固定刷某一关时，只框选关卡名称，例如红框里的「过弯特训」。避开星级和体力数字。按体力随机找关时请留空。"),
            _ => ("entry", 600, 360, new Rect(48, 203, 120, 45),
                "活动封面（大图）可能随版本变化，请优先截取下方的小图。在三个位置中找到目标活动，只框选一张小图里的名称或标志，不要把相邻小图框进来。")
        };
        var dialog = new Window
        {
            Title = label, Width = 500, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var body = new StackPanel { Spacing = 12, Margin = new Thickness(20) };
        body.Children.Add(new TextBlock { Text = label, FontSize = 18, FontWeight = FontWeight.SemiBold });
        var path = Path.Combine(resource, "custom", "examples", file + ".jpg");
        using var bitmap = File.Exists(path) ? new Bitmap(path) : null;
        if (bitmap != null)
        {
            var canvas = new Canvas { Width = width, Height = height };
            canvas.Children.Add(new Image { Source = bitmap, Width = width, Height = height, Stretch = Stretch.Fill });
            // Keep the outline outside the recommended crop so it doesn't obscure text.
            void Outline(IBrush brush, double thickness)
            {
                var rect = new Rectangle
                {
                    Stroke = brush, StrokeThickness = thickness,
                    Width = box.Width + 8, Height = box.Height + 8, RadiusX = 4, RadiusY = 4
                };
                Canvas.SetLeft(rect, box.X - 4); Canvas.SetTop(rect, box.Y - 4);
                canvas.Children.Add(rect);
            }
            Outline(Brushes.White, 7);
            Outline(Brushes.Red, 4);
            body.Children.Add(new Viewbox { Child = canvas, Stretch = Stretch.Uniform, Height = 460.0 * height / width });
        }
        body.Children.Add(new TextBlock { Text = tip, TextWrapping = TextWrapping.Wrap });
        var close = new Button { Content = "知道了", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        close.Click += (_, __) => dialog.Close();
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; dialog.Close(); } };
        body.Children.Add(close);
        dialog.Content = body;
        await dialog.ShowDialog(owner);
    }
}

internal sealed class CustomStageDraft
{
    internal readonly JObject Data;
    internal readonly JObject SavedData;
    internal byte[] Entry, Intermediate, Stage, Page;
    internal int RenameOrder;
    internal bool HasIntermediateScreenshot => Intermediate != null || !string.IsNullOrWhiteSpace((string)Data["intermediate"]);
    internal bool HasStageScreenshot => Stage != null || !string.IsNullOrWhiteSpace((string)Data["stage"]);

    internal CustomStageDraft(JObject data, bool saved = false)
    {
        Data = data;
        if (saved) SavedData = (JObject)data.DeepClone();
    }

    internal string StoredCostText => ((int?)Data["cost"] ?? TkfmCustomStage.DefaultStageCost).ToString();
    public override string ToString() => (string)Data["name"] ?? "未命名";
}

internal sealed class CustomStageEditor : Window
{
    private readonly MaaProcessor processor;
    private readonly string resource;
    private readonly List<CustomStageDraft> drafts = new List<CustomStageDraft>();
    private readonly ListBox choices = new ListBox { MinHeight = 42, MaxHeight = 112 };
    private readonly Button delete;
    private readonly TextBox name = new TextBox { Watermark = "给配置取一个名字（最多64字）", MaxLength = 64 };
    private readonly TextBox cost = new TextBox { Watermark = "每次消耗体力：1-999", MaxLength = 3 };
    private readonly TextBlock status = new TextBlock { TextWrapping = TextWrapping.Wrap };
    private readonly Image entryPreview = new Image { Height = 100, Stretch = Stretch.Uniform };
    private readonly Image intermediatePreview = new Image { Height = 100, Stretch = Stretch.Uniform };
    private readonly Image stagePreview = new Image { Height = 100, Stretch = Stretch.Uniform };
    private readonly TextBlock randomStageHint = new TextBlock { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock unsupportedCost = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Red };
    private readonly Button clearIntermediate;
    private readonly Button clearStage;
    private readonly StackPanel form = new StackPanel { Spacing = 12 };
    private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
    private CustomStageDraft current;
    private string confirmDelete;
    private int renameOrder;
    private bool loading;
    private bool closed;
    private Window capture;

    internal event Action<string> Saved;

    internal CustomStageEditor(MaaProcessor processor, string selectedId = "", bool add = false)
    {
        this.processor = processor;
        resource = TkfmCustomStage.ResourceRoot(processor);
        Title = "自定义关卡设置";
        Width = 640; Height = 790; MinWidth = 440; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var config = TkfmCustomStage.ReadConfig(processor);
        foreach (var item in (config["profiles"] as JArray ?? new JArray()).OfType<JObject>())
            drafts.Add(new CustomStageDraft((JObject)item.DeepClone(), saved: true));
        form.Children.Add(new TextBlock { Text = "运行中也可编辑和保存。关卡选择下次启动队列生效；已保存配置的图片和体力消耗在该步骤开始时读取，当前正在执行的步骤保持原值。切换配置保留本窗口编辑，关闭窗口放弃未保存的修改。",
            TextWrapping = TextWrapping.Wrap });
        form.Children.Add(new TextBlock { Text = "关卡配置" });
        form.Children.Add(choices);
        var tools = new WrapPanel { Orientation = Avalonia.Layout.Orientation.Horizontal };
        tools.Children.Add(Button("新增", () => Add(false)));
        tools.Children.Add(Button("复制", () => Add(true)));
        delete = Button("删除", Delete);
        tools.Children.Add(delete);
        form.Children.Add(tools);
        form.Children.Add(new TextBlock { Text = "配置名称" });
        form.Children.Add(name);
        form.Children.Add(new TextBlock { Text = "每次消耗体力（用于体力不足判断）" });
        form.Children.Add(cost);
        AddCaptureRow("设置活动入口截图", CustomStageImageRole.Entry);
        form.Children.Add(entryPreview);
        AddCaptureRow("设置中间入口截图（可选）", CustomStageImageRole.Intermediate);
        form.Children.Add(intermediatePreview);
        clearIntermediate = Button("清除中间入口截图", ClearIntermediate);
        form.Children.Add(clearIntermediate);
        AddCaptureRow("设置关卡截图", CustomStageImageRole.Stage);
        form.Children.Add(randomStageHint);
        form.Children.Add(unsupportedCost);
        form.Children.Add(stagePreview);
        clearStage = Button("清除关卡截图", ClearStage);
        form.Children.Add(clearStage);
        cost.TextChanged += (_, __) => UpdateCostMode();
        form.Children.Add(new TextBlock
        {
            Text = "活动入口和关卡列表之间还要点击一次时，可录制中间入口。框选可点击的按钮或图标，避开倒计时和动画。",
            TextWrapping = TextWrapping.Wrap
        });
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), Margin = new Thickness(20) };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var close = new Button { Content = "×", MinWidth = 36, MinHeight = 32, FontSize = 20 };
        Avalonia.Automation.AutomationProperties.SetName(close, "不保存并退出");
        close.Click += (_, __) => Close();
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(new TextBlock
        {
            Text = "自定义关卡设置", FontSize = 20, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        });
        body.Children.Add(header);
        var scroll = new ScrollViewer { Content = form };
        Grid.SetRow(scroll, 1); body.Children.Add(scroll);
        Grid.SetRow(status, 2); status.Margin = new Thickness(0, 10); body.Children.Add(status);
        var save = Button("保存并使用此关卡", Save);
        var exit = Button("不保存并退出", () => Close());
        var footer = new WrapPanel();
        footer.Children.Add(save); footer.Children.Add(exit);
        Grid.SetRow(footer, 3); body.Children.Add(footer);
        Content = body;
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            Close(); e.Handled = true;
        };
        choices.SelectionChanged += (_, __) =>
        {
            if (loading) return;
            Remember();
            confirmDelete = null;
            current = (choices.SelectedItem as ListBoxItem)?.Tag as CustomStageDraft;
            Load();
        };
        name.TextChanged += (_, __) =>
        {
            if (!loading && current != null && choices.SelectedItem is ListBoxItem item)
                item.Content = DraftLabel(current, name.Text);
        };
        timer.Tick += (_, __) =>
        {
            bool busy = TkfmCustomStage.EditingBlocked(processor);
            form.IsEnabled = !busy; save.IsEnabled = !busy;
            if (busy) status.Text = "设备正在连接或实例已关闭，暂时不能编辑或截图。";
        };
        timer.Start();
        Closed += (_, __) =>
        {
            closed = true; timer.Stop(); capture?.Close();
            SetPreview(entryPreview, null);
            SetPreview(intermediatePreview, null);
            SetPreview(stagePreview, null);
        };
        if (add)
        {
            // Add calls Remember(). Keep current unset until the form has loaded a draft.
            Add(false);
            return;
        }

        string explicitId = (selectedId ?? "").Trim();
        // Opening from a task must never fall back to another profile. That made the editor
        // display an unrelated screenshot while the task still carried the missing ID.
        current = explicitId.Length > 0
            ? drafts.FirstOrDefault(d => (string)d.Data["id"] == explicitId)
            : null;
        RefreshChoices();
        if (current == null)
            status.Text = explicitId.Length > 0
                ? "当前任务选择的关卡已删除或未配置，请从列表重新选择，不能沿用其他配置的截图。"
                : "当前任务尚未选择自定义关卡，请先选择或新增配置。";
    }

    private void AddCaptureRow(string label, CustomStageImageRole role)
    {
        var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal };
        row.Children.Add(Button(label, async () => await Capture(role)));
        row.Children.Add(CustomStageExamples.Help(this, resource, role));
        form.Children.Add(row);
    }

    private static Button Button(string text, Action action)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0) };
        button.Click += (_, __) => action();
        return button;
    }

    private void Remember()
    {
        if (current == null || loading) return;
        string label = (name.Text ?? "").Trim();
        if (!string.Equals(label, (string)current.Data["name"], StringComparison.Ordinal))
        {
            current.Data["name"] = label;
            current.RenameOrder = ++renameOrder;
        }
        if (cost.Text == current.StoredCostText) current.Data.Remove("cost_text");
        else current.Data["cost_text"] = cost.Text ?? "";
    }

    private static string DraftLabel(CustomStageDraft draft, string label)
    {
        label = string.IsNullOrWhiteSpace(label) ? "未命名" : label.Trim();
        return label + (draft.SavedData == null ? "（新建未保存）" : "（已保存）");
    }

    private void RefreshChoices()
    {
        loading = true;
        var items = drafts.Select(draft => new ListBoxItem
        {
            Tag = draft,
            Content = DraftLabel(draft, (string)draft.Data["name"])
        }).ToArray();
        choices.ItemsSource = items;
        choices.SelectedItem = items.FirstOrDefault(item => ReferenceEquals(item.Tag, current));
        choices.IsVisible = items.Length > 0;
        loading = false;
        Load();
    }

    private void Load()
    {
        loading = true;
        name.Text = (string)current?.Data["name"] ?? "";
        cost.Text = (string)current?.Data["cost_text"] ?? current?.StoredCostText ?? TkfmCustomStage.DefaultStageCost.ToString();
        name.IsEnabled = cost.IsEnabled = delete.IsEnabled = current != null;
        delete.Content = confirmDelete == null ? "删除" : "确认删除";
        UpdateCostMode();
        intermediatePreview.IsVisible = clearIntermediate.IsVisible = current?.HasIntermediateScreenshot == true;
        var errors = new[]
        {
            LoadPreview(entryPreview, CustomStageImageRole.Entry),
            LoadPreview(intermediatePreview, CustomStageImageRole.Intermediate),
            LoadPreview(stagePreview, CustomStageImageRole.Stage)
        }.Where(error => error != null).ToArray();
        status.Text = errors.Length > 0 ? string.Join("。", errors) + "。可重新截取或删除此配置。"
            : current == null ? "没有配置。点击新增开始设置。" : "编辑后点击“保存并使用此关卡”生效。";
        loading = false;
    }

    private void UpdateCostMode()
    {
        bool hasScreenshot = current?.HasStageScreenshot == true;
        stagePreview.IsVisible = clearStage.IsVisible = hasScreenshot;
        randomStageHint.IsVisible = current != null && !hasScreenshot;
        bool validCost = int.TryParse(cost.Text, out int value) && TkfmCustomStage.ValidStageCost(value);
        string label = validCost ? $"{value} 体力" : "上方填写的体力";
        randomStageHint.Text = $"如果不设置关卡截图，程序会自动寻找随机一关消耗 {label} 的关卡并游玩。";
        unsupportedCost.IsVisible = randomStageHint.IsVisible && validCost && !TkfmCustomStage.SupportsStageCost(value);
        if (unsupportedCost.IsVisible) unsupportedCost.Text = TkfmCustomStage.UnsupportedStageCostMessage(value);
    }

    private void ClearIntermediate()
    {
        if (current == null || TkfmCustomStage.EditingBlocked(processor)) return;
        Remember();
        current.Intermediate = null;
        current.Data.Remove("intermediate");
        Load();
        status.Text = "已清除中间入口截图，点击保存后生效。";
    }

    private void ClearStage()
    {
        if (current == null || TkfmCustomStage.EditingBlocked(processor)) return;
        Remember();
        current.Stage = current.Page = null;
        current.Data.Remove("stage");
        current.Data.Remove("page");
        Load();
        status.Text = "已清除关卡截图，点击保存后生效。";
    }

    private string LoadPreview(Image view, CustomStageImageRole role)
    {
        try
        {
            SetPreview(view, ImageBytes(current, role));
            return null;
        }
        catch (Exception)
        {
            SetPreview(view, null);
            return CustomStageCapture.ImageLabel(role) + "截图无法读取";
        }
    }

    private byte[] ImageBytes(CustomStageDraft draft, CustomStageImageRole role)
    {
        if (draft == null) return null;
        var (bytes, key) = role switch
        {
            CustomStageImageRole.Stage => (draft.Stage, "stage"),
            CustomStageImageRole.Intermediate => (draft.Intermediate, "intermediate"),
            _ => (draft.Entry, "entry")
        };
        if (bytes != null) return bytes;
        string relative = (string)draft.Data[key];
        return string.IsNullOrWhiteSpace(relative) ? null
            : File.ReadAllBytes(TkfmCustomStage.TemplateFile(resource, relative));
    }

    private static void SetPreview(Image view, byte[] png)
    {
        var old = view.Source as IDisposable;
        if (png == null) view.Source = null;
        else using (var stream = new MemoryStream(png)) view.Source = new Bitmap(stream);
        old?.Dispose();
    }

    private void Add(bool copy)
    {
        if (TkfmCustomStage.EditingBlocked(processor)) return;
        Remember();
        var data = copy && current != null ? (JObject)current.Data.DeepClone() : new JObject { ["cost"] = TkfmCustomStage.DefaultStageCost };
        string stem = copy && current != null ? ((string)current.Data["name"] ?? "配置") + " 副本" : "新配置";
        stem = stem.Substring(0, Math.Min(stem.Length, 54));
        string candidate = stem; int suffix = 2;
        while (drafts.Any(d => string.Equals((string)d.Data["name"], candidate, StringComparison.OrdinalIgnoreCase)))
            candidate = stem + " " + suffix++;
        data["id"] = Guid.NewGuid().ToString("N"); data["name"] = candidate;
        var added = new CustomStageDraft(data);
        if (copy && current != null)
        {
            added.Entry = current.Entry;
            added.Intermediate = current.Intermediate;
            added.Stage = current.Stage;
            added.Page = current.Page;
        }
        current = added; drafts.Add(added); confirmDelete = null; RefreshChoices();
    }

    private void Delete()
    {
        if (closed || TkfmCustomStage.EditingBlocked(processor) || current == null) return;
        string id = (string)current.Data["id"];
        if (confirmDelete != id)
        {
            confirmDelete = id;
            delete.Content = "确认删除";
            status.Text = "点击“确认删除”移除“" + (string)(current.SavedData ?? current.Data)["name"] + "”。";
            return;
        }

        var removed = current;
        try
        {
            if (removed.SavedData != null)
            {
                // Delete the stored ID only. Other drafts and their pending captures stay in the editor.
                var config = TkfmCustomStage.ReadConfig(processor);
                var profiles = config["profiles"] as JArray;
                var saved = profiles?.OfType<JObject>().FirstOrDefault(item => (string)item["id"] == id);
                if (saved != null)
                {
                    saved.Remove();
                    if ((string)config["selected"] == id)
                        config["selected"] = (string)profiles.OfType<JObject>().FirstOrDefault()?["id"] ?? "";
                    processor.InstanceConfiguration.SetValue(TkfmCustomStage.ConfigKey, config);
                }
            }
        }
        catch (Exception ex)
        {
            status.Text = "删除失败，" + ex.Message;
            return;
        }

        drafts.Remove(removed);
        current = drafts.FirstOrDefault();
        confirmDelete = null;
        RefreshChoices();
        status.Text = "已删除“" + (string)(removed.SavedData ?? removed.Data)["name"] + "”。";
    }

    private async Task Capture(CustomStageImageRole role)
    {
        if (closed) return;
        if (current == null)
        {
            status.Text = "请先新增并选择一份自定义关卡配置，再设置截图。";
            return;
        }
        if (TkfmCustomStage.EditingBlocked(processor))
        {
            status.Text = "设备正在连接或实例已关闭，暂时不能截图。请连接完成后重试。";
            return;
        }
        if (capture != null)
        {
            capture.Activate();
            status.Text = "截图窗口已经打开；如果被游戏窗口遮挡，请从任务栏切回助手。";
            return;
        }
        var selected = current;
        try
        {
            Remember();
            bool captureListMarker = role == CustomStageImageRole.Stage && !selected.HasIntermediateScreenshot;
            var window = new CustomStageCapture(processor, resource, role, captureListMarker);
            capture = window;
            var result = await window.ShowDialog<CustomStageSelection>(this);
            if (closed || result == null || TkfmCustomStage.EditingBlocked(processor)) return;
            switch (role)
            {
                case CustomStageImageRole.Stage:
                    selected.Stage = result.Template;
                    selected.Page = result.Page;
                    selected.Data.Remove("page");
                    break;
                case CustomStageImageRole.Intermediate:
                    selected.Intermediate = result.Template;
                    break;
                default:
                    selected.Entry = result.Template;
                    if (result.IsCard) selected.Data["entry_card"] = true;
                    else selected.Data.Remove("entry_card");
                    break;
            }
            Load();
            status.Text = "已截取" + CustomStageCapture.ImageLabel(role) + "，点击保存后生效。";
        }
        catch (Exception ex)
        {
            string message = "截图失败：" + ex.Message;
            if (!closed) status.Text = message;
            processor.AddLog("[自定义关卡] " + message, "OrangeRed");
        }
        finally { capture = null; }
    }

    private void ValidateScreenshot(string label, string role, byte[] captured, JToken savedPath)
    {
        if (captured != null) return;
        string relative = (string)savedPath;
        if (string.IsNullOrWhiteSpace(relative))
            throw new InvalidOperationException($"“{label}”尚未设置{role}，请先截取");
        try { TkfmCustomStage.TemplatePath(resource, relative); }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"“{label}”的{role}无法使用。{ex.Message}", ex);
        }
    }

    private void Save()
    {
        if (closed || TkfmCustomStage.EditingBlocked(processor)) return;
        try
        {
            Remember();
            if (!string.Equals(resource, TkfmCustomStage.ResourceRoot(processor), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("资源已切换，请关闭设置后重新打开");

            var pending = new List<(CustomStageDraft Draft, JObject Item)>();
            string selectedId = "";
            bool overwroteSelected = false;
            var byName = drafts.GroupBy(draft => ((string)draft.Data["name"] ?? "").Trim(),
                StringComparer.OrdinalIgnoreCase);
            foreach (var group in byName)
            {
                // The last rename provides the replacement. Keep the existing name owner's
                // ID so tasks that already refer to that name continue to find it.
                var draft = group.OrderByDescending(candidate => candidate.RenameOrder)
                    .ThenByDescending(candidate => candidate == current).First();
                var owner = group.FirstOrDefault(candidate => string.Equals(
                    ((string)candidate.SavedData?["name"])?.Trim(), group.Key, StringComparison.OrdinalIgnoreCase));
                var item = (JObject)draft.Data.DeepClone();
                item["id"] = (string)(owner ?? draft).Data["id"];
                string label = ((string)item["name"] ?? "").Trim();
                bool selected = group.Contains(current);
                bool overwriting = group.Count() > 1;
                bool hasCaptures = draft.Entry != null || draft.Intermediate != null || draft.Stage != null || draft.Page != null;

                // Old profiles with missing files must not block an unrelated save.
                if (selected || overwriting || hasCaptures || !JToken.DeepEquals(item, draft.SavedData))
                {
                    if (label.Length == 0)
                        throw new InvalidOperationException($"列表第 {drafts.IndexOf(draft) + 1} 项的配置名称不能为空");
                    if (label.Length > 64)
                        throw new InvalidOperationException($"列表第 {drafts.IndexOf(draft) + 1} 项的配置名称不能超过 64 字");
                    if (label.Any(char.IsControl))
                        throw new InvalidOperationException($"列表第 {drafts.IndexOf(draft) + 1} 项的配置名称包含控制字符，请重新输入");
                    if (!int.TryParse((string)item["cost_text"] ?? draft.StoredCostText, out var value)
                        || !TkfmCustomStage.ValidStageCost(value))
                        throw new InvalidOperationException($"“{label}”的体力消耗须为1-999的整数");
                    item["name"] = label;
                    item["cost"] = value;
                    ValidateScreenshot(label, "活动入口截图", draft.Entry, item["entry"]);
                    if (draft.HasIntermediateScreenshot)
                        ValidateScreenshot(label, "中间入口截图", draft.Intermediate, item["intermediate"]);
                    if (draft.HasStageScreenshot)
                    {
                        ValidateScreenshot(label, "关卡截图", draft.Stage, item["stage"]);
                        if (!draft.HasIntermediateScreenshot && (draft.Page != null
                            || !string.IsNullOrWhiteSpace((string)item["page"])))
                            ValidateScreenshot(label, "关卡列表标记", draft.Page, item["page"]);
                    }
                    else
                    {
                        item.Remove("stage");
                        item.Remove("page");
                    }
                }
                item.Remove("cost_text");
                pending.Add((draft, item));
                if (selected)
                {
                    selectedId = (string)item["id"] ?? "";
                    overwroteSelected = overwriting;
                }
            }

            var saved = new JArray();
            foreach (var (draft, item) in pending)
            {
                // Immutable filenames prevent the native template cache from reusing replaced crops.
                string revision = "UserStages/" + Guid.NewGuid().ToString("N");
                foreach (var pair in new[]
                {
                    (Key: "entry", Bytes: draft.Entry), (Key: "intermediate", Bytes: draft.Intermediate),
                    (Key: "stage", Bytes: draft.Stage),
                    (Key: "page", Bytes: draft.HasIntermediateScreenshot ? null : draft.Page)
                })
                {
                    if (pair.Bytes == null) continue;
                    string relative = revision + "/" + pair.Key + ".png";
                    string path = Path.Combine(TkfmCustomStage.UserResourceRoot, "image", relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllBytes(path, pair.Bytes);
                    item[pair.Key] = relative;
                }
                saved.Add(item);
            }
            processor.InstanceConfiguration.SetValue(TkfmCustomStage.ConfigKey, new JObject
            {
                ["version"] = 1, [TkfmCustomStage.MealSeedKey] = true, ["selected"] = selectedId, ["profiles"] = saved
            });
            drafts.Clear();
            foreach (var item in saved.OfType<JObject>())
                drafts.Add(new CustomStageDraft((JObject)item.DeepClone(), saved: true));
            current = drafts.FirstOrDefault(draft => (string)draft.Data["id"] == selectedId);
            confirmDelete = null;
            renameOrder = 0;
            RefreshChoices();
            status.Text = current == null ? "已保存：没有自定义关卡。"
                : (overwroteSelected ? "已覆盖同名关卡" : "已保存关卡") + "“" + current
                    + "”。关卡选择下次启动队列生效。";
            Saved?.Invoke(selectedId);
            processor.AddLog("[自定义关卡] 已保存" + drafts.Count + "份配置；默认：" + (current?.ToString() ?? "无"), changeColor: false);
        }
        catch (Exception ex) { status.Text = "未保存：" + ex.Message; }
    }
}

internal sealed class CustomStageSelection
{
    internal byte[] Template, Page;
    internal bool IsCard;
}

internal sealed class CustomStageCapture : Window
{
    private readonly MaaProcessor processor;
    private readonly Canvas canvas = new Canvas { Width = 720, Height = 1280, Background = Brushes.Black };
    private readonly Image image = new Image { Width = 720, Height = 1280, Stretch = Stretch.Fill };
    private readonly Rectangle selection = new Rectangle
    {
        Stroke = Brushes.DeepSkyBlue, StrokeThickness = 3,
        Fill = new SolidColorBrush(Color.FromArgb(45, 0, 160, 255)), IsVisible = false, IsHitTestVisible = false
    };
    private readonly TextBlock hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock message = new TextBlock { TextWrapping = TextWrapping.Wrap };
    private readonly Button freeze = new Button { Content = "截取", IsEnabled = false };
    private readonly Button confirm = new Button { Content = "使用选区", IsEnabled = false };
    private readonly Button refresh = new Button { Content = "刷新 / 重新截取" };
    private readonly Button exit = new Button { Content = "不保存并退出" };
    private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
    private byte[] frame;
    private Point start;
    private bool frozen, canSelect, dragging, fetching, closed;
    private int left, top, width, height;

    internal static string ImageLabel(CustomStageImageRole role) => role switch
    {
        CustomStageImageRole.Stage => "关卡",
        CustomStageImageRole.Intermediate => "中间入口",
        _ => "活动入口"
    };

    internal CustomStageCapture(MaaProcessor processor, string resource, CustomStageImageRole role, bool captureListMarker)
    {
        this.processor = processor;
        Title = "设置" + ImageLabel(role) + "截图 · 实时画面";
        Width = 540; Height = 850; MinWidth = 390; MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        hint.Text = role switch
        {
            CustomStageImageRole.Stage => "找到目标关卡。点击“截取”，再框选关卡名称。",
            CustomStageImageRole.Intermediate => "进入活动，找到通往关卡列表的按钮。点击“截取”，再框选按钮上的稳定图案。",
            _ => "打开“出征 → 限时活动”，点击“截取”。大封面可能随版本变化，优先框选下方一张活动小图中的名称或标志。"
        };
        canvas.Children.Add(image); canvas.Children.Add(selection);
        canvas.PointerPressed += (_, e) =>
        {
            if (!canSelect || !e.GetCurrentPoint(canvas).Properties.IsLeftButtonPressed) return;
            start = Clamp(e.GetPosition(canvas)); dragging = true;
            e.Pointer.Capture(canvas); UpdateSelection(start); e.Handled = true;
        };
        canvas.PointerMoved += (_, e) => { if (dragging) UpdateSelection(Clamp(e.GetPosition(canvas))); };
        canvas.PointerReleased += (_, e) =>
        {
            if (!dragging) return;
            UpdateSelection(Clamp(e.GetPosition(canvas))); dragging = false; e.Pointer.Capture(null);
            confirm.IsEnabled = width >= 16 && height >= 16 && top >= 160 && top + height <= 1160;
            message.Text = confirm.IsEnabled
                ? "选区：" + width + " × " + height + "，可重新拖框或点击“使用选区”。"
                : "请框选至少16×16像素的活动或关卡，避开顶部菜单和底部导航；可先在游戏中滚动到列表中部再截取。";
        };
        canvas.PointerCaptureLost += (_, __) => dragging = false;
        freeze.Click += async (_, __) =>
        {
            if (frame == null || frozen || closed) return;
            try { EnsureLiveView(); }
            catch (InvalidOperationException ex) { message.Text = ex.Message; return; }
            frozen = true; timer.Stop(); freeze.IsEnabled = false;
            if (role == CustomStageImageRole.Entry)
            {
                refresh.IsEnabled = false;
                try
                {
                    byte[] candidate = frame;
                    bool isLimited = await Task.Run(() => IsLimitedActivityFrame(resource, candidate), cancellation.Token);
                    if (closed) return;
                    if (!isLimited)
                    {
                        message.Text = "请先在游戏中打开“限时活动”，再点击“刷新 / 重新截取”。";
                        return;
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    if (!closed) message.Text = "无法确认限时活动页面：" + ex.Message;
                    return;
                }
                finally { if (!closed) refresh.IsEnabled = true; }
            }
            canSelect = true;
            hint.Text = role == CustomStageImageRole.Entry
                ? "优先框选大封面下方的目标小图，只截一张卡内的名称或标志。点击问号查看示例。"
                : "拖框选中" + ImageLabel(role) + "的稳定文字或图案，避开倒计时和动画。";
            message.Text = "画面已冻结。按住鼠标左键并拖动，框选需要识别的图片。";
        };
        refresh.Click += async (_, __) =>
        {
            if (closed) return;
            frozen = false; canSelect = false; dragging = false; selection.IsVisible = false; confirm.IsEnabled = false;
            freeze.IsEnabled = frame != null;
            await RefreshFrame(); if (!closed && !frozen && frame != null) timer.Start();
        };
        confirm.Click += (_, __) =>
        {
            if (closed || !frozen || !confirm.IsEnabled || TkfmCustomStage.EditingBlocked(processor)) return;
            try
            {
                EnsureLiveView();
                var result = new CustomStageSelection { Template = TkfmCustomStage.Crop(frame, left, top, width, height) };
                result.IsCard = role == CustomStageImageRole.Entry
                    && left >= TkfmCustomStage.CardLeft && left + width <= TkfmCustomStage.CardLeft + TkfmCustomStage.CardWidth
                    && top >= TkfmCustomStage.CardTop && top + height <= TkfmCustomStage.CardTop + TkfmCustomStage.CardHeight;
                if (captureListMarker) result.Page = TkfmCustomStage.Crop(frame, 50, 60, 600, 80);
                Close(result);
            }
            catch (Exception ex) { message.Text = "无法使用选区：" + ex.Message; }
        };
        // Returning no selection leaves the editor's existing draft unchanged.
        // The close handler stops refreshes and cancels any pending frame copy.
        exit.Click += (_, __) => Close();
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            Close(); e.Handled = true;
        };
        var buttons = new WrapPanel();
        foreach (var button in new[] { freeze, refresh, confirm, exit }) { button.Margin = new Thickness(0, 0, 8, 4); buttons.Children.Add(button); }
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), Margin = new Thickness(16) };
        var header = new DockPanel();
        var help = CustomStageExamples.Help(this, resource, role);
        help.Margin = new Thickness(10, 0, 0, 0);
        DockPanel.SetDock(help, Dock.Right);
        header.Children.Add(help); header.Children.Add(hint);
        grid.Children.Add(header);
        var viewer = new Viewbox { Child = canvas, Stretch = Stretch.Uniform, Margin = new Thickness(0, 10) };
        Grid.SetRow(viewer, 1); grid.Children.Add(viewer);
        Grid.SetRow(message, 2); message.Margin = new Thickness(0, 5); grid.Children.Add(message);
        Grid.SetRow(buttons, 3); grid.Children.Add(buttons);
        Content = grid;
        timer.Tick += async (_, __) => await RefreshFrame();
        Opened += async (_, __) =>
        {
            if (Screens.Primary != null) MaxHeight = Math.Max(500, Screens.Primary.WorkingArea.Height / Screens.Primary.Scaling - 60);
            await RefreshFrame(); if (!closed && frame != null) timer.Start();
        };
        Closed += (_, __) =>
        {
            closed = true; timer.Stop(); cancellation.Cancel();
            var old = image.Source as IDisposable; image.Source = null; old?.Dispose();
            frame = null;
        };
    }

    private static Point Clamp(Point point) => new Point(Math.Clamp(point.X, 0, 720), Math.Clamp(point.Y, 0, 1280));
    private void UpdateSelection(Point end)
    {
        left = (int)Math.Floor(Math.Min(start.X, end.X)); top = (int)Math.Floor(Math.Min(start.Y, end.Y));
        width = Math.Min(720 - left, (int)Math.Ceiling(Math.Max(start.X, end.X)) - left);
        height = Math.Min(1280 - top, (int)Math.Ceiling(Math.Max(start.Y, end.Y)) - top);
        Canvas.SetLeft(selection, left); Canvas.SetTop(selection, top);
        selection.Width = width; selection.Height = height; selection.IsVisible = true;
        confirm.IsEnabled = false;
    }

    private void EnsureLiveView()
    {
        if (processor.IsClosed) throw new InvalidOperationException("当前实例已关闭，请重新打开助手");
        if (processor.ViewModel?.IsConnected != true)
            throw new InvalidOperationException("右侧实时画面尚未连接，请等待连接成功后重试");
    }

    private async Task RefreshFrame()
    {
        if (fetching || frozen || closed) return;
        // Keep the displayed frame available while its replacement is prepared.
        fetching = true;
        try
        {
            EnsureLiveView();
            byte[] png = await Task.Run(() => ReadLiveView(processor), cancellation.Token);
            byte[] normalized = await Task.Run(() => Normalize(png), cancellation.Token);
            if (closed || frozen) return;
            EnsureLiveView();
            Bitmap bitmap;
            using (var stream = new MemoryStream(normalized)) bitmap = new Bitmap(stream);
            var old = image.Source as IDisposable; image.Source = bitmap; old?.Dispose(); frame = normalized;
            message.Text = "正在复用助手右侧实时画面（每0.5秒尝试刷新）。在游戏窗口操作到目标页面后点击“截取”；画面不对可不保存并退出。";
            freeze.IsEnabled = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (closed || frozen) return;
            timer.Stop();
            bool canFreeze = frame != null && !processor.IsClosed && processor.ViewModel?.IsConnected == true;
            if (!canFreeze) frame = null;
            freeze.IsEnabled = canFreeze;
            message.Text = "无法刷新右侧实时画面：" + ex.Message + (canFreeze
                ? "。可截取当前预览，或点击“刷新 / 重新截取”等待新画面。"
                : "。确认右侧画面正常后点击“刷新 / 重新截取”。");
        }
        finally { fetching = false; }
    }

    private static byte[] Normalize(byte[] png)
    {
        using (var source = SKBitmap.Decode(png))
        {
            if (source == null) throw new InvalidOperationException("实时画面未返回有效的 PNG 图像");
            if (source.Width >= source.Height || Math.Abs((double)source.Width / source.Height - 9.0 / 16.0) > 0.008)
                throw new InvalidOperationException("需要9:16竖屏设备画面，请将模拟器设置为720×1280或1080×1920");
            if (source.Width == 720 && source.Height == 1280) return png;
            using (var target = new SKBitmap(720, 1280))
            {
                using (var drawing = new SKCanvas(target))
                using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High })
                    drawing.DrawBitmap(source, new SKRect(0, 0, 720, 1280), paint);
                using (var image = SKImage.FromBitmap(target))
                using (var data = image.Encode(SKEncodedImageFormat.Png, 100)) return data.ToArray();
            }
        }
    }

    private static bool IsLimitedActivityFrame(string resourcePath, byte[] frame)
    {
        // Match the frozen cache frame with the same nodes as runtime navigation.
        // A separate tasker has no controller and cannot queue device actions.
        var nodes = JObject.Parse(File.ReadAllText(Path.Combine(resourcePath, "pipeline", "custom_stage.json")));
        using var resource = new MaaResource();
        if (resource.AppendImage(Path.Combine(resourcePath, "image")).Wait() != MaaJobStatus.Succeeded)
            throw new InvalidOperationException("无法读取活动页签图片");
        using var tasker = new MaaTasker(MaaController.Null, resource, DisposeOptions.None);
        using var image = new MaaImageBuffer();
        if (!image.TrySetEncodedData(frame)) throw new InvalidOperationException("截图无效");
        foreach (var node in nodes["CustomStageLimitedActivitySelected"]["recognition"]["param"]["all_of"])
        {
            var recognition = nodes[(string)node]["recognition"];
            var job = tasker.AppendRecognition((string)recognition["type"],
                recognition["param"].ToString(Formatting.None), image);
            if (job.Wait() != MaaJobStatus.Succeeded) return false;
            if (!tasker.GetTaskDetail(job.Id, out _, out var nodeIds, out _) || nodeIds.Length != 1
                || !tasker.GetNodeDetail(nodeIds[0], out _, out var recognitionId, out _, out _)) return false;
            using var box = new MaaRectBuffer();
            using var raw = new MaaImageBuffer();
            using var draws = new MaaImageListBuffer();
            if (!tasker.GetRecognitionDetail(recognitionId, out _, out _, out var hit, box, out _, raw, draws)
                || !hit) return false;
        }
        return true;
    }

    private static byte[] ReadLiveView(MaaProcessor processor)
    {
        // This is the same cached frame path used by the right-side live view.
        // Never launch a second ADB process from the settings window.
        using (var bitmap = processor.GetLiveViewCached())
        {
            if (bitmap == null)
                throw new InvalidOperationException("当前没有可用的实时画面缓存帧");
            using (var output = new MemoryStream())
            {
                bitmap.Save(output);
                return output.ToArray();
            }
        }
    }
}
