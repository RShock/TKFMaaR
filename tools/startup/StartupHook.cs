internal static class StartupHook
{
    public static void Initialize()
    {
        string root = AppContext.BaseDirectory;
        try
        {
            AppDomain.CurrentDomain.SetData("TKFMaa.ExportErrorLogs", new Func<string, string, string>(ErrorLogExport.Create));
            AppDomain.CurrentDomain.SetData("TKFMaa.RevealErrorLogs", new Action<string>(ErrorLogExport.Reveal));
            AppDomain.CurrentDomain.SetData("TKFMaa.ResolveEmulatorConnection",
                new Func<string, string, string, bool, string, string, string[]>(EmulatorConnectionDefaults.Resolve));

            AppDomain.CurrentDomain.SetData("TKFMaa.FindEmulatorManagers", new Func<string[]>(EmulatorInventory.FindManagers));
            AppDomain.CurrentDomain.SetData("TKFMaa.ReadEmulatorInstances",
                new Func<string, int?, CancellationToken, Task<string>>(EmulatorInventory.Read));

            Run(root, "UpdateHeaderCompatibility", () =>
                UpdateHeaderCompatibility.Start(error => Record(root, "UpdateHeaderCompatibility", error)));
            Run(root, "NativeTraceRetention", () => NativeTraceRetention.Start(root));
            Run(root, "ScheduleBootstrap", () => ScheduleBootstrap.Start(root));
        }
        catch (Exception ex) { Record(root, "Initialize", ex); }
    }

    private static void Run(string root, string name, Action action)
    {
        try { action(); }
        catch (Exception ex) { Record(root, name, ex); }
    }

    private static void Record(string root, string name, Exception error)
    {
        try
        {
            string logs = Path.Combine(root, "logs");
            Directory.CreateDirectory(logs);
            File.AppendAllText(Path.Combine(logs, "tkfm-startup.log"),
                $"{DateTimeOffset.Now:O} {name}: {error.GetBaseException().Message}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}