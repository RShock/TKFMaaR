using System.Collections;
using System.Reflection;

internal static class DesktopWindowCompatibility
{
    internal static void Start(Action<string, Exception> report)
    {
        var domain = AppDomain.CurrentDomain;
        var installed = 0;
        domain.AssemblyLoad += (_, args) => Install(args.LoadedAssembly);
        foreach (var assembly in domain.GetAssemblies()) Install(assembly);

        void Install(Assembly assembly)
        {
            if (assembly.GetName().Name != "SukiUI" || Interlocked.Exchange(ref installed, 1) != 0) return;
            try
            {
                var window = assembly.GetType("SukiUI.Controls.SukiWindow", throwOnError: true)!;
                var property = window.GetField("NonClientAreaContentProperty")!.GetValue(null)!;
                var propertyType = property.GetType();
                var changed = propertyType.Assembly.GetType("Avalonia.AvaloniaProperty", true)!
                    .GetProperty("Changed")!.GetValue(property)!;
                var addHandler = propertyType.Assembly.GetType("Avalonia.AvaloniaObjectExtensions", true)!
                    .GetMethods().Single(method => method.Name == "AddClassHandler" && method.GetGenericArguments().Length == 1)
                    .MakeGenericMethod(window);
                var onContentChanged = new Action<object, object>((sender, _) =>
                {
                    if (sender.GetType().FullName != "MFAAvalonia.Views.Windows.RootView") return;
                    try
                    {
                        // Compiled XAML assigns the panel before filling its children. Its
                        // view model is set after InitializeComponent and before Show().
                        var dataContextChanged = window.GetEvent("DataContextChanged")!;
                        EventHandler handler = null!;
                        handler = (_, _) =>
                        {
                            dataContextChanged.RemoveEventHandler(sender, handler);
                            try { SuppressFirstUseTutorial(sender.GetType().Assembly); }
                            catch (Exception ex) { report("FirstUseTutorial", ex); }
                            try { UpdateNotificationSettings.Install(sender.GetType().Assembly, report); }
                            catch (Exception ex) { report(nameof(UpdateNotificationSettings), ex); }
                            try { RemoveGradientAnimation(window.GetProperty("NonClientAreaContent")!.GetValue(sender)); }
                            catch (Exception ex) { report("UpdateHeaderCompatibility", ex); }
                        };
                        dataContextChanged.AddEventHandler(sender, handler);
                    }
                    catch (Exception ex) { report(nameof(DesktopWindowCompatibility), ex); }
                });
                var callback = onContentChanged.Method.CreateDelegate(addHandler.GetParameters()[1].ParameterType, onContentChanged.Target);
                addHandler.Invoke(null, [changed, callback]);
            }
            catch (Exception ex) { report(nameof(DesktopWindowCompatibility), ex); }
        }
    }

    private static void SuppressFirstUseTutorial(Assembly frontend)
    {
        var manager = frontend.GetType("MFAAvalonia.Configuration.ConfigurationManager", throwOnError: true)!;
        var current = manager.GetField("Current", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        var values = (IDictionary)current.GetType().GetProperty("Config")!.GetValue(current)!;
        // RootViewContent reads this flag on Loaded. Avoid the native SetValue call,
        // which immediately serializes the entire current configuration.
        values["UI.HasCompletedFirstUseTutorial"] = true;
    }

    private static void RemoveGradientAnimation(object? header)
    {
        // The title-bar update button owns this style. Strip it when the title content is
        // ready, before Avalonia attaches it and subscribes the gradient animator.
        if (header?.GetType().GetProperty("Children")?.GetValue(header) is not IEnumerable children) return;
        foreach (object button in children)
        {
            if (button.GetType().FullName != "Avalonia.Controls.Button") continue;
            var label = button.GetType().GetProperty("Content")!.GetValue(button);
            if (label?.GetType().FullName != "Avalonia.Controls.TextBlock") continue;
            var styles = (IEnumerable)label.GetType().GetProperty("Styles")!.GetValue(label)!;
            foreach (object style in styles)
            {
                if (style.GetType().GetProperty("Animations")?.GetValue(style) is not IList animations) continue;
                for (int index = animations.Count - 1; index >= 0; index--)
                {
                    var animation = animations[index];
                    if (animation?.GetType().GetProperty("Children")?.GetValue(animation) is IEnumerable frames
                        && frames.Cast<object>().Any(HasGradientForeground))
                        animations.RemoveAt(index);
                }
            }
        }
    }

    private static bool HasGradientForeground(object frame) =>
        frame.GetType().GetProperty("Setters")?.GetValue(frame) is IEnumerable setters
        && setters.Cast<object>().Any(setter =>
        {
            var type = setter.GetType();
            var property = type.GetProperty("Property")?.GetValue(setter);
            return property?.GetType().GetProperty("Name")?.GetValue(property) is "Foreground"
                && type.GetProperty("Value")?.GetValue(setter)?.GetType().GetInterface("Avalonia.Media.IGradientBrush") != null;
        });
}
