using System.Runtime.InteropServices;

internal static class InstallRootCompatibility
{
    private const string BaseDirectoryKey = "APP_CONTEXT_BASE_DIRECTORY";

    // MFAAvalonia 2.16.2 AppPaths.InstallRoot trims even the separator of a drive root.
    private static string FrontendRoot(string path) => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    internal static void Apply(string root, Action<string> report)
    {
        if (!OperatingSystem.IsWindows() || Path.IsPathFullyQualified(FrontendRoot(root))) return;

        var original = AppContext.GetData(BaseDirectoryKey);
        try
        {
            // Never resolve an ambiguous drive-relative path against the launcher's working directory.
            if (!Path.IsPathFullyQualified(root) || FrontendRoot(root) is not [var drive, ':'] || !char.IsAsciiLetter(drive))
                throw new IOException("无法确定助手所在的磁盘根目录");

            // D:\.\ remains D:\. after trimming. Leave the on-disk paths and current directory alone.
            AppContext.SetData(BaseDirectoryKey, Path.Join(root, @".\"));
            string dataRoot = FrontendRoot(AppContext.BaseDirectory);
            const string python = @"python\python.exe";
            if (!string.Equals(Path.GetFullPath(python, dataRoot), Path.GetFullPath(python, root),
                    StringComparison.OrdinalIgnoreCase))
                throw new IOException("兼容路径未指向原安装目录");
        }
        catch (Exception ex)
        {
            AppContext.SetData(BaseDirectoryKey, original);
            if (Environment.UserInteractive && !Environment.GetCommandLineArgs().Skip(1).Any(arg => arg is "--identify" or "--help" or "-h"))
                _ = Task.Run(() => ShowWarning(report));
            report("安装路径兼容失败：" + ex.Message);
            return;
        }
        report("已启用磁盘根目录兼容，使用原目录中的内置 Python。");
    }

    private static void ShowWarning(Action<string> report)
    {
        try
        {
            MessageBoxW(IntPtr.Zero,
                "无法解析助手安装目录，内置 Python 可能无法启动。请退出助手，将完整压缩包解压到独立文件夹（例如 D:\\TKFMaaR），再运行该目录中的 MFAAvalonia.exe。无需另装 Python。",
                "TKFMaaR · 安装路径提示", 0x30);
        }
        catch (Exception ex) { report("无法显示安装路径提示：" + ex.Message); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
