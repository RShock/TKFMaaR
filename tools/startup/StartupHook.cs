internal static class StartupHook
{
    public static void Initialize()
    {
        string root = AppContext.BaseDirectory;
        Run(root, "InstallRoot", () => InstallRootCompatibility.Apply(root,
            message => Record(root, "InstallRoot", message)));
        try
        {
            AppDomain.CurrentDomain.SetData("TKFMaa.ExportErrorLogs", new Func<string, string, string>(ErrorLogExport.Create));
            AppDomain.CurrentDomain.SetData("TKFMaa.RevealErrorLogs", new Action<string>(ErrorLogExport.Reveal));
            AppDomain.CurrentDomain.SetData("TKFMaa.ResolveEmulatorConnection",
                new Func<string, string, string, bool, string, string, string[]>(EmulatorConnectionDefaults.Resolve));

            AppDomain.CurrentDomain.SetData("TKFMaa.FindEmulatorManagers", new Func<string[]>(EmulatorInventory.FindManagers));
            AppDomain.CurrentDomain.SetData("TKFMaa.ReadEmulatorInstances",
                new Func<string, int?, CancellationToken, Task<string>>(EmulatorInventory.Read));

            if (Environment.GetEnvironmentVariable("TKFM_ENABLE_BATTLE_ASSIST") == "1")
                Run(root, "BattleAxisIO", BattleAxisIO.Register);
            Run(root, "UserDataMigration", () => UserDataMigration.Apply(root,
                message => Record(root, "UserDataMigration", message)));
            Run(root, "DesktopWindowCompatibility", () =>
                DesktopWindowCompatibility.Start((module, error) => Record(root, module, error)));
            Run(root, "SharedAdb", () =>
            {
                if (OperatingSystem.IsWindows())
                    SharedAdbRecovery.Register(message => Record(root, "SharedAdb", message));
            });
            Run(root, "AdbRefreshGuard", () => AdbRefreshGuard.Start(
                message => Record(root, "AdbRefreshGuard", message)));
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

    private static void Record(string root, string name, Exception error) =>
        Record(root, name, error.GetBaseException().Message);

    private static void Record(string root, string name, string message)
    {
        try
        {
            string logs = Path.Combine(root, "logs");
            Directory.CreateDirectory(logs);
            File.AppendAllText(Path.Combine(logs, "tkfm-startup.log"),
                $"{DateTimeOffset.Now:O} {name}: {message}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}