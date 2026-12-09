using System.Collections;
using System.Reflection;

// Extends MFAAvalonia 2.16.2's native project update toast before the startup check runs.
internal static class UpdateNotificationSettings
{
    private const string Module = nameof(UpdateNotificationSettings);
    private const string OptOutLabel = "不再提示";
    private static readonly string[] AutomaticSettings =
        ["EnableCheckVersion", "EnableAutoUpdateResource", "EnableAutoUpdateMFA"];

    internal static void Install(Assembly frontend, Action<string, Exception> report)
    {
        var instances = frontend.GetType("MFAAvalonia.Helper.Instances", true)!;
        var manager = instances.GetProperty("ToastManager")!.GetValue(null)!;
        var localize = frontend.GetType("MFAAvalonia.Extensions.MFAExtensions", true)!
            .GetMethod("ToLocalization", [typeof(string)])!.CreateDelegate<Func<string, string>>();
        var queued = manager.GetType().GetEvent("OnToastQueued")!;
        var handler = new Action<object, EventArgs>((_, args) =>
        {
            try
            {
                var toast = args.GetType().GetProperty("Toast")!.GetValue(args)!;
                var toastType = toast.GetType();
                if (!Equals(toastType.GetProperty("Title")!.GetValue(toast), localize("UpdateResource"))) return;
                if (toastType.GetProperty("ActionButtons")!.GetValue(toast) is not IList { Count: 2 } buttons) return;
                var later = buttons[0]!;
                var buttonType = later.GetType();
                var content = buttonType.GetProperty("Content")!;
                if (!Equals(content.GetValue(later), localize("Later"))
                    || !Equals(content.GetValue(buttons[1]), localize("Update"))) return;

                // SukiToast wires buttons on Loaded using the native (callback, dismiss) tag.
                var tag = buttonType.GetProperty("Tag")!;
                var tagType = tag.GetValue(later)!.GetType();
                var onClick = new Action<object>(_ =>
                {
                    try { DisableAutomaticUpdates(frontend, instances); }
                    catch (Exception ex) { report(Module, ex); }
                });
                var callback = onClick.Method.CreateDelegate(tagType.GetGenericArguments()[0], onClick.Target);
                var button = Activator.CreateInstance(buttonType)!;
                content.SetValue(button, OptOutLabel);
                var margin = buttonType.GetProperty("Margin")!;
                margin.SetValue(button, margin.GetValue(later));
                tag.SetValue(button, Activator.CreateInstance(tagType, callback, true));
                buttons.Insert(1, button);
            }
            catch (Exception ex) { report(Module, ex); }
        });
        queued.AddEventHandler(manager, handler.Method.CreateDelegate(queued.EventHandlerType!, handler.Target));
    }

    private static void DisableAutomaticUpdates(Assembly frontend, Type instances)
    {
        var manager = frontend.GetType("MFAAvalonia.Configuration.ConfigurationManager", true)!;
        var current = manager.GetField("Current")!.GetValue(null)!;
        var currentType = current.GetType();
        var config = (IDictionary)currentType.GetProperty("Config")!.GetValue(current)!;
        foreach (string setting in AutomaticSettings) config[setting] = false;
        // Save the switches together and prevent the old one-time repair from re-enabling checking.
        currentType.GetMethod("SetValue", [typeof(string), typeof(object)])!
            .Invoke(current, ["TkfmForkUpdateCheckV1", true]);

        var root = instances.GetProperty("RootViewModel")!.GetValue(null)!;
        var rootType = root.GetType();
        rootType.GetProperty("WindowUpdateInfo")!.SetValue(root, string.Empty);
        rootType.GetProperty("TempResourceUpdateAction")!.SetValue(root, null);

        var settings = instances.GetProperty("VersionUpdateSettingsUserControlModel")!.GetValue(null)!;
        foreach (string setting in AutomaticSettings)
            settings.GetType().GetProperty(setting)!.SetValue(settings, false);
    }
}
