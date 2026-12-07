using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MaaFramework.Binding;
using MaaFramework.Binding.Custom;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.Views.Pages;
using MFAAvalonia.Views.Windows;
using Newtonsoft.Json.Linq;
using SukiUI.Controls;

public sealed class TkfmCharacterRosterPage : IMaaCustomAction
{
    private const string Key = "TKFMaa.CharacterRoster.Page";
    private const string Title = "扫描角色卡池";
    private const string Entry = "CharacterRosterStart";
    private const string CardIcon = "F0 M8 2H20V18H18.5V3.5H8Z M4 6H16V22H4Z M5.5 7.5H14.5V20.5H5.5Z M8 11H12V12.5H8Z M7 15H13V16.5H7Z";
    private static readonly string ExportDirectory = Path.Combine(AppPaths.DataRoot, "config", "character-roster");

    public string Name { get; set; } = "TkfmCharacterRosterPage";

    public TkfmCharacterRosterPage()
    {
        if (!OperatingSystem.IsAndroid())
            Dispatcher.UIThread.Post(Install);
    }

    public bool Run<T>(T context, in RunArgs args, in RunResults results) where T : IMaaContext => true;

    private static void Install()
    {
        if (AppDomain.CurrentDomain.GetData(Key) != null) return;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        AppDomain.CurrentDomain.SetData(Key, timer);
        timer.Tick += (_, _) =>
        {
            try
            {
                if (Instances.TopLevel is not RootView root) return;
                foreach (var menu in root.GetVisualDescendants().OfType<SukiSideMenu>())
                {
                    var screenshot = menu.Items.OfType<SukiSideMenuItem>()
                        .FirstOrDefault(item => item.PageContent is ScreenshotView);
                    if (screenshot == null) continue;

                    var item = new SukiSideMenuItem
                    {
                        Header = Title,
                        Icon = Icon(16),
                        IsContentMovable = false,
                        PageContent = new RosterPage()
                    };
                    ToolTip.SetTip(item, Title);
                    item.Bind(SukiSideMenuItem.IsTopMenuExpandedProperty,
                        new Binding(nameof(SukiSideMenu.IsMenuExpanded)) { Source = menu });
                    menu.Items.Insert(menu.Items.IndexOf(screenshot) + 1, item);
                    timer.Stop();
                    return;
                }
            }
            catch (Exception ex)
            {
                timer.Stop();
                LoggerHelper.Error("安装角色卡池导航失败", ex);
            }
        };
        timer.Start();
    }

    private static PathIcon Icon(double size) => new PathIcon
    {
        Data = Geometry.Parse(CardIcon), Width = size, Height = size
    };

    private sealed class RosterPage : UserControl
    {
        private readonly ConditionalWeakTable<MaaProcessor, ScanState> scans = new();
        private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        private readonly TextBlock instanceText = new TextBlock { Opacity = 0.72, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock exportFeedback = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock resultSummary = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly SelectableTextBlock resultIssues = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly Button start = new Button { Content = "开始扫描" };
        private readonly Button stop = new Button { Content = "停止扫描" };
        private readonly Button copyCode = new Button { Content = "复制 TenkaAssist 导入码", IsEnabled = false };
        private readonly Button openMake = new Button { Content = "打开打桩网", IsEnabled = false };
        private MaaProcessor displayedProcessor;

        internal RosterPage()
        {
            start.Classes.Add("Accent");
            start.Click += (_, _) => StartScan();
            stop.Click += (_, _) => StopScan();
            var open = new Button { Content = "打开导出目录" };
            open.Click += (_, _) => OpenExports();
            copyCode.Click += async (_, _) => await CopyImportCode();
            openMake.Click += (_, _) => OpenTeamBuilder();

            var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            heading.Children.Add(Icon(24));
            heading.Children.Add(new TextBlock
            {
                Text = Title, FontSize = 24, FontWeight = FontWeight.SemiBold
            });
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            actions.Children.Add(start);
            actions.Children.Add(stop);
            var settings = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
            settings.Children.Add(new TextBlock
            {
                Text = "扫描已持有的 SSR 及其必杀技等级。",
                TextWrapping = TextWrapping.Wrap, Opacity = 0.72
            });
            settings.Children.Add(actions);
            settings.Children.Add(status);
            var exports = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
            exports.Children.Add(new TextBlock
            {
                Text = "扫描结果", FontSize = 16, FontWeight = FontWeight.SemiBold
            });
            var exportActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            exportActions.Children.Add(copyCode);
            exportActions.Children.Add(openMake);
            exportActions.Children.Add(open);
            exports.Children.Add(resultSummary);
            exports.Children.Add(resultIssues);
            exports.Children.Add(exportActions);
            exports.Children.Add(exportFeedback);

            var body = new StackPanel { Margin = new Thickness(24), Spacing = 16 };
            body.Children.Add(heading);
            body.Children.Add(instanceText);
            body.Children.Add(new GlassCard { Content = settings, IsAnimated = false });
            body.Children.Add(new GlassCard { Content = exports, IsAnimated = false });
            Content = new ScrollViewer { Content = body };

            timer.Tick += (_, _) => Refresh();
            AttachedToVisualTree += (_, _) => { Refresh(); timer.Start(); };
            DetachedFromVisualTree += (_, _) => timer.Stop();
        }

        private static bool Busy(MaaProcessor processor) => processor.IsTaskRunActive || processor.IsConnecting
            || processor.ViewModel?.IsRunning == true || processor.ViewModel?.ToggleEnable == false
            || processor.TaskQueue.Count > 0 || processor.MaaTasker?.IsRunning == true;

        private static bool DeviceBusy(MaaProcessor processor)
        {
            var serial = processor.Config.AdbDevice?.AdbSerial;
            return !string.IsNullOrWhiteSpace(serial) && MaaProcessor.Processors.ToArray().Any(other =>
                other != processor && other.Config.AdbDevice?.AdbSerial == serial && Busy(other));
        }

        private void Refresh()
        {
            var manager = MaaProcessorManager.Instance;
            var processor = manager.Current;
            if (processor != displayedProcessor)
            {
                exportFeedback.IsVisible = false;
                displayedProcessor = processor;
            }

            instanceText.Text = processor == null ? "请先在主页选择实例"
                : $"当前实例 · {manager.GetInstanceName(processor.InstanceId)}";

            ScanState scan = null;
            if (processor?.ViewModel != null) scan = scans.GetValue(processor, owner => new ScanState(owner));
            if (scan?.Running == true && !processor.IsTaskRunActive)
            {
                scan.Running = false;
                scan.ReadLatestResult();
                scan.Result = scan.Item.RunState switch
                {
                    TaskRunState.Succeeded when scan.SavedScanId == scan.ExportId => "扫描完成，结果已保存。",
                    TaskRunState.Succeeded => "扫描完成。请在导出目录查看本轮结果。",
                    TaskRunState.Stopped => "扫描已停止。",
                    _ when scan.StopRequested => "扫描已停止。",
                    _ => "扫描未完成。请在主页查看当前实例的日志。"
                };
            }

            var ready = processor?.ViewModel != null && !processor.IsClosed && MaaProcessor.Interface != null;
            var busy = ready && (Busy(processor) || DeviceBusy(processor));
            start.IsEnabled = ready && !busy;
            stop.IsEnabled = scan?.Running == true && !scan.StopRequested && IsPending(scan.Item.RunState);
            copyCode.IsEnabled = scan?.ImportCode != null;
            openMake.IsEnabled = scan?.MakeUrl != null;
            resultSummary.Text = scan?.Summary ?? "当前实例暂无已保存的扫描结果。";
            resultIssues.Text = scan?.Issues;
            resultIssues.IsVisible = !string.IsNullOrEmpty(scan?.Issues);
            status.Text = scan?.Running == true
                ? scan.StopRequested ? "正在停止扫描…" : scan.Item.RunState == TaskRunState.Running
                    ? "正在扫描角色卡池…" : "正在准备扫描…"
                : !ready ? "当前实例的扫描功能尚未就绪。"
                : busy ? "当前设备正忙，请等待任务结束。"
                : scan?.Result ?? "请先进入游戏主界面或角色页。";
        }

        private static bool IsPending(TaskRunState state) =>
            state is TaskRunState.None or TaskRunState.Queued or TaskRunState.Running;

        private void StartScan()
        {
            Refresh();
            var processor = displayedProcessor;
            if (!start.IsEnabled || processor?.ViewModel == null) return;
            var scan = scans.GetValue(processor, owner => new ScanState(owner));
            scan.ExportId = Guid.NewGuid().ToString("N");
            // Scope the artifacts to this run even when another instance exports at the same time.
            scan.Item.InterfaceItem.PipelineOverride = new Dictionary<string, JToken>
            {
                ["__CharacterRosterScan"] = new JObject
                {
                    ["action"] = new JObject
                    {
                        ["param"] = new JObject
                        {
                            ["custom_action_param"] = new JObject
                            {
                                ["mode"] = "ultimate",
                                ["scan_id"] = scan.ExportId,
                                ["result_key"] = scan.ResultKey
                            }
                        }
                    }
                }
            };
            exportFeedback.IsVisible = false;
            scan.Item.RunState = TaskRunState.None;
            scan.Item.RunElapsed = TimeSpan.Zero;
            scan.Item.RunStartedAt = null;
            scan.Item.CompletedRunCount = 0;
            scan.Item.RunErrorMessage = null;
            scan.Result = null;
            scan.StopRequested = false;
            processor.Start(new List<DragItemViewModel> { scan.Item }, ignoreCheckedState: true);
            scan.Running = true;
            Refresh();
        }

        private void StopScan()
        {
            Refresh();
            var processor = displayedProcessor;
            if (!stop.IsEnabled || processor == null || !scans.TryGetValue(processor, out var scan)) return;
            scan.StopRequested = true;
            processor.ViewModel?.StopTask();
            Refresh();
        }

        private ScanState CurrentScan()
        {
            Refresh();
            return displayedProcessor != null && scans.TryGetValue(displayedProcessor, out var scan) ? scan : null;
        }

        private async System.Threading.Tasks.Task CopyImportCode()
        {
            var scan = CurrentScan();
            var code = scan?.ImportCode;
            if (code == null) return;
            string feedback;
            try
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard
                    ?? throw new InvalidOperationException("剪贴板不可用");
                await clipboard.SetTextAsync(code);
                feedback = "导入码已复制，可在 TenkaAssist 的持有角色页面粘贴。";
            }
            catch (Exception ex)
            {
                LoggerHelper.Error("无法复制角色卡池导入码", ex);
                feedback = "无法写入剪贴板，请打开导出目录复制导入码。";
            }
            if (CurrentScan() == scan && scan.ImportCode == code) ShowExportFeedback(feedback);
        }

        private void OpenTeamBuilder()
        {
            var url = CurrentScan()?.MakeUrl;
            if (url == null) return;
            try
            {
                using var process = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
                exportFeedback.IsVisible = false;
            }
            catch (Exception ex)
            {
                LoggerHelper.Error("无法打开 TenkaAssist 打桩网", ex);
                ShowExportFeedback("无法打开浏览器，请在导出目录查看打桩网链接。");
            }
        }

        private void ShowExportFeedback(string message)
        {
            exportFeedback.Text = message;
            exportFeedback.IsVisible = true;
        }

        private void OpenExports()
        {
            try
            {
                Directory.CreateDirectory(ExportDirectory);
                using var process = Process.Start(new ProcessStartInfo(ExportDirectory) { UseShellExecute = true });
                exportFeedback.IsVisible = false;
            }
            catch (Exception ex)
            {
                LoggerHelper.Error("无法打开角色卡池导出目录", ex);
                ShowExportFeedback($"无法打开导出目录 · {ExportDirectory}");
            }
        }
    }

    private sealed class ScanState
    {
        internal ScanState(MaaProcessor processor)
        {
            Item = new DragItemViewModel(new MaaInterface.MaaInterfaceTask
            {
                Name = Title,
                Entry = TkfmCharacterRosterPage.Entry
            }) { OwnerViewModel = processor.ViewModel };
            ResultKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(processor.InstanceId)))
                .ToLowerInvariant();
            ReadLatestResult();
        }

        internal DragItemViewModel Item { get; }
        internal string ResultKey { get; }
        internal bool Running { get; set; }
        internal bool StopRequested { get; set; }
        internal string Result { get; set; }
        internal string ExportId { get; set; }
        internal string ImportCode { get; private set; }
        internal Uri MakeUrl { get; private set; }
        internal string SavedScanId { get; private set; }
        internal string Summary { get; private set; }
        internal string Issues { get; private set; }

        internal void ReadLatestResult()
        {
            try
            {
                string path = Path.Combine(ExportDirectory, $"latest-{ResultKey}.json");
                if (!File.Exists(path)) return;
                var snapshot = JObject.Parse(File.ReadAllText(path));
                string scanId = (string)snapshot["scan_id"];
                if (string.IsNullOrEmpty(scanId) || scanId == SavedScanId || snapshot["cards"] is not JArray cards)
                    return;

                int position = 0;
                int exportable = 0;
                var issues = new List<string>();
                foreach (var row in cards.OfType<JObject>())
                {
                    position++;
                    string name = (string)row["name"] ?? "未读到名称";
                    if ((int?)row["id"] == null)
                    {
                        var candidates = (row["ocr_candidates"] as JArray)?.Values<string>().ToArray();
                        string names = candidates?.Length > 0 ? string.Join(" / ", candidates) : name;
                        issues.Add($"第 {position} 张 · 未确认角色 · {names}");
                    }
                    else if ((int?)row["ultimate_level"] is not (>= 1 and <= 5))
                    {
                        issues.Add($"第 {position} 张 · 未确认必杀技等级 · {name}");
                    }
                    else
                    {
                        exportable++;
                    }
                }

                string time = DateTimeOffset.TryParse((string)snapshot["scanned_at"], out var scannedAt)
                    ? $" · {scannedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}" : "";
                string code = ((string)snapshot["import_code"])?.Trim();
                Uri url = null;
                if (Uri.TryCreate((string)snapshot["make_url"], UriKind.Absolute, out var uri)
                    && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
                    && uri.Host == "inittt.github.io" && uri.AbsolutePath == "/tenkaassist/make/")
                    url = uri;

                Summary = $"最近扫描{time} · 共 {position} 张 · 可导入 {exportable} 张";
                Issues = issues.Count == 0 ? null
                    : $"有 {issues.Count} 张需要核对。导入码和打桩网仅包含已确认的卡片。\n{string.Join("\n", issues)}";
                ImportCode = string.IsNullOrEmpty(code) ? null : code;
                MakeUrl = url;
                SavedScanId = scanId;
            }
            catch (Exception ex)
            {
                LoggerHelper.Error("无法读取已保存的角色卡池结果", ex);
            }
        }
    }
}
