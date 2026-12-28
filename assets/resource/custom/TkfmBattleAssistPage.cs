using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using Avalonia.Platform.Storage;
using Newtonsoft.Json;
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

public sealed class TkfmBattleAssistPage : IMaaCustomAction
{
    private const string Key = "TKFMaa.BattleAssist.Page";
    private const string Title = "帮打";
    private const string Entry = "BattleAssistStart";
    private const string CardIcon = "M4 3H20V21H4Z M6 5V19H18V5Z M9 7L16 12L9 17Z";
    private static readonly string Root = Path.Combine(AppPaths.DataRoot, "config", "battle-axes");

    public string Name { get; set; } = "TkfmBattleAssistPage";

    public TkfmBattleAssistPage()
    {
        // The startup hook registers the axis services only for opted-in developer sessions.
        if (!OperatingSystem.IsAndroid() && AppDomain.CurrentDomain.GetData("TKFMaa.Axis.Files") is Func<string, string, string>)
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
                        PageContent = new AssistPage()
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
                LoggerHelper.Error("安装帮打导航失败", ex);
            }
        };
        timer.Start();
    }

    private static PathIcon Icon(double size) => new PathIcon
    {
        Data = Geometry.Parse(CardIcon), Width = size, Height = size
    };

    private static string AxisPath(string id)
    {
        if (id == null || !Regex.IsMatch(id, "^[a-f0-9]{32}$")) throw new InvalidDataException("无效的轴编号。");
        return Path.Combine(Root, id + ".json");
    }

    private static string SettingsPath => Path.Combine(Root, "settings.json");
    private static string IdentityPath => Path.Combine(Root, "identity.json");
    private static JObject Parse(string text) => JsonConvert.DeserializeObject<JObject>(text,
        new JsonSerializerSettings { DateParseHandling = DateParseHandling.None }) ?? throw new InvalidDataException("无效的轴数据。");
    private static JObject Read(string path) => File.Exists(path) ? Parse(File.ReadAllText(path)) : new JObject();
    private static void Write(string path, JObject data)
    {
        Directory.CreateDirectory(Root);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, data.ToString(Formatting.Indented), new UTF8Encoding(false));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static JObject Defaults() => new JObject
    {
        ["first"] = 1, ["enemies"] = 5, ["target"] = 1, ["reset"] = false,
        ["repeat"] = true, ["fallback"] = "攻攻攻攻攻"
    };
    private static JObject Blank() => new JObject
    {
        ["id"] = Guid.NewGuid().ToString("N"), ["title"] = "", ["description"] = "", ["turns"] = "", ["options"] = Defaults()
    };
    private static JObject Payload(JObject data) => new JObject
    {
        ["title"] = (string)data["title"], ["description"] = (string)data["description"] ?? "",
        ["turns"] = (string)data["turns"], ["options"] = data["options"]?.DeepClone() ?? Defaults()
    };
    private static bool Online => AppDomain.CurrentDomain.GetData("TKFMaa.Axis.Online") is true;
    private static TextBlock Note(string value, double opacity = 1) => new TextBlock
    {
        Text = value, Opacity = opacity, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
    };
    private static WrapPanel Row(params Control[] items)
    {
        var row = new WrapPanel();
        foreach (var item in items) { item.Margin = new Thickness(0, 0, 7, 6); row.Children.Add(item); }
        return row;
    }
    private static Button Btn(string label, Action action, bool accent = false)
    {
        var button = new Button { Content = label };
        if (accent) button.Classes.Add("Accent");
        button.Click += (_, _) => action();
        return button;
    }
    private static void Place(Grid grid, Control control, int row, int column = 0)
    {
        Grid.SetColumn(control, column);
        Grid.SetRow(control, row);
        grid.Children.Add(control);
    }
    private static Window Dialog(string title, Control content, double height) => new Window
    {
        Title = title, Width = 495, Height = height, MinWidth = 360, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Content = new ScrollViewer { Content = content, Padding = new Thickness(20) }, ShowInTaskbar = false
    };
    private static async Task<bool> Confirm(string message, string yes)
    {
        var body = new StackPanel { Spacing = 16 };
        var window = Dialog(Title, body, 210);
        body.Children.Add(Note(message));
        body.Children.Add(Row(Btn(yes, () => window.Close(true), true), Btn("取消", () => window.Close(false))));
        return await window.ShowDialog<bool>((Window)Instances.TopLevel);
    }

    private sealed class AssistPage : UserControl
    {
        private readonly Grid home = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        private readonly Grid split = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,3*") };
        private readonly TextBlock previewHint = Note("点选左侧的轴，查看作者、简介和每回合的指令。", 0.7);
        private readonly TextBlock remoteOptions = Note("", 0.8);
        private readonly TextBlock offline = Note("网上轴暂未开放，分享服务接入后可在这里浏览和应用。", 0.76);
        private readonly ScrollViewer detail = new ScrollViewer();
        private readonly StackPanel list = new StackPanel { Spacing = 6 };
        private readonly StackPanel editor = new StackPanel { Spacing = 9 };
        private readonly Grid work = new Grid { IsVisible = false, RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        private readonly TextBox query = new TextBox { Watermark = "名称、简介或指令", Width = 178, MaxLength = 120 };
        private readonly TextBox author = new TextBox { Watermark = "用户名", Width = 112, MaxLength = 40 };
        private readonly TextBox title = new TextBox { Watermark = "轴名称", MaxLength = 100 };
        private readonly TextBox description = new TextBox { Watermark = "简介 · 阵容、关卡和注意事项", MaxLength = 2000,
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64, MaxHeight = 140 };
        private readonly TextBox turns = new TextBox { Watermark = "2攻>3大@2>4防>1攻>5大\n43215", AcceptsReturn = true,
            MaxLength = 20000, MinHeight = 210, FontSize = 15, Padding = new Thickness(8), TextWrapping = TextWrapping.NoWrap };
        private readonly TextBlock numbers = new TextBlock { FontSize = 15, Opacity = 0.54, TextAlignment = TextAlignment.Right,
            Margin = new Thickness(0, 9, 9, 0) };
        private readonly TextBlock info = Note("", 0.75), notice = Note(""), device = Note("", 0.76), heading = Note(Title);
        private readonly TextBlock pageNumber = Note(""), count = Note("", 0.75);
        private readonly Button sort, upload, removeShare, next, previous, start, stop, download, editOptions;
        private readonly WrapPanel localActions, pager, toolbar, filters;
        private readonly Dictionary<MaaProcessor, ActiveRun> runs = new();
        private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        private JObject current = Blank(), identity = new JObject(), options = Defaults();
        private bool remote, oldest, working, dirtyOptions;
        private int page = 1;
        private string UserName => (string)identity["name"] ?? "";
        private string Token => (string)identity["token"] ?? "";
        private string Id => (string)current["id"];
        private bool Published => (bool?)current["published"] == true;
        private static string Lines(string text) => (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        private bool Dirty => !remote && (dirtyOptions || (title.Text ?? "") != (string)current["title"] ||
            Lines(description.Text) != Lines((string)current["description"]) || Lines(turns.Text) != Lines((string)current["turns"]));

        private Button Entrance(string label, string hint, string path, bool community)
        {
            var button = Command(label, () => Switch(community));
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.VerticalAlignment = VerticalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            button.Height = double.NaN;
            button.MaxHeight = double.PositiveInfinity;
            button.CornerRadius = new CornerRadius(18);
            button.Padding = new Thickness(12);
            button.Margin = new Thickness(8);
            var body = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center };
            body.Children.Add(new PathIcon { Data = Geometry.Parse(path), Width = 46, Height = 46,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(Color.Parse(community ? "#148B87" : "#7871E5")) });
            body.Children.Add(new TextBlock { Text = label, FontSize = 26, FontWeight = FontWeight.Bold,
                TextAlignment = TextAlignment.Center });
            var caption = Note(hint, 0.74);
            caption.TextAlignment = TextAlignment.Center;
            body.Children.Add(caption);
            button.Content = body;
            return button;
        }

        private void BuildHome()
        {
            var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Place(bar, new TextBlock { Text = Title, FontSize = 26, FontWeight = FontWeight.Bold }, 0);
            Place(bar, Command("帮打设置", () => Settings(false)), 0, 1);
            Place(home, bar, 0);
            var choices = new Grid { MaxWidth = 920, MaxHeight = 360, Margin = new Thickness(0, 16),
                ColumnDefinitions = new ColumnDefinitions("*,*") };
            var write = Entrance("我要写轴", "新建、导入或继续编辑我的轴",
                "M3 17.25V21H6.75L17.81 9.94L14.06 6.19Z M20.71 7.04L21.42 6.33Q22.12 5.62 21.42 4.91L19.09 2.58Q18.38 1.88 17.67 2.58L15.47 4.78L19.22 8.53Z", false);
            var browse = Entrance("我要抄作业", "浏览网上的轴，一键应用到战斗",
                "F0 M3 3H21V21H3Z M5 5H19V19H5Z M10 8L16 12L10 16Z", true);
            Place(choices, write, 0);
            Place(choices, browse, 0, 1);
            home.SizeChanged += (_, e) =>
            {
                bool vertical = e.NewSize.Width < 510 && e.NewSize.Height >= 450;
                if (vertical == (Grid.GetRow(browse) == 1)) return;
                choices.ColumnDefinitions = new ColumnDefinitions(vertical ? "*" : "*,*");
                choices.RowDefinitions = new RowDefinitions(vertical ? "*,*" : "*");
                choices.MaxHeight = vertical ? 540 : 360;
                Grid.SetColumn(browse, vertical ? 0 : 1);
                Grid.SetRow(browse, vertical ? 1 : 0);
            };
            Place(home, choices, 1);
            var tip = Note("请先手动进入战斗并关闭游戏自动战斗。帮打只负责按轴出手。", 0.72);
            tip.TextAlignment = TextAlignment.Center;
            Place(home, tip, 2);
        }

        internal AssistPage()
        {
            heading.FontSize = 24;
            heading.FontWeight = FontWeight.SemiBold;
            BuildHome();
            sort = Command("最新在前 ↓", async () =>
            {
                oldest = !oldest;
                sort.Content = oldest ? "最早在前 ↑" : "最新在前 ↓";
                await RefreshList(1);
            });
            toolbar = Row(Command("＋ 新建", NewAxis), Command("导入", Import));
            Place(work, Row(Command("← 返回", GoHome), heading, toolbar, Command("帮打设置", () => Settings(false))), 0);
            filters = Row(query, author, Command("搜索", () => RefreshList(1)), sort);
            Place(work, filters, 1);
            query.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) Execute(() => RefreshList(1)); };
            author.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) Execute(() => RefreshList(1)); };
            var left = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(0, 4, 12, 0) };
            previous = Command("上一页", () => RefreshList(page - 1));
            next = Command("下一页", () => RefreshList(page + 1));
            pager = Row(previous, pageNumber, next);
            Place(left, new ScrollViewer { Content = list }, 0);
            Place(left, pager, 1);
            Place(split, left, 0);
            editor.Margin = new Thickness(14);
            editor.Children.Add(info);
            editor.Children.Add(title);
            editor.Children.Add(description);
            editOptions = Command("轴参数", EditOptions);
            editor.Children.Add(Row(count, editOptions));
            editor.Children.Add(remoteOptions);
            var rows = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            Place(rows, numbers, 0);
            Place(rows, turns, 0, 1);
            editor.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 350,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
            turns.TextChanged += (_, _) => NumberLines();
            editor.Children.Add(Note("每行一回合 · 1攻  2大  3防  4大@2  5攻 · 空行按默认动作", 0.68));
            upload = Command("上传", Upload);
            removeShare = Command("取消分享", Withdraw);
            localActions = Row(Command("保存", SaveLocal, true), Command("复制", Duplicate), upload, removeShare,
                Command("导出 CSV", Export), Command("删除", DeleteAxis));
            download = Command("保存到我的轴", Download);
            editor.Children.Add(localActions);
            editor.Children.Add(download);
            detail.Content = new GlassCard { Content = editor, IsAnimated = false };
            previewHint.TextAlignment = offline.TextAlignment = TextAlignment.Center;
            Place(split, detail, 0, 1);
            Place(split, previewHint, 0, 1);
            Place(work, split, 2);
            Place(work, offline, 2);
            start = Command("开始帮打", StartBattle, true);
            stop = Btn("停止帮打", StopBattle);
            var root = new Grid { Margin = new Thickness(20), RowDefinitions = new RowDefinitions("*,Auto,Auto") };
            Place(root, home, 0);
            Place(root, work, 0);
            notice.Margin = new Thickness(0, 8, 0, 8);
            Place(root, notice, 1);
            Place(root, Row(start, stop, device), 2);
            Content = root;
            timer.Tick += (_, _) => UpdateRun();
            AttachedToVisualTree += (_, _) => { UpdateRun(); timer.Start(); };
            DetachedFromVisualTree += (_, _) => timer.Stop();
            try
            {
                Directory.CreateDirectory(Root);
                identity = Read(IdentityPath);
            }
            catch (Exception ex) { notice.Text = ex.Message; }
            start.IsVisible = stop.IsVisible = device.IsVisible = false;
        }

        private Button Command(string label, Func<Task> action, bool accent = false) => Btn(label, () => Execute(action), accent);
        private async void Execute(Func<Task> action)
        {
            if (working) return;
            working = true;
            home.IsEnabled = work.IsEnabled = start.IsEnabled = false;
            notice.Text = "";
            try { await action(); }
            catch (Exception ex) { notice.Text = ex.GetBaseException().Message; }
            finally { home.IsEnabled = work.IsEnabled = true; working = false; UpdateRun(); }
        }

        private void NumberLines()
        {
            int length = Lines(turns.Text).Count(c => c == '\n') + 1;
            int first = (int?)options["first"] ?? 1;
            numbers.Text = string.Join("\n", Enumerable.Range(first, length));
            count.Text = $"回合轴 · {length} 行 · {options["enemies"]} 敌人 · 起点 @{options["target"]}";
        }

        private static DateTimeOffset Updated(JObject item) => DateTimeOffset.TryParse((string)item["updated"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
            ? date : DateTimeOffset.MinValue;
        private string Owner(JObject item) => (string)item["author"] ?? (UserName.Length == 0 ? "我" : UserName);
        private string State(JObject item) => remote ? $"下载 {item["downloads"]}" : (bool?)item["published"] != true
            ? "仅本地" : (bool?)item["changed"] == true ? "修改待上传" : "已上传";

        private void ShowAxis(JObject item)
        {
            current = item;
            options = (JObject)(item["options"]?.DeepClone() ?? Defaults());
            dirtyOptions = false;
            title.Text = (string)item["title"] ?? "";
            description.Text = (string)item["description"] ?? "";
            turns.Text = (string)item["turns"] ?? "";
            title.IsReadOnly = description.IsReadOnly = turns.IsReadOnly = remote;
            info.Text = remote ? $"{Owner(item)} · {State(item)} · 只读预览" :
                (item["author"] == null ? "我的轴" : $"原作者 · {Owner(item)}") + "  /  " + State(item);
            upload.Content = Published ? "更新分享" : "上传";
            removeShare.IsVisible = Published;
            upload.IsEnabled = removeShare.IsEnabled = Online;
            if (!Online) ToolTip.SetTip(upload, "分享服务尚未配置");
            localActions.IsVisible = editOptions.IsVisible = toolbar.IsVisible = !remote;
            heading.Text = remote ? "网上的轴" : "我的轴";
            start.Content = remote ? "一键应用" : "开始帮打";
            offline.IsVisible = remote && !Online;
            filters.IsVisible = split.IsVisible = !offline.IsVisible;
            pager.IsVisible = download.IsVisible = remote && Online;
            previewHint.IsVisible = remote && item["author"] == null;
            detail.IsVisible = !previewHint.IsVisible;
            detail.Offset = default;
            description.Watermark = remote ? "作者未填写简介" : "简介 · 阵容、关卡和注意事项";
            remoteOptions.IsVisible = remote;
            if (remote)
                remoteOptions.Text = $"默认动作 {options["fallback"]}  ·  " +
                    ((bool)options["reset"] ? "每回合重置目标" : "保留目标") + "  ·  " +
                    ((bool)options["repeat"] ? "末行循环" : "末行后用默认动作");
            HighlightSelection();
            NumberLines();
        }

        private IEnumerable<JObject> LocalItems()
        {
            var items = new List<JObject>();
            foreach (var path in Directory.EnumerateFiles(Root, "*.json"))
            {
                string key = Path.GetFileNameWithoutExtension(path);
                if (!Regex.IsMatch(key, "^[0-9a-f]{32}$")) continue;
                try
                {
                    var item = Read(path);
                    if ((string)item["id"] == key && item["turns"] != null) items.Add(item);
                }
                catch (Exception) { notice.Text = "有本地轴无法读取，原文件已保留。"; }
            }
            return oldest ? items.OrderBy(Updated) : items.OrderByDescending(Updated);
        }

        private async Task RefreshList(int number)
        {
            string q = (query.Text ?? "").Trim(), who = (author.Text ?? "").Trim();
            IEnumerable<JObject> results;
            if (remote)
            {
                ShowAxis(Blank());
                if (!Online) return;
                var response = await Api("GET", $"axes?page={number}&oldest={(oldest ? "true" : "false")}" +
                    $"&author={Uri.EscapeDataString(who)}&q={Uri.EscapeDataString(q)}");
                results = response["items"].OfType<JObject>();
                page = number;
                pageNumber.Text = $"第 {page} 页";
                previous.IsEnabled = page > 1;
                next.IsEnabled = (bool)response["more"];
            }
            else
            {
                results = LocalItems().Where(item => Owner(item).Contains(who, StringComparison.OrdinalIgnoreCase) &&
                    new[] { "title", "description", "turns" }.Any(key => ((string)item[key] ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)));
            }
            list.Children.Clear();
            foreach (var item in results)
            {
                var body = new StackPanel { Spacing = 4 };
                var caption = Note((string)item["title"]);
                caption.FontWeight = FontWeight.SemiBold;
                body.Children.Add(caption);
                int length = (int?)item["count"] ?? Lines((string)item["turns"]).Split('\n').Length;
                body.Children.Add(Note($"{Owner(item)} · {length} 回合", 0.8));
                body.Children.Add(Note($"{Updated(item).ToLocalTime():yyyy-MM-dd HH:mm} · {State(item)}", 0.7));
                var select = Command("", async () =>
                {
                    if (!await CanLeave()) return;
                    if (!remote) { ShowAxis(item); return; }
                    ShowAxis(Blank());
                    string key = (string)item["id"];
                    if (!Regex.IsMatch(key ?? "", "^[a-f0-9]{32}$")) throw new InvalidDataException("网上轴编号无效。");
                    var data = await Api("GET", "axes/" + key);
                    ValidatePreview(data, key);
                    ShowAxis(data);
                });
                select.Content = body;
                select.HorizontalAlignment = HorizontalAlignment.Stretch;
                select.HorizontalContentAlignment = HorizontalAlignment.Left;
                select.Tag = (string)item["id"];
                list.Children.Add(select);
            }
            if (list.Children.Count == 0) list.Children.Add(Note(remote || q != "" || who != "" ? "没有匹配的轴。" : "还没有轴。在右侧写入指令，或导入已有攻略。", 0.72));
            HighlightSelection();
        }

        private void HighlightSelection()
        {
            foreach (var button in list.Children.OfType<Button>())
            {
                button.Classes.Remove("Accent");
                if ((string)button.Tag == Id) button.Classes.Add("Accent");
            }
        }

        private Task<bool> CanLeave() => Dirty ? Confirm("当前轴有未保存的修改，放弃这些修改吗？", "放弃修改") : Task.FromResult(true);
        private async Task GoHome()
        {
            if (!await CanLeave()) return;
            work.IsVisible = false;
            home.IsVisible = true;
            list.Children.Clear();
        }

        private async Task Switch(bool community)
        {
            remote = community;
            work.IsVisible = true;
            home.IsVisible = false;
            query.Text = author.Text = "";
            list.Children.Clear();
            if (!remote) ShowAxis(LocalItems().FirstOrDefault() ?? Blank());
            await RefreshList(1);
        }

        private async Task NewAxis()
        {
            if (await CanLeave()) { ShowAxis(Blank()); title.Focus(); }
        }

        private static void ValidateOptions(JObject config)
        {
            int first = (int)config["first"], enemies = (int)config["enemies"], target = (int)config["target"];
            if (first < 1 || first > 99 || enemies < 1 || enemies > 5 || target < 1 || target > enemies ||
                !Regex.IsMatch((string)config["fallback"] ?? "", "^[攻大防]{5}$"))
                throw new InvalidDataException("起始回合需为 1–99，敌人数为 1–5，目标不能超过敌人数。请填五个默认动作，如 攻攻攻攻攻。");
        }

        private JObject Draft()
        {
            var data = (JObject)current.DeepClone();
            data["title"] = (title.Text ?? "").Trim();
            data["description"] = Lines(description.Text);
            data["turns"] = Lines(turns.Text).TrimEnd();
            data["options"] = options.DeepClone();
            return data;
        }

        private async Task SaveLocal()
        {
            if (remote) throw new InvalidOperationException("请先保存到我的轴。");
            var data = Draft();
            if (string.IsNullOrWhiteSpace((string)data["title"]) || string.IsNullOrWhiteSpace((string)data["turns"]))
                throw new InvalidDataException("请填写轴名称和回合指令。");
            ValidateOptions(options);
            if (Dirty || current["updated"] == null)
            {
                data["updated"] = DateTimeOffset.UtcNow.ToString("O");
                if (Published) data["changed"] = true;
                Write(AxisPath(Id), data);
                ShowAxis(data);
            }
            await RefreshList(1);
            notice.Text = Published && (bool?)current["changed"] == true ? "已保存到本机。点击更新分享后他人才能看到修改。" : "已保存到本机。";
        }

        private async Task CreateCopy(JObject source, bool suffix)
        {
            var copy = Payload(source);
            if (suffix)
            {
                var name = (string)copy["title"];
                copy["title"] = name.Substring(0, Math.Min(name.Length, 95)) + " · 副本";
            }
            if (source["author"] != null) copy["author"] = (string)source["author"];
            copy["id"] = Guid.NewGuid().ToString("N");
            ValidateOptions((JObject)copy["options"]);
            remote = false;
            query.Text = author.Text = "";
            ShowAxis(copy);
            await SaveLocal();
        }
        private Task Duplicate() => CreateCopy(Draft(), true);
        private async Task DeleteAxis()
        {
            if (Published) throw new InvalidOperationException("请先取消分享，再删除本地轴。");
            if (runs.Values.Any(run => run.Id == Id)) throw new InvalidOperationException("请在帮打结束后删除此轴。");
            if (!await Confirm($"确定删除「{title.Text}」？本地文件将被删除。", "删除")) return;
            File.Delete(AxisPath(Id));
            ShowAxis(LocalItems().FirstOrDefault() ?? Blank());
            await RefreshList(1);
        }

        private static Func<string, string, string> Files => AppDomain.CurrentDomain.GetData("TKFMaa.Axis.Files")
            as Func<string, string, string> ?? throw new InvalidOperationException("请更新桌面启动组件。");
        private async Task Import()
        {
            if (!await CanLeave()) return;
            var files = await Instances.TopLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "导入到我的轴", AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType("战斗轴") { Patterns = new[] { "*.csv", "*.xlsx", "*.txt" } } }
            });
            var file = files.FirstOrDefault();
            if (file == null || !file.Path.IsFile) return;
            var source = Parse(await Task.Run(() => Files(file.Path.LocalPath, "")));
            await CreateCopy(source, false);
            notice.Text = "已作为新轴导入。";
        }
        private async Task Export()
        {
            var data = Draft();
            if (string.IsNullOrWhiteSpace((string)data["turns"])) throw new InvalidDataException("请先填写指令。");
            var file = await Instances.TopLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出轴", SuggestedFileName = "TKFMaa-帮打.csv", DefaultExtension = "csv", ShowOverwritePrompt = true,
                FileTypeChoices = new[] { new FilePickerFileType("CSV 文件") { Patterns = new[] { "*.csv" } } }
            });
            if (file == null || !file.Path.IsFile) return;
            await Task.Run(() => Files(file.Path.LocalPath, Payload(data).ToString(Formatting.None)));
            notice.Text = "已导出 CSV。";
        }

        private async Task<JObject> Api(string verb, string route, JObject body = null, string key = null)
        {
            var request = AppDomain.CurrentDomain.GetData("TKFMaa.Axis.Request") as Func<string, string, string, string, Task<string>>;
            if (request == null || !Online) throw new InvalidOperationException("分享服务尚未配置。");
            string response = await request(verb, route, key ?? Token, body?.ToString(Formatting.None) ?? "");
            return Parse(response);
        }
        private async Task Upload()
        {
            await SaveLocal();
            if (string.IsNullOrWhiteSpace(UserName) && !await Settings(true)) return;
            if (!Published && !await Confirm($"以「{UserName}」公开这份轴的名称、简介、指令和轴参数？其他人可以下载副本。", "上传")) return;
            if (Token.Length == 0)
            {
                string key = ((Func<string>)AppDomain.CurrentDomain.GetData("TKFMaa.Axis.NewKey"))();
                await Api("POST", "users", new JObject { ["name"] = UserName }, key);
                identity["token"] = key;
                Write(IdentityPath, identity);
            }
            await Api("PUT", "axes/" + Id, Payload(current));
            current["published"] = true;
            current["changed"] = false;
            Write(AxisPath(Id), current);
            ShowAxis(current);
            await RefreshList(1);
            notice.Text = "已分享。后续本地修改需要再次上传。";
        }
        private async Task Withdraw()
        {
            if (!await Confirm("撤下后其他人将无法继续下载，已有副本会保留。", "取消分享")) return;
            await Api("DELETE", "axes/" + Id);
            current.Remove("published");
            current.Remove("changed");
            Write(AxisPath(Id), current);
            removeShare.IsVisible = false;
            upload.Content = "上传";
            info.Text = "我的轴 · 仅本地";
            await RefreshList(1);
            notice.Text = "已取消分享，本地轴保留。";
        }
        private static void ValidatePreview(JObject data, string key)
        {
            if ((string)data["id"] != key || string.IsNullOrWhiteSpace((string)data["author"]) ||
                string.IsNullOrWhiteSpace((string)data["title"]) || ((string)data["title"]).Length > 100 ||
                ((string)data["description"] ?? "").Length > 2000 || string.IsNullOrWhiteSpace((string)data["turns"]) ||
                ((string)data["turns"]).Length > 20000 || data["options"] is not JObject config ||
                config["repeat"]?.Type != JTokenType.Boolean || config["reset"]?.Type != JTokenType.Boolean)
                throw new InvalidDataException("这份网上轴的数据不完整，请选择其他轴。");
            ValidateOptions(config);
        }

        private async Task<JObject> DownloadPreview()
        {
            if (!remote || !Online || current["author"] == null) throw new InvalidOperationException("请先选择网上的轴。");
            var data = await Api("GET", "axes/" + Id + "/download");
            ValidatePreview(data, Id);
            if (!JToken.DeepEquals(Payload(data), Payload(current)))
            {
                ShowAxis(data);
                throw new InvalidOperationException("作者刚刚更新了这份轴。预览已刷新，请确认内容后再操作。");
            }
            return data;
        }

        private async Task Download()
        {
            var data = await DownloadPreview();
            await CreateCopy(data, false);
            notice.Text = "已下载为本地副本，修改不会影响原作者。";
        }

        private static TextBox Field(StackPanel body, string label, string text, int max = 16)
        {
            var input = new TextBox { Text = text, MaxLength = max, Width = 165 };
            body.Children.Add(Row(input, Note(label)));
            return input;
        }
        private static CheckBox Check(StackPanel body, string label, bool value)
        {
            var input = new CheckBox { Content = label, IsChecked = value };
            body.Children.Add(input);
            return input;
        }
        private async Task EditOptions()
        {
            var body = new StackPanel { Spacing = 8 };
            var window = Dialog("轴参数", body, 510);
            body.Children.Add(Note("参数随轴保存、导出和分享。", 0.72));
            var first = Field(body, "第一行对应回合", (string)options["first"]);
            var enemies = Field(body, "敌人数量（1–5）", (string)options["enemies"]);
            var target = Field(body, "初始攻击目标", (string)options["target"]);
            var fallback = Field(body, "默认动作（按卡位填写攻、大、防）", (string)options["fallback"], 5);
            var reset = Check(body, "每回合重置攻击目标", (bool)options["reset"]);
            var repeat = Check(body, "超过轴长度后重复最后一行，否则使用默认动作", (bool)options["repeat"]);
            var error = Note("");
            body.Children.Add(error);
            body.Children.Add(Row(Btn("应用", () =>
            {
                try
                {
                    var data = new JObject
                    {
                        ["first"] = int.Parse(first.Text), ["enemies"] = int.Parse(enemies.Text),
                        ["target"] = int.Parse(target.Text), ["fallback"] = fallback.Text,
                        ["reset"] = reset.IsChecked == true, ["repeat"] = repeat.IsChecked == true
                    };
                    ValidateOptions(data);
                    options = data;
                    dirtyOptions = !JToken.DeepEquals(data, current["options"]);
                    NumberLines();
                    window.Close();
                }
                catch (Exception ex) { error.Text = ex.Message; }
            }, true), Btn("取消", () => window.Close())));
            await window.ShowDialog((Window)Instances.TopLevel);
        }

        private async Task<bool> Settings(bool prompt)
        {
            var body = new StackPanel { Spacing = 8 };
            var window = Dialog(prompt ? "首次上传 · 设置角色名" : "帮打设置", body, prompt ? 255 : 690);
            var name = Field(body, "角色名（公开显示，可重名）", UserName, 40);
            var settings = Read(SettingsPath);
            var values = new Dictionary<string, TextBox>();
            var flags = new Dictionary<string, CheckBox>();
            if (!prompt)
            {
                body.Children.Add(Note(Online ? "服务器已配置。身份备份可用于在新电脑上管理分享。" : "分享服务尚未配置，本地功能可用。", 0.72));
                var backup = Btn("备份分享身份", async () =>
                {
                    try { await BackupIdentity(window); }
                    catch (Exception ex) { notice.Text = ex.Message; }
                });
                backup.IsEnabled = Token.Length > 0;
                var restore = Btn("恢复分享身份", async () =>
                {
                    try { if (await RestoreIdentity(window)) window.Close(true); }
                    catch (Exception ex) { notice.Text = ex.Message; }
                });
                restore.IsEnabled = Online && Token.Length == 0;
                var recover = Btn("找回公开轴", async () =>
                {
                    try { await RecoverPublished(); window.Close(true); }
                    catch (Exception ex) { notice.Text = ex.Message; }
                });
                recover.IsEnabled = Online && Token.Length > 0;
                body.Children.Add(Row(backup, restore, recover));
                body.Children.Add(Note("以下设置只在本机生效，下次启动帮打时读取。时间单位为秒。", 0.74));
                flags["exitDeath"] = Check(body, "任一角色阵亡时退出", (bool?)settings["exitDeath"] ?? false);
                flags["counter"] = Check(body, "内部计数模式（仍检查战斗画面，按时间推进回合）", (bool?)settings["counter"] ?? false);
                flags["debug"] = Check(body, "保存回合截图到本机 debug/battle-assist", (bool?)settings["debug"] ?? false);
                void Add(string key, string label, string initial) => values[key] = Field(body, label, (string)settings[key] ?? initial);
                Add("settle", "新回合等待", "1");
                Add("retry", "整回合重试超时", "30");
                Add("lost", "战斗信息消失超时", "10");
                Add("gap", "角色出手间隔", "0.2");
                Add("switchGap", "切目标点击间隔", "0.2");
                Add("switchSettle", "切换后等待", "0.2");
                Add("drag", "拖动时长", "0.5");
                Add("distance", "拖动距离（像素）", "154");
                Add("interval", "回合识别间隔", "1");
                Add("deathInterval", "阵亡识别间隔", "1");
                Add("poll", "轮询间隔", "0.2");
                body.Children.Add(Note("点击坐标 · 720 × 1280，格式为 x,y", 0.74));
                string[] points = { "115,1062", "223,1011", "353,960", "468,947", "590,896", "360,640", "122,640" };
                for (int i = 0; i < points.Length; i++)
                    Add("pos" + i, i < 5 ? $"角色 {i + 1}" : i == 5 ? "下一个敌人" : "上一个敌人", points[i]);
            }
            var error = Note("");
            body.Children.Add(error);
            var save = Btn("保存", async () =>
            {
                body.IsEnabled = false;
                try
                {
                    string value = (name.Text ?? "").Trim();
                    if (value.Length == 0 && (prompt || Token.Length != 0)) throw new InvalidDataException("请填写角色名。");
                    foreach (var pair in values)
                    {
                        var raw = (pair.Value.Text ?? "").Trim();
                        if (pair.Key.StartsWith("pos"))
                        {
                            var xy = raw.Replace('，', ',').Split(',');
                            if (xy.Length != 2 || !int.TryParse(xy[0], out int x) || !int.TryParse(xy[1], out int y)
                                || x < 0 || y < 0 || x >= 720 || y >= 1280) throw new InvalidDataException("请填写画面内的 x,y 坐标。");
                            settings[pair.Key] = $"{x},{y}";
                        }
                        else if (pair.Key == "distance")
                        {
                            if (!int.TryParse(raw, out int pixels) || pixels <= 0 || pixels >= 1280)
                                throw new InvalidDataException("拖动距离应为 1–1279 像素。");
                            settings[pair.Key] = pixels;
                        }
                        else
                        {
                            double min = pair.Key switch { "retry" or "lost" => 1, "interval" or "deathInterval" => 0.2,
                                "poll" or "drag" => 0.05, _ => 0 };
                            if (!double.TryParse(raw, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var time)
                                || !double.IsFinite(time) || time < min || time > 600)
                                throw new InvalidDataException($"时间需在 {min}–600 秒范围内，小数请使用英文句点。");
                            settings[pair.Key] = raw;
                        }
                    }
                    foreach (var flag in flags) settings[flag.Key] = flag.Value.IsChecked == true;
                    if (Token.Length > 0 && value != UserName) await Api("PATCH", "users/me", new JObject { ["name"] = value });
                    identity["name"] = value;
                    Write(IdentityPath, identity);
                    if (!prompt) Write(SettingsPath, settings);
                    window.Close(true);
                }
                catch (Exception ex) { error.Text = ex.GetBaseException().Message; }
                finally { body.IsEnabled = true; }
            }, true);
            body.Children.Add(Row(save, Btn("取消", () => window.Close(false))));
            bool saved = await window.ShowDialog<bool>((Window)Instances.TopLevel);
            if (saved && work.IsVisible && !remote) await RefreshList(1);
            return saved;
        }
        private async Task BackupIdentity(Window owner)
        {
            var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "含身份密钥，请勿分享给他人", SuggestedFileName = "TKFMaa-私人身份.key", DefaultExtension = "key",
                ShowOverwritePrompt = true
            });
            if (file == null || !file.Path.IsFile) return;
            if (!file.Path.LocalPath.EndsWith(".key", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("请保存为 .key 文件。");
            File.WriteAllText(file.Path.LocalPath, Token);
            notice.Text = "已备份身份密钥，请妥善保管。";
        }
        private async Task<bool> RestoreIdentity(Window owner)
        {
            var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "恢复分享身份", FileTypeFilter = new[] { new FilePickerFileType("身份密钥") { Patterns = new[] { "*.key" } } }
            });
            var file = files.FirstOrDefault();
            if (file == null || !file.Path.IsFile) return false;
            if (new FileInfo(file.Path.LocalPath).Length > 128) throw new InvalidDataException("身份密钥格式不正确。");
            var key = File.ReadAllText(file.Path.LocalPath).Trim();
            if (!Regex.IsMatch(key, "^[0-9a-f]{64}$")) throw new InvalidDataException("身份密钥格式不正确。");
            var profile = await Api("GET", "users/me", null, key);
            identity = new JObject { ["name"] = (string)profile["name"], ["token"] = key };
            Write(IdentityPath, identity);
            await RecoverPublished();
            return true;
        }
        private async Task RecoverPublished()
        {
            int restored = 0;
            for (int index = 1; ; index++)
            {
                var result = await Api("GET", "axes?mine=true&page=" + index);
                foreach (var row in result["items"].OfType<JObject>())
                {
                    string key = (string)row["id"];
                    var path = AxisPath(key);
                    if (File.Exists(path)) continue;
                    var item = await Api("GET", "axes/" + key);
                    item.Remove("author");
                    item["published"] = true;
                    Write(path, item);
                    restored++;
                }
                if ((bool?)result["more"] != true) break;
            }
            notice.Text = $"已恢复 {restored} 份公开轴，已有本地文件保持不变。";
        }

        private sealed class ActiveRun
        {
            internal string Id, Name;
            internal DragItemViewModel Item;
            internal bool Stopping;
        }
        private static bool Busy(MaaProcessor p) => p.IsTaskRunActive || p.IsConnecting || p.ViewModel?.IsRunning == true
            || p.ViewModel?.ToggleEnable == false || p.TaskQueue.Count > 0 || p.MaaTasker?.IsRunning == true;
        private static bool Available(MaaProcessor p)
        {
            if (p?.ViewModel == null || p.IsClosed || MaaProcessor.Interface == null || Busy(p)) return false;
            string serial = p.Config.AdbDevice?.AdbSerial;
            return string.IsNullOrWhiteSpace(serial) || !MaaProcessor.Processors.ToArray().Any(other => other != p &&
                other.Config.AdbDevice?.AdbSerial == serial && Busy(other));
        }
        private void UpdateRun()
        {
            var manager = MaaProcessorManager.Instance;
            var p = manager.Current;
            foreach (var pair in runs.ToArray())
            {
                if (pair.Key.IsTaskRunActive) continue;
                runs.Remove(pair.Key);
                if (pair.Key == p)
                    notice.Text = pair.Value.Stopping || pair.Value.Item.RunState == TaskRunState.Stopped ? "帮打已停止。" :
                        pair.Value.Item.RunState == TaskRunState.Succeeded ? "帮打任务结束。" : "帮打未完成。请确认已进入战斗，详情见主页日志。";
            }
            ActiveRun run = null;
            if (p != null) runs.TryGetValue(p, out run);
            bool available = run == null && Available(p);
            start.IsVisible = work.IsVisible && (!remote || (Online && current["author"] != null));
            start.IsEnabled = !working && start.IsVisible && available;
            stop.IsVisible = run != null;
            device.IsVisible = run != null || start.IsVisible;
            stop.IsEnabled = run != null && !run.Stopping && run.Item.RunState is TaskRunState.None or TaskRunState.Queued or TaskRunState.Running;
            device.Text = p == null ? "请在主页选择实例" : manager.GetInstanceName(p.InstanceId) + " · " +
                (run != null ? run.Stopping ? "正在停止…" : $"正在帮打「{run.Name}」" : !available ? "设备忙或未就绪" :
                    "请先进入战斗并关闭游戏自动战斗");
        }
        private async Task StartBattle()
        {
            var p = MaaProcessorManager.Instance.Current;
            if (!work.IsVisible || !Available(p) || runs.ContainsKey(p))
                throw new InvalidOperationException("当前实例不可用或设备正忙。");
            JObject parameter;
            if (remote)
            {
                var data = await DownloadPreview();
                // Run the reviewed instructions in memory. Never resolve a server ID as a local file.
                parameter = new JObject { ["preview"] = new JObject
                {
                    ["turns"] = (string)data["turns"], ["options"] = data["options"].DeepClone()
                } };
            }
            else
            {
                await SaveLocal();
                parameter = new JObject { ["id"] = Id };
            }
            if (p != MaaProcessorManager.Instance.Current || !Available(p) || runs.ContainsKey(p))
                throw new InvalidOperationException("当前实例不可用或设备正忙。");
            var item = new DragItemViewModel(new MaaInterface.MaaInterfaceTask
            {
                Name = Title, Entry = TkfmBattleAssistPage.Entry
            }) { OwnerViewModel = p.ViewModel };
            item.InterfaceItem.PipelineOverride = new Dictionary<string, JToken>
            {
                [TkfmBattleAssistPage.Entry] = new JObject
                {
                    ["action"] = new JObject { ["param"] = new JObject { ["custom_action_param"] = parameter } }
                }
            };
            p.Start(new List<DragItemViewModel> { item }, ignoreCheckedState: true);
            runs[p] = new ActiveRun { Id = remote ? null : Id, Name = title.Text, Item = item };
            notice.Text = "";
        }
        private void StopBattle()
        {
            var p = MaaProcessorManager.Instance.Current;
            if (p == null || !runs.TryGetValue(p, out var run) || run.Stopping || !p.IsTaskRunActive) return;
            run.Stopping = true;
            p.ViewModel?.StopTask();
            UpdateRun();
        }
    }
}
