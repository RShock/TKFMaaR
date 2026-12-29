using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MaaFramework.Binding;
using MaaFramework.Binding.Buffers;
using MaaFramework.Binding.Custom;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;

public sealed class TkfmStaminaPotionExpiry : IMaaCustomAction
{
    public string Name { get; set; } = "TkfmStaminaPotionExpiry";

    public TkfmStaminaPotionExpiry()
    {
        Dispatcher.UIThread.Post(() =>
        {
            const string key = "TKFMaa.StaminaPotionExpiry.Service";
            (AppDomain.CurrentDomain.GetData(key) as IDisposable)?.Dispose();
            AppDomain.CurrentDomain.SetData(key, new TkfmStaminaPotionExpiryService());
        });
    }

    public bool Run<T>(T context, in RunArgs args, in RunResults results) where T : IMaaContext => true;
}

internal sealed class TkfmStaminaPotionExpiryService : IDisposable
{
    private const string RecognitionParameters = """
        {"all_of":["__TkfmStaminaPotionExpiryRedBanner","__TkfmStaminaPotionExpiryHourGlyph"]}
        """;
    private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly Dictionary<MaaProcessor, EventHandler<ObservableQueue<MFATask>.CountChangedEventArgs>> handlers =
        new Dictionary<MaaProcessor, EventHandler<ObservableQueue<MFATask>.CountChangedEventArgs>>();
    private readonly ConditionalWeakTable<MFATask, object> wrapped = new ConditionalWeakTable<MFATask, object>();
    private readonly List<(MaaProcessor Processor, DragItemViewModel Item, long RunId)> pending =
        new List<(MaaProcessor, DragItemViewModel, long)>();
    private readonly Dictionary<string, string> notifiedInstances = new();
    private Window? notice;
    private TextBlock? instanceList;
    private volatile bool disposed;

    internal TkfmStaminaPotionExpiryService()
    {
        MaaProcessor.Processors.CollectionChanged += OnProcessorsChanged;
        OnProcessorsChanged(null, null);
        timer.Tick += FlushWarnings;
        timer.Start();
    }

    private void OnProcessorsChanged(object? sender, NotifyCollectionChangedEventArgs? args)
    {
        foreach (var processor in handlers.Keys.Where(processor => !MaaProcessor.Processors.Contains(processor)).ToArray())
        {
            processor.TaskQueue.CountChanged -= handlers[processor];
            handlers.Remove(processor);
            pending.RemoveAll(warning => ReferenceEquals(warning.Processor, processor));
        }
        foreach (var processor in MaaProcessor.Processors)
        {
            if (handlers.ContainsKey(processor)) continue;
            EventHandler<ObservableQueue<MFATask>.CountChangedEventArgs> handler = (_, change) =>
            {
                if (!disposed && change.NewValue > change.OldValue) WrapQueuedTasks(processor);
            };
            handlers.Add(processor, handler);
            processor.TaskQueue.CountChanged += handler;
            WrapQueuedTasks(processor);
        }
    }

    private void WrapQueuedTasks(MaaProcessor processor)
    {
        // CountChanged fires inside the queue's reentrant lock. Any lets us inspect the
        // queued objects in place without adding work to the queue or changing its order.
        processor.TaskQueue.Any(task =>
        {
            if (task.SourceItem is { IsResourceOptionItem: false } item && task.RunId > 0
                && task.MaaAction is { } original && wrapped.TryAdd(task, new object()))
            {
                var checkedForExpiry = false;
                var runId = task.RunId;
                task.MaaAction = async () =>
                {
                    if (!checkedForExpiry && !disposed && processor.CancellationTokenSource?.IsCancellationRequested != true
                        && !processor.TaskQueue.Any(queued => queued.RunId == runId && queued.SourceItem != null))
                    {
                        checkedForExpiry = true;
                        if (await Task.Run(() => RecognizeExpiry(processor)))
                            RememberAfterTask(processor, item, runId);
                    }
                    return await original();
                };
            }
            return false;
        });
    }

    private static bool RecognizeExpiry(MaaProcessor processor)
    {
        try
        {
            var tasker = processor.MaaTasker;
            var controller = tasker?.Controller;
            if (tasker == null || controller == null || processor.CancellationTokenSource?.IsCancellationRequested == true)
                return false;
            using var image = new MaaImageBuffer();
            if (controller.Screencap().Wait() != MaaJobStatus.Succeeded || !controller.GetCachedImage(image)
                || processor.CancellationTokenSource?.IsCancellationRequested == true)
                return false;
            var job = tasker.AppendRecognition("And", RecognitionParameters, image);
            if (job.Wait() != MaaJobStatus.Succeeded
                || !tasker.GetTaskDetail(job.Id, out _, out var nodeIds, out _)) return false;
            // Recognition jobs can succeed even when no visual match is found.
            return nodeIds.Any(id => tasker.GetNodeDetail(id, out _, out _, out _, out var hit) && hit);
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning("TKFMaa 体力药水提醒识别失败：" + ex.Message);
            return false;
        }
    }

    private void RememberAfterTask(MaaProcessor processor, DragItemViewModel item, long runId)
    {
        if (disposed) return;
        PropertyChangedEventHandler? onStateChanged = null;
        onStateChanged = (_, args) =>
        {
            if (args.PropertyName != nameof(DragItemViewModel.RunState) || item.RunState == TaskRunState.Running)
                return;
            item.PropertyChanged -= onStateChanged;
            if (disposed || item.RunId != runId
                || item.RunState is not (TaskRunState.Succeeded or TaskRunState.Failed)) return;
            // RunState may change on the worker. The timer, instance list and window live on the UI thread.
            Dispatcher.UIThread.Post(() =>
            {
                if (!disposed && handlers.ContainsKey(processor)) pending.Add((processor, item, runId));
            });
        };
        item.PropertyChanged += onStateChanged;
    }

    private void FlushWarnings(object? sender, EventArgs args)
    {
        if (notice == null && pending.Count == 0) return;
        bool muted = AppDomain.CurrentDomain.GetData("TKFMaa.Popups.Disabled.v1") is true;
        if (muted) notice?.Close();
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            var warning = pending[i];
            if (warning.Processor.IsTaskRunActive && warning.Item.RunId == warning.RunId) continue;
            pending.RemoveAt(i);
            warning.Processor.AddLog("体力药水即将过期，请自行处理！", Brushes.Red, changeColor: false);
            if (muted || OperatingSystem.IsAndroid()) continue;
            try { ShowWarning(warning.Processor.InstanceId); }
            catch (Exception ex) { LoggerHelper.Warning("TKFMaa 体力药水提醒弹窗未能显示：" + ex.Message); }
        }
    }

    private void ShowWarning(string instanceId)
    {
        string name = MaaProcessorManager.Instance.GetInstanceName(instanceId);
        notifiedInstances[instanceId] = string.IsNullOrWhiteSpace(name) ? instanceId : name;
        string names = "涉及实例：" + string.Join("、", notifiedInstances.Values);
        if (notice != null && instanceList != null)
        {
            instanceList.Text = names;
            if (notice.WindowState == WindowState.Minimized) notice.WindowState = WindowState.Normal;
            return;
        }

        var instances = new TextBlock { Text = names, TextWrapping = TextWrapping.Wrap, FontSize = 14 };
        var done = new Button { Content = "本次不再提醒", Padding = new Thickness(12, 8) };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10, Children = { done }
        };
        if (AppDomain.CurrentDomain.GetData("TKFMaa.Popups.CreateMuteButton.v1") is Func<Button> createMute)
            actions.Children.Insert(0, createMute());
        var window = new Window
        {
            Title = "TKFMaa · 体力药水提醒", Width = 420, SizeToContent = SizeToContent.Height,
            CanResize = false, ShowInTaskbar = false, Topmost = true, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new StackPanel
            {
                Margin = new Thickness(24, 20), Spacing = 14,
                Children =
                {
                    new TextBlock
                    {
                        Text = "体力药水即将过期！", Foreground = Brushes.OrangeRed,
                        FontSize = 23, FontWeight = FontWeight.Bold
                    },
                    new ScrollViewer { MaxHeight = 140, Content = instances },
                    new TextBlock
                    {
                        Text = "请及时前往游戏查看剩余时间，手动使用即将过期的药水。",
                        TextWrapping = TextWrapping.Wrap, FontSize = 15
                    },
                    actions
                }
            }
        };
        done.Click += (_, _) => window.Close();
        window.Closed += (_, _) =>
        {
            if (!ReferenceEquals(notice, window)) return;
            notice = null;
            instanceList = null;
            notifiedInstances.Clear();
        };
        // An advisory is not a failure pause. Never block a queue or steal keyboard focus.
        window.Show();
        notice = window;
        instanceList = instances;
    }

    public void Dispose()
    {
        disposed = true;
        timer.Stop();
        timer.Tick -= FlushWarnings;
        MaaProcessor.Processors.CollectionChanged -= OnProcessorsChanged;
        foreach (var (processor, handler) in handlers) processor.TaskQueue.CountChanged -= handler;
        handlers.Clear();
        pending.Clear();
        notice?.Close();
        notifiedInstances.Clear();
    }
}
