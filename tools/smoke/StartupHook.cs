using System.Reflection;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

internal static class StartupHook
{
    private const string Version = "v999.0.0";
    private static readonly string Result = Path.Combine(AppContext.BaseDirectory, "update-smoke.result");
    private static string? _animationError;

    public static void Initialize()
    {
        AppDomain.CurrentDomain.FirstChanceException += (_, args) =>
        {
            if (args.Exception is InvalidCastException && args.Exception.Message.Contains("IGradientBrush", StringComparison.Ordinal))
                Interlocked.CompareExchange(ref _animationError, args.Exception.Message + Environment.StackTrace, null);
        };
        _ = Task.Run(async () =>
        {
            try
            {
                // Wait for the real frontend to create its main window before touching Avalonia.
                var instances = await WaitForMainWindow();
                await CheckUpdatePrompt(instances);
                File.WriteAllText(Result, Volatile.Read(ref _animationError) is { } error ? "FAIL\n" + error : "PASS");
            }
            catch (Exception ex) { File.WriteAllText(Result, "FAIL\n" + (Volatile.Read(ref _animationError) ?? ex.ToString())); }
        });
    }

    private static async Task<Type> WaitForMainWindow()
    {
        while (true)
        {
            var core = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "MFAAvalonia.Core");
            var instances = core?.GetType("MFAAvalonia.Helper.Instances");
            if (instances?.GetProperty("TopLevel")?.GetValue(null)?.GetType().FullName == "MFAAvalonia.Views.Windows.RootView")
                return instances;
            await Task.Delay(100);
        }
    }

    private static async Task CheckUpdatePrompt(Type instances)
    {
        var (window, button, label, content) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var window = (Window)instances.GetProperty("TopLevel")!.GetValue(null)!;
            var header = (Panel)window.GetType().GetProperty("NonClientAreaContent")!.GetValue(window)!;
            var model = window.DataContext!;
            var command = model.GetType().GetProperty("TryUpdateCommand")!.GetValue(model);
            var button = header.Children.OfType<Button>().Single(b => ReferenceEquals(b.Command, command) && command != null);
            var label = (TextBlock)button.Content!;
            Require(!button.IsVisible, "Update button was visible before an update was announced.");

            // Restyle with a solid base value before announcing the update. On the unpatched
            // frontend the real Foreground animation then subscribes with the wrong brush type.
            var styles = label.Styles.ToArray();
            label.Styles.Clear();
            label.Foreground = Brushes.Black;
            foreach (IStyle style in styles) label.Styles.Add(style);
            model.GetType().GetProperty("WindowUpdateInfo")!.SetValue(model, $"资源更新 {Version}");

            var versionChecker = instances.Assembly.GetType("MFAAvalonia.Helper.VersionChecker", true)!;
            var content = (Control)versionChecker.GetMethod("CreateUpdateToastContent", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, ["资源", Version])!;
            var manager = instances.GetProperty("ToastManager")!.GetValue(null)!;
            var builderType = manager.GetType().Assembly.GetType("SukiUI.Toasts.SukiToastBuilder", true)!;
            var builder = Activator.CreateInstance(builderType, manager)!;
            builderType.GetMethod("SetTitle")!.Invoke(builder, ["资源更新"]);
            builderType.GetMethod("SetContent")!.Invoke(builder, [content]);
            builderType.GetMethod("Queue")!.Invoke(builder, null);
            return (window, button, label, content);
        }, DispatcherPriority.Background);

        // Allow real layout, template application and animation subscriptions to run.
        await Task.Delay(1500);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Require(window.IsVisible && button.IsEffectivelyVisible && label.Text?.Contains(Version) == true
                && button.Bounds.Width > 0 && window.GetVisualDescendants().Contains(button), "Update button did not render.");
            Require(content.IsEffectivelyVisible && content.Bounds.Width > 0
                && window.GetVisualDescendants().Contains(content), "Update toast did not render its release notes.");
        }, DispatcherPriority.Background);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
