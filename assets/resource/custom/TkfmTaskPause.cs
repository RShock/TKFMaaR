using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MaaFramework.Binding;
using MaaFramework.Binding.Custom;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.ViewModels.Pages;
using MFAAvalonia.Views.Pages;
using MFAAvalonia.Views.UserControls.Dashboard;
using Newtonsoft.Json.Linq;

// One owner for the executing queue row and its controls. MaaFramework has no native pause API; blocking
// the synchronous Node.*.Starting callback freezes the pipeline at a recoverable boundary.
public sealed class TkfmTaskPause : IMaaCustomAction
{
    public string Name { get; set; } = "TkfmTaskPause";

    public TkfmTaskPause()
    {
        Dispatcher.UIThread.Post(() =>
        {
            const string key = "TKFMaa.TaskPause.Service";
            (AppDomain.CurrentDomain.GetData(key) as IDisposable)?.Dispose();
            AppDomain.CurrentDomain.SetData(key, new TkfmTaskPauseService());
        });
    }

    public bool Run<T>(T context, in RunArgs args, in RunResults results) where T : IMaaContext => true;
}

internal sealed class TkfmTaskPauseService : IDisposable
{
    // External commands use BCL/MFA types: each source file is a separate dynamic assembly.
    private const string ActiveItemKey = "TKFMaa.Runtime.ActiveItem.v1";
    private const string FailAndContinueKey = "TKFMaa.Runtime.FailAndContinue.v1";
    private const string FailureWaitKey = "TKFMaa.TaskPause.WaitForFailure.v1";
    private const string SkipQueryKey = "TKFMaa.TaskPause.IsSkipping.v1";
    private const string FailureIncidentKey = "TKFMaa.TaskPause.FailureIncident.v1";
    private const string FailurePauseQueryKey = "TKFMaa.TaskPause.IsFailurePaused";
    private const string PausedQueryKey = "TKFMaa.TaskPause.IsPaused";
    private const string WrapAccountTaskKey = "TKFMaa.TaskPause.WrapAccountTask";
    private const string ContinueLabel = "继续任务";
    private const string NextTaskLabel = "下个任务";
    private const string ContinueTooltip = "按列表顺序执行尚未完成的已勾选任务。每天 05:00 换日。";
    private const string NextTaskTooltip = "终止当前任务及其剩余重复次数，接着执行队列的下一项。";
    private const string ContinueButtonName = "TkfmContinueDailyTasksButton";
    private static bool TaskListBusy() =>
        (AppDomain.CurrentDomain.GetData("TKFMaa.TaskListGuard.IsBusy") as Func<bool>)?.Invoke() == true;

    private readonly ConcurrentDictionary<MaaProcessor, PauseState> states =
        new ConcurrentDictionary<MaaProcessor, PauseState>();
    private readonly List<Button> buttons = new List<Button>();
    private readonly Dictionary<Button, PauseState> stopButtons = new Dictionary<Button, PauseState>();
    private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly Style taskListToolbarStyle = new Style(selector => selector
        .OfType<TaskQueueView>().Descendant()
        .OfType<DashboardCard>().Name("TaskListCard").Template()
        .OfType<Button>().Name("MaximizeButton"))
    {
        Setters = { new Setter(Visual.IsVisibleProperty, false) }
    };
    private TopLevel? styledRoot;
    private bool disposed;

    internal TkfmTaskPauseService()
    {
        AppDomain.CurrentDomain.SetData(ActiveItemKey, (Func<MaaProcessor, DragItemViewModel?>)ActiveItem);
        AppDomain.CurrentDomain.SetData(FailAndContinueKey,
            (Func<MaaProcessor, MaaTasker, CancellationTokenSource, string[], bool>)FailAndContinue);
        AppDomain.CurrentDomain.SetData(FailureWaitKey,
            (Func<MaaProcessor, MaaTasker, CancellationTokenSource, string, bool>)PauseForFailure);
        AppDomain.CurrentDomain.SetData(SkipQueryKey, (Func<MaaProcessor, bool>)IsSkipping);
        AppDomain.CurrentDomain.SetData(FailurePauseQueryKey, (Func<MaaProcessor, bool>)IsFailurePaused);
        AppDomain.CurrentDomain.SetData(FailureIncidentKey, (Func<MaaProcessor, object?>)FailureIncident);
        AppDomain.CurrentDomain.SetData(PausedQueryKey, (Func<MaaProcessor, bool>)IsPaused);
        AppDomain.CurrentDomain.SetData(WrapAccountTaskKey, (Action<MaaProcessor, MFATask>)WrapAccountTask);
        MaaProcessor.Processors.CollectionChanged += OnProcessorsChanged;
        OnProcessorsChanged(null, EventArgs.Empty);
        timer.Tick += Refresh;
        timer.Start();
        Refresh(null, EventArgs.Empty);
    }

    private void OnProcessorsChanged(object? sender, EventArgs args)
    {
        if (disposed) return;
        foreach (var processor in MaaProcessor.Processors.ToArray()) EnsureState(processor);
        foreach (var removed in states.Keys.Where(p => !MaaProcessor.Processors.Contains(p)).ToArray())
            if (states.TryRemove(removed, out var state)) state.Dispose();
    }

    private void WrapAccountTask(MaaProcessor processor, MFATask task)
    {
        if (!disposed && states.TryGetValue(processor, out var state)) state.WrapTask(task);
    }

    private void Refresh(object? sender, EventArgs args)
    {
        if (disposed) return;
        try
        {
            foreach (var processor in MaaProcessor.Processors.ToArray())
            {
                var state = EnsureState(processor);
                state.Attach(processor.MaaTasker);
                state.ReleaseExpiredPause();
            }

            if (TaskListBusy()) return;
            var root = Instances.TopLevel;
            if (!ReferenceEquals(root, styledRoot))
            {
                styledRoot?.Styles.Remove(taskListToolbarStyle);
                root?.Styles.Add(taskListToolbarStyle);
                styledRoot = root;
            }
            if (root != null)
            {
                foreach (var view in root.GetVisualDescendants().OfType<TaskQueueView>().ToArray())
                {
                    if (!(view.DataContext is TaskQueueViewModel vm)
                        || !states.TryGetValue(vm.Processor, out var state))
                        continue;
                    EnsureButtons(view, state);
                }
            }

            var canContinue = AppDomain.CurrentDomain.GetData("TKFMaa.DailyCompletion.CanContinue") as Func<MaaProcessor, bool>;
            var available = new Dictionary<MaaProcessor, bool>();
            foreach (var button in buttons.ToArray())
            {
                if (button.Tag is not PauseState state || !states.ContainsKey(state.Processor) || !button.IsAttachedToVisualTree())
                {
                    if (button.Parent is Panel parent) parent.Children.Remove(button);
                    buttons.Remove(button);
                    continue;
                }
                if (button.Name != ContinueButtonName)
                {
                    UpdateButton(button, state);
                    continue;
                }
                if (state.ViewModel?.IsRunning == true || state.Processor.IsTaskRunActive)
                {
                    var skippable = state.GetSkippableTask();
                    button.Content = NextTaskLabel;
                    button.CommandParameter = skippable;
                    button.IsVisible = true;
                    button.IsEnabled = skippable != null;
                    ToolTip.SetTip(button, NextTaskTooltip);
                    continue;
                }
                button.Content = ContinueLabel;
                button.CommandParameter = null;
                ToolTip.SetTip(button, ContinueTooltip);
                if (!available.TryGetValue(state.Processor, out bool show))
                {
                    show = canContinue?.Invoke(state.Processor) == true;
                    available.Add(state.Processor, show);
                }
                button.IsVisible = button.IsEnabled = show;
            }

            foreach (var button in stopButtons.Keys.Where(button => !button.IsAttachedToVisualTree()).ToArray())
            {
                button.RemoveHandler(InputElement.PointerPressedEvent, stopButtons[button].ReleaseForStop);
                stopButtons.Remove(button);
            }
        }
        catch (Exception ex)
        {
            LoggerHelper.Error("TKFMaa 暂停任务扩展刷新失败：" + ex.Message);
        }
    }

    private bool PauseForFailure(MaaProcessor processor, MaaTasker tasker, CancellationTokenSource queue, string reason)
    {
        if (disposed || !states.TryGetValue(processor, out var state)) return false;
        var owner = new RunOwner(tasker, queue);
        if (!owner.IsCurrent(processor)) return false;
        return state.PauseForFailure(owner, reason);
    }

    private DragItemViewModel? ActiveItem(MaaProcessor processor) =>
        states.TryGetValue(processor, out var state) ? state.ActiveItem() : null;

    private bool FailAndContinue(MaaProcessor processor, MaaTasker tasker, CancellationTokenSource queue, string[] entries) =>
        states.TryGetValue(processor, out var state) && state.FailAndContinue(tasker, queue, entries);

    private bool IsSkipping(MaaProcessor processor) =>
        states.TryGetValue(processor, out var state) && state.IsSkipping;

    private object? FailureIncident(MaaProcessor processor) =>
        states.TryGetValue(processor, out var state) ? state.FailureIncident : null;

    private bool IsFailurePaused(MaaProcessor processor) => FailureIncident(processor) != null;

    private bool IsPaused(MaaProcessor processor) =>
        states.TryGetValue(processor, out var state) && state.IsPaused;

    private PauseState EnsureState(MaaProcessor processor) =>
        states.GetOrAdd(processor, candidate => new PauseState(candidate));

    private void EnsureButtons(TaskQueueView view, PauseState state)
    {
        foreach (var borderName in new[] { "TaskToggleBorder", "TaskToggleBorder1" })
        {
            var toggle = view.FindControl<Border>(borderName);
            if (toggle == null) continue;
            var parent = EnsureHorizontalParent(toggle);
            if (parent == null) continue;
            EnsureButton(parent, parent.Children.IndexOf(toggle), state, 30);
            EnsureContinueButton(parent, parent.Children.IndexOf(toggle), state, 30);
        }

        foreach (var toggle in view.GetVisualDescendants().OfType<Button>()
                     .Where(button => button.Classes.Contains("PlayStopButton")).ToArray())
            AttachStopRelease(toggle, state);
    }

    private void AttachStopRelease(Button button, PauseState state)
    {
        if (stopButtons.TryGetValue(button, out var existing))
        {
            if (ReferenceEquals(existing, state)) return;
            button.RemoveHandler(InputElement.PointerPressedEvent, existing.ReleaseForStop);
            stopButtons.Remove(button);
        }

        // Tunnel before the button command so a paused callback cannot keep native StopTask blocked.
        button.AddHandler(InputElement.PointerPressedEvent, state.ReleaseForStop,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        stopButtons.Add(button, state);
    }

    private static StackPanel? EnsureHorizontalParent(Control child)
    {
        if (child.Parent is StackPanel panel) return panel;
        if (!(child.Parent is Grid grid)) return null;

        panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        Grid.SetColumn(panel, Grid.GetColumn(child));
        Grid.SetRow(panel, Grid.GetRow(child));
        Grid.SetColumnSpan(panel, Grid.GetColumnSpan(child));
        Grid.SetRowSpan(panel, Grid.GetRowSpan(child));
        grid.Children.Remove(child);
        panel.Children.Add(child);
        grid.Children.Add(panel);
        return panel;
    }

    private void EnsureButton(StackPanel parent, int index, PauseState state, double height)
    {
        var existing = parent.Children.OfType<Button>().FirstOrDefault(button => button.Name == "TkfmTaskPauseButton");
        if (existing != null && ReferenceEquals(existing.Tag, state)) return;
        if (existing != null)
        {
            buttons.Remove(existing);
            parent.Children.Remove(existing);
        }

        var button = new Button
        {
            Name = "TkfmTaskPauseButton",
            Tag = state,
            Height = height,
            MinWidth = 78,
            Padding = new Thickness(9, 0),
            Margin = new Thickness(0, 0, 5, 0),
            FontSize = 12,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += (_, __) => Toggle(state);
        parent.Children.Insert(Math.Max(0, Math.Min(index, parent.Children.Count)), button);
        buttons.Add(button);
        UpdateButton(button, state);
    }

    private void EnsureContinueButton(StackPanel parent, int index, PauseState state, double height)
    {
        var existing = parent.Children.OfType<Button>().FirstOrDefault(button => button.Name == ContinueButtonName);
        if (existing != null)
        {
            existing.Tag = state;
            return;
        }
        var button = new Button
        {
            Name = ContinueButtonName,
            Content = ContinueLabel,
            Tag = state,
            IsVisible = false,
            IsEnabled = false,
            Height = height,
            Padding = new Thickness(9, 0),
            Margin = new Thickness(0, 0, 5, 0),
            FontSize = 12,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(button, ContinueTooltip);
        button.Click += (_, __) =>
        {
            if (disposed || button.Tag is not PauseState current) return;
            if (Equals(button.Content, NextTaskLabel))
            {
                if (button.CommandParameter is ActiveTask shown && current.Skip(shown)) button.IsEnabled = false;
                return;
            }
            var run = AppDomain.CurrentDomain.GetData("TKFMaa.DailyCompletion.Continue") as Action<MaaProcessor>;
            run?.Invoke(current.Processor);
        };
        parent.Children.Insert(index, button);
        buttons.Add(button);
    }

    private static void Toggle(PauseState state)
    {
        if (state.ViewModel?.IsRunning != true || state.IsSkipping) return;
        if (state.IsPaused) state.Resume(true);
        else state.Pause();
    }

    private static void UpdateButton(Button button, PauseState state)
    {
        bool running = state.ViewModel?.IsRunning == true;
        button.IsVisible = running;
        button.IsEnabled = running && !state.IsSkipping;
        button.Content = state.IsPaused ? "继续任务" : "暂停任务";
        ToolTip.SetTip(button, state.IsPaused
            ? "解除节点边界闸门，从当前状态机继续执行。"
            : "在下一个识别、动作或等待节点开始前暂停，不停止、不重启当前任务。");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        AppDomain.CurrentDomain.SetData(ActiveItemKey, null);
        AppDomain.CurrentDomain.SetData(FailAndContinueKey, null);
        AppDomain.CurrentDomain.SetData(FailureWaitKey, null);
        AppDomain.CurrentDomain.SetData(SkipQueryKey, null);
        AppDomain.CurrentDomain.SetData(FailurePauseQueryKey, null);
        AppDomain.CurrentDomain.SetData(FailureIncidentKey, null);
        AppDomain.CurrentDomain.SetData(PausedQueryKey, null);
        AppDomain.CurrentDomain.SetData(WrapAccountTaskKey, null);
        MaaProcessor.Processors.CollectionChanged -= OnProcessorsChanged;
        timer.Stop();
        timer.Tick -= Refresh;
        styledRoot?.Styles.Remove(taskListToolbarStyle);
        styledRoot = null;
        foreach (var state in states.Values) state.Dispose();
        states.Clear();
        foreach (var button in buttons)
            if (button.Parent is Panel parent) parent.Children.Remove(button);
        buttons.Clear();
        foreach (var pair in stopButtons)
            pair.Key.RemoveHandler(InputElement.PointerPressedEvent, pair.Value.ReleaseForStop);
        stopButtons.Clear();
    }

    // A processor can serve successive queues on the same native tasker. Both references
    // are needed: a late continue/stop must not be applied to the next queue.
    private sealed class RunOwner
    {
        internal readonly MaaTasker Tasker;
        internal readonly CancellationTokenSource Queue;

        internal RunOwner(MaaTasker tasker, CancellationTokenSource queue)
        {
            Tasker = tasker;
            Queue = queue;
        }

        internal bool IsCurrent(MaaProcessor processor) => !Queue.IsCancellationRequested
            && ReferenceEquals(processor.CancellationTokenSource, Queue)
            && ReferenceEquals(processor.MaaTasker, Tasker);

        internal bool CanResume(MaaProcessor processor) => IsCurrent(processor)
            && processor.ViewModel?.IsRunning == true && !Tasker.IsStopping;
    }

    private sealed class ActiveTask
    {
        internal readonly MFATask Row;
        internal readonly string Entry;
        internal readonly RunOwner Owner;
        internal MaaTasker Tasker => Owner.Tasker;
        internal bool NativeStarted;
        internal bool ContinueAfterFailure;
        internal Task<bool>? Stop;

        internal ActiveTask(MFATask row, string entry, MaaTasker tasker, CancellationTokenSource queue)
        {
            Row = row;
            Entry = entry;
            Owner = new RunOwner(tasker, queue);
        }
    }

    // One-shot gate, never reset or reused. Both the native boundary and the failure
    // dispatcher may wait, but only an explicit continue authorizes failure recovery.
    private sealed class PauseRequest
    {
        internal readonly RunOwner Owner;
        internal readonly bool Failure;
        // An acknowledgement may outlive the request. Never expose the gate, runner or queue to the UI.
        internal readonly object Incident = new();
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal PauseRequest(RunOwner owner, bool failure)
        {
            Owner = owner;
            Failure = failure;
        }
    }

    private sealed class PauseState : IDisposable
    {
        internal readonly MaaProcessor Processor;
        internal TaskQueueViewModel? ViewModel => Processor.ViewModel;
        internal MaaTasker? Tasker;
        private EventHandler<MaaCallbackEventArgs>? handler;
        private readonly object pauseLock = new object();
        private volatile PauseRequest? pause;
        private readonly object skipLock = new object();
        private readonly ConditionalWeakTable<MFATask, object> wrapped = new ConditionalWeakTable<MFATask, object>();
        private ActiveTask? active;
        private ActiveTask? skipping;
        private volatile bool disposed;

        internal PauseState(MaaProcessor processor)
        {
            Processor = processor;
            processor.TaskQueue.CountChanged += OnQueueCountChanged;
            WrapQueuedTasks();
        }

        private void OnQueueCountChanged(object? sender, ObservableQueue<MFATask>.CountChangedEventArgs args)
        {
            if (!disposed && args.NewValue > args.OldValue) WrapQueuedTasks();
        }

        private void WrapQueuedTasks()
        {
            Processor.TaskQueue.Any(task =>
            {
                WrapTask(task);
                return false;
            });
        }

        internal void WrapTask(MFATask task)
        {
            // The account coordinator owns a loop of its own. Its daily rows are wrapped when cloned.
            if (task.RunId <= 0 || task.SourceItem?.InterfaceItem?.Entry is not { Length: > 0 } entry
                || entry == "AccountSwitchStart" || task.MaaAction is not { } action
                || !wrapped.TryAdd(task, new object())) return;
            task.MaaAction = () => RunTrackedAsync(task, entry, action);
        }

        private async Task<MaaJobStatus> RunTrackedAsync(MFATask task, string entry, Func<Task<MaaJobStatus>> action)
        {
            ActiveTask? current = null;
            lock (skipLock)
            {
                // Account rows can also retain the wrapper on the original queued action.
                if (!disposed && (active == null || !IsSameRun(active)) && Processor.MaaTasker is { } tasker
                    && Processor.CancellationTokenSource is { IsCancellationRequested: false } queue)
                    active = current = new ActiveTask(task, entry, tasker, queue);
            }
            if (current == null) return await action();

            Task<bool>? stop;
            bool skipped = false;
            MaaJobStatus status;
            try
            {
                if (!ReferenceEquals(Tasker, current.Tasker))
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!disposed && IsSameRun(current)) Attach(current.Tasker);
                    });
                status = !disposed && IsSameRun(current) ? await action() : MaaJobStatus.Failed;
            }
            finally
            {
                lock (skipLock)
                {
                    if (ReferenceEquals(active, current)) active = null;
                    stop = current.Stop;
                }
                if (stop != null)
                {
                    try { skipped = await stop; }
                    finally { Interlocked.CompareExchange(ref skipping, null, current); }
                }
                if ((skipped || current.ContinueAfterFailure) && IsSameRun(current))
                {
                    // Only the outer wrapper owns the real row (an account copy may wrap an
                    // already wrapped action). MFATask reads these after MaaAction resolves.
                    current.Row.Count = 0;
                    current.Row.ContinueOnError = true;
                }
            }
            return skipped || current.ContinueAfterFailure ? MaaJobStatus.Failed : status;
        }

        internal DragItemViewModel? ActiveItem()
        {
            lock (skipLock)
                return !disposed && active is { } row && IsSameRun(row) ? row.Row.SourceItem : null;
        }

        internal bool FailAndContinue(MaaTasker tasker, CancellationTokenSource queue, string[] entries)
        {
            lock (skipLock)
            {
                if (disposed || active is not { } row || IsSkipping || !IsSameRun(row)
                    || !ReferenceEquals(row.Tasker, tasker) || !ReferenceEquals(row.Owner.Queue, queue)
                    || !entries.Contains(row.Entry, StringComparer.Ordinal)) return false;
                row.ContinueAfterFailure = true;
                return true;
            }
        }

        internal ActiveTask? GetSkippableTask()
        {
            lock (skipLock) return active is { } current && CanSkip(current) ? current : null;
        }

        private bool IsSameRun(ActiveTask current) => current.Owner.IsCurrent(Processor);

        private bool CanSkip(ActiveTask current) => !disposed && !IsSkipping && current.NativeStarted
            && ViewModel?.IsRunning == true && IsSameRun(current)
            && current.Tasker is { IsRunning: true, IsStopping: false };

        internal bool Skip(ActiveTask shown)
        {
            lock (skipLock)
            {
                if (!ReferenceEquals(active, shown) || !CanSkip(shown)) return false;
                Volatile.Write(ref skipping, shown);
                shown.Stop = Task.Run(() => StopCurrentAsync(shown));
                return true;
            }
        }

        private async Task<bool> StopCurrentAsync(ActiveTask current)
        {
            bool confirmed = false;
            try
            {
                if (!IsSameRun(current) || current.Tasker.IsStopping) return false;
                Processor.AddLog("[下个任务] 正在终止当前任务。", changeColor: false);
                if (!IsSameRun(current)) return false;
                var stop = current.Tasker.Stop();
                // The stop request must be posted before releasing a paused callback.
                ReleaseForOwner(current.Owner);
                if (stop.Wait() != MaaJobStatus.Succeeded)
                {
                    Processor.AddLog("[下个任务] 未能确认当前任务已终止。", "OrangeRed");
                    return false;
                }
                // Wait() can return just before the native runner becomes idle.
                while (IsSameRun(current) && current.Tasker.IsStopping) await Task.Delay(10);
                confirmed = IsSameRun(current);
                return confirmed;
            }
            catch (Exception ex)
            {
                if (IsSameRun(current)) Processor.AddLog("[下个任务] " + ex.Message, "OrangeRed");
                return false;
            }
            finally
            {
                // A rejected Stop can leave the action blocked on a manual gate. Do not
                // disable Continue until that same action returns in this case.
                if (!confirmed) Interlocked.CompareExchange(ref skipping, null, current);
            }
        }

        internal bool IsSkipping => Volatile.Read(ref skipping) is { } row && IsSameRun(row);
        internal bool IsPaused => pause is { } current && current.Owner.IsCurrent(Processor);
        internal object? FailureIncident => pause is { Failure: true } current && current.Owner.IsCurrent(Processor)
            ? current.Incident : null;

        internal void Attach(MaaTasker? tasker)
        {
            if (ReferenceEquals(Tasker, tasker)) return;
            if (pause is { } request && ReferenceEquals(request.Owner.Tasker, Tasker)) Complete(request, false);
            Detach();
            Tasker = tasker;
            if (tasker == null) return;
            handler = OnCallback;
            tasker.Callback += handler;
        }

        private PauseRequest? Request(RunOwner owner, bool failure)
        {
            if (!owner.CanResume(Processor)) return null;
            lock (pauseLock)
            {
                if (disposed || IsSkipping || !owner.IsCurrent(Processor)) return null;
                var previous = pause;
                // A just-failed action may promote a manual pause to a fault pause.
                // A user pause may never replace an outstanding fault decision.
                if (previous != null && previous.Owner.IsCurrent(Processor) && (!failure || previous.Failure)) return null;
                var request = new PauseRequest(owner, failure);
                pause = request;
                previous?.Release.TrySetResult(false);
                return request;
            }
        }

        internal void Pause()
        {
            if (Processor.MaaTasker is not { } tasker || Processor.CancellationTokenSource is not { } queue
                || Request(new RunOwner(tasker, queue), failure: false) == null) return;
            Processor.AddLog("[暂停任务] 已冻结在下一个识别、动作或等待节点开始前；不停止任务，不重启游戏。", changeColor: false);
        }

        internal bool PauseForFailure(RunOwner owner, string reason)
        {
            var request = Request(owner, failure: true);
            if (request == null) return false;
            Processor.AddLog("[故障暂停] " + reason + " 点击“继续任务”检查当前画面并恢复。", "OrangeRed");
            return Wait(request) && !disposed && !IsSkipping && owner.CanResume(Processor);
        }

        private bool Wait(PauseRequest request)
        {
            // Do not rely on the UI timer to unblock an old queue while the UI is stopping.
            while (!request.Release.Task.Wait(100))
                if (disposed || !request.Owner.CanResume(Processor)) Complete(request, false);
            return request.Release.Task.Result;
        }

        internal void ReleaseExpiredPause()
        {
            if (pause is { } request && !request.Owner.CanResume(Processor)) Complete(request, false);
        }

        private void ReleaseForOwner(RunOwner owner)
        {
            if (pause is { } request && ReferenceEquals(request.Owner.Tasker, owner.Tasker)
                && ReferenceEquals(request.Owner.Queue, owner.Queue)) Complete(request, false);
        }

        internal void ReleaseForStop(object? sender, PointerPressedEventArgs args) => Resume(false);

        internal void Resume(bool requestedByUser)
        {
            if (pause is { } request) Complete(request, requestedByUser);
        }

        private void Complete(PauseRequest request, bool requestedByUser)
        {
            bool canResume = requestedByUser && request.Owner.CanResume(Processor);
            bool userResume;
            lock (pauseLock)
            {
                if (!ReferenceEquals(pause, request)) return;
                userResume = canResume && !disposed && !IsSkipping && request.Owner.IsCurrent(Processor);
                pause = null;
                request.Release.TrySetResult(userResume);
            }
            if (userResume)
                Processor.AddLog(request.Failure ? "[继续任务] 已请求恢复当前故障步骤。"
                    : "[继续任务] 已从当前节点边界恢复执行。", changeColor: false);
        }

        private void OnCallback(object? sender, MaaCallbackEventArgs args)
        {
            if (args.Message == "Tasker.Task.Starting")
            {
                lock (skipLock)
                {
                    if (active is { NativeStarted: false } current && IsSameRun(current)
                        && (string?)JObject.Parse(args.Details)["entry"] == current.Entry)
                        current.NativeStarted = true;
                }
            }
            if (!IsPauseBoundary(args.Message)) return;
            while (pause is { } request)
            {
                if (!request.Owner.IsCurrent(Processor)) { Complete(request, false); return; }
                if (sender is MaaContext node && !node.Tasker.Equals(request.Owner.Tasker)) return;
                Wait(request);
                // A manual gate can be promoted while this callback is blocked. Do not
                // carry this callback into the next queue or let it open a different gate.
                if (!request.Owner.IsCurrent(Processor)) return;
            }
        }

        private static bool IsPauseBoundary(string message) =>
            message.StartsWith("Node.", StringComparison.Ordinal)
            && message.EndsWith(".Starting", StringComparison.Ordinal);

        private void Detach()
        {
            if (Tasker != null && handler != null) Tasker.Callback -= handler;
            Tasker = null;
            handler = null;
        }

        public void Dispose()
        {
            Processor.TaskQueue.CountChanged -= OnQueueCountChanged;
            lock (pauseLock) disposed = true;
            Resume(false);
            Detach();
        }
    }
}