using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MaaFramework.Binding;
using MaaFramework.Binding.Custom;
using MFAAvalonia.Extensions;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;

public sealed class TkfmDeviceResolutionGuard : IMaaCustomAction
{
    public string Name { get; set; } = "TkfmDeviceResolutionGuard";

    public TkfmDeviceResolutionGuard()
    {
        if (Dispatcher.UIThread.CheckAccess()) Install();
        else Dispatcher.UIThread.Post(Install);
    }

    private static void Install()
    {
        const string key = "TKFMaa.DeviceResolutionGuard.Service";
        (AppDomain.CurrentDomain.GetData(key) as IDisposable)?.Dispose();
        AppDomain.CurrentDomain.SetData(key, new TkfmDeviceResolutionGuardService());
    }

    public bool Run<T>(T context, in RunArgs args, in RunResults results) where T : IMaaContext => true;
}

internal sealed class TkfmDeviceResolutionGuardService : IDisposable
{
    private readonly Dictionary<MaaProcessor, EventHandler<ObservableQueue<MFATask>.CountChangedEventArgs>> handlers = new();
    private readonly ConditionalWeakTable<MFATask, object> wrapped = new();
    private volatile bool disposed;

    internal TkfmDeviceResolutionGuardService()
    {
        MaaProcessor.Processors.CollectionChanged += OnProcessorsChanged;
        OnProcessorsChanged(null, null);
    }

    private void OnProcessorsChanged(object? sender, NotifyCollectionChangedEventArgs? args)
    {
        foreach (var processor in handlers.Keys.Where(p => !MaaProcessor.Processors.Contains(p)).ToArray())
        {
            processor.TaskQueue.CountChanged -= handlers[processor];
            handlers.Remove(processor);
        }
        foreach (var processor in MaaProcessor.Processors)
        {
            if (handlers.ContainsKey(processor)) continue;
            EventHandler<ObservableQueue<MFATask>.CountChangedEventArgs> handler = (_, change) =>
            {
                // Enqueue raises CountChanged while holding this queue's reentrant lock.
                if (change.NewValue > change.OldValue) WrapBenchmark(processor);
            };
            handlers.Add(processor, handler);
            processor.TaskQueue.CountChanged += handler;
            // The worker holding the queue lock may be waiting for the UI thread.
            // Scan an already queued benchmark off the UI thread without waiting for the scan.
            _ = Task.Run(() => WrapBenchmark(processor));
        }
    }

    private void WrapBenchmark(MaaProcessor processor)
    {
        if (disposed) return;

        // MFA runs the benchmark after connecting and before dispatching any Maa task.
        string benchmarkName = LangKeys.PerformanceBenchmark.ToLocalization();
        processor.TaskQueue.Any(task =>
        {
            if (task.Type != MFATask.MFATaskType.MFA || task.Name != benchmarkName || task.Action is not { } original)
                return false;
            if (!disposed && wrapped.TryAdd(task, new object()))
            {
                task.Action = () =>
                {
                    if (!disposed && processor.ViewModel?.CurrentController == MaaControllerTypes.Adb)
                    {
                        RequireResolution(processor);
                        WarnIfDpiDiffers(processor);
                    }
                    return original();
                };
            }
            return true;
        });
    }

    private static void RequireResolution(MaaProcessor processor)
    {
        var token = processor.CancellationTokenSource?.Token ?? CancellationToken.None;
        token.ThrowIfCancellationRequested();

        int width = 0;
        int height = 0;
        bool readResolution;
        try
        {
            var controller = processor.MaaTasker?.Controller;
            // The native size is valid after a successful capture. Recheck on every new queue.
            readResolution = controller != null && controller.Screencap().Wait() == MaaJobStatus.Succeeded
                && controller.GetResolution(out width, out height) && width > 0 && height > 0;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            throw QueueError(processor, "无法读取设备原始分辨率，任务队列已停止。", ex);
        }

        token.ThrowIfCancellationRequested();
        if (!readResolution)
            throw QueueError(processor, "无法读取设备原始分辨率，任务队列已停止。");
        if (Math.Max(width, height) != 1920 || Math.Min(width, height) != 1080)
            throw QueueError(processor, $"设备原始分辨率为 {width}×{height}，要求 1920×1080，任务队列已停止。");
    }

    private static void WarnIfDpiDiffers(MaaProcessor processor)
    {
        var token = processor.CancellationTokenSource?.Token ?? CancellationToken.None;
        if (token.IsCancellationRequested) return;

        int dpi;
        try
        {
            var controller = processor.MaaTasker?.Controller;
            if (controller == null || controller.Shell("wm density", 3000).Wait() != MaaJobStatus.Succeeded
                || !controller.GetShellOutput(out var output) || string.IsNullOrWhiteSpace(output))
                return;

            var density = Regex.Match(output, @"^\s*Override density:[ \t]*([^\r\n]*)", RegexOptions.Multiline);
            if (!density.Success)
                density = Regex.Match(output, @"^\s*Physical density:[ \t]*([^\r\n]*)", RegexOptions.Multiline);
            if (!density.Success || !int.TryParse(density.Groups[1].Value, out dpi) || dpi <= 0) return;
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) LoggerHelper.Debug("TKFMaa 读取设备 DPI 失败：" + ex.Message);
            return;
        }

        if (!token.IsCancellationRequested && dpi != 480)
            processor.AddLog("你的设备不是 480 DPI，可能会出问题。", "Orange", changeColor: false);
    }

    private static InvalidOperationException QueueError(MaaProcessor processor, string reason, Exception? inner = null)
    {
        processor.AddLog("[设备分辨率] " + reason, "OrangeRed");
        // The native frontend ends the full queue when an MFA step fails.
        return new InvalidOperationException(reason, inner);
    }

    public void Dispose()
    {
        disposed = true;
        MaaProcessor.Processors.CollectionChanged -= OnProcessorsChanged;
        foreach (var (processor, handler) in handlers) processor.TaskQueue.CountChanged -= handler;
        handlers.Clear();
    }
}
