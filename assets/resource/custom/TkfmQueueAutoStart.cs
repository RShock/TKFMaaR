using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MaaFramework.Binding;
using MaaFramework.Binding.Custom;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.ViewModels.Pages;

// The frontend starts connecting as soon as the normal queue button executes.
// Intercept that click first so the saved emulator can be started through the
// same MuMu/custom-launch path used by scheduled jobs.
public sealed class TkfmQueueAutoStart : IMaaCustomAction
{
    public string Name { get; set; } = "TkfmQueueAutoStart";

    public TkfmQueueAutoStart()
    {
        Dispatcher.UIThread.Post(() =>
        {
            const string key = "TKFMaa.QueueAutoStart.Service";
            (AppDomain.CurrentDomain.GetData(key) as IDisposable)?.Dispose();
            AppDomain.CurrentDomain.SetData(key, new TkfmQueueAutoStartService());
        });
    }

    public bool Run<T>(T context, in RunArgs args, in RunResults results) where T : IMaaContext => true;
}

internal sealed class TkfmQueueAutoStartService : IDisposable
{
    private const string ContinueButtonName = "TkfmContinueDailyTasksButton";
    private readonly IDisposable clickHandler;
    private readonly HashSet<MaaProcessor> pending = new HashSet<MaaProcessor>();
    private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
    private bool disposed;

    internal TkfmQueueAutoStartService()
    {
        clickHandler = Button.ClickEvent.AddClassHandler<Button>(HandleClick);
    }

    private void HandleClick(Button button, RoutedEventArgs args)
    {
        if (disposed || args.Handled) return;
        var viewModel = ResolveViewModel(button);
        if (viewModel == null) return;
        var processor = viewModel.Processor;

        bool continueTask = button.Name == ContinueButtonName;
        bool startTask = ReferenceEquals(button.Command, viewModel.ToggleCommand);
        if ((!startTask && !continueTask) || viewModel.CurrentController != MaaControllerTypes.Adb
            || viewModel.IsRunning || processor.IsClosed || processor.IsConnecting || processor.IsTaskRunActive
            || processor.TaskQueue.Count > 0) return;

        // Always probe the selected ADB target. The frontend's cached connected flag can
        // remain true briefly after the emulator process exits.
        if (!AutoStartEnabled(processor)) return;

        // Stop the button command from starting a connection before preparation completes.
        args.Handled = true;
        if (!pending.Add(processor)) return;
        _ = PrepareThenStartAsync(processor, viewModel, continueTask);
    }

    private async Task PrepareThenStartAsync(MaaProcessor processor, TaskQueueViewModel viewModel,
        bool continueTask)
    {
        try
        {
            processor.AddLog("[开始任务] 正在检查所选模拟器，并等待 ADB 就绪。", changeColor: false);
            if (AppDomain.CurrentDomain.GetData("TKFMaa.Emulator.PrepareForQueue")
                is not Func<MaaProcessor, string, CancellationToken, Task> prepare)
                throw new InvalidOperationException("模拟器自动启动扩展尚未加载");
            await prepare(processor, "[开始任务] ", lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();

            Dispatcher.UIThread.Post(() =>
            {
                if (disposed || !ReferenceEquals(processor.ViewModel, viewModel) || viewModel.IsRunning
                    || processor.IsClosed || processor.IsConnecting || processor.IsTaskRunActive
                    || processor.TaskQueue.Count > 0 || processor.MaaTasker?.IsRunning == true) return;
                if (continueTask)
                {
                    var run = AppDomain.CurrentDomain.GetData("TKFMaa.DailyCompletion.Continue")
                        as Action<MaaProcessor>;
                    run?.Invoke(processor);
                }
                else viewModel.StartTask();
            });
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            processor.AddLog("[开始任务] " + ex.Message, "OrangeRed");
            Dispatcher.UIThread.Post(() => ToastHelper.Error("无法开始任务", ex.Message));
        }
        finally
        {
            Dispatcher.UIThread.Post(() => pending.Remove(processor));
        }
    }

    private static bool AutoStartEnabled(MaaProcessor processor) =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.Emulator.AutoStartForQueue")
            as Func<MaaProcessor, bool>)?.Invoke(processor) == true;

    private static TaskQueueViewModel ResolveViewModel(Button button)
    {
        if (button.DataContext is TaskQueueViewModel current) return current;
        return button.GetVisualAncestors().Select(visual => visual.DataContext)
            .OfType<TaskQueueViewModel>().FirstOrDefault();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        clickHandler.Dispose();
        lifetime.Dispose();
        pending.Clear();
    }
}