using System.Windows;

namespace ouRoute.Installer;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var args = e.Args;
        bool silentUpdate = args.Any(a =>
            string.Equals(a, "--silent-update", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "/SILENT", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "/VERYSILENT", StringComparison.OrdinalIgnoreCase));

        if (silentUpdate)
        {
            string? targetDir = GetArgValue(args, "--target");
            int? waitPid = int.TryParse(GetArgValue(args, "--pid"), out int pid) ? pid : null;
            try
            {
                SetupOperations.RunSilentUpdate(targetDir, waitPid);
            }
            catch
            {
                // Best effort during silent self-update
            }
            Shutdown(0);
            return;
        }

        string exeName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? string.Empty);
        bool isUninstall = args.Any(a => string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase))
            || exeName.StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase);
        var win = new InstallerWindow(isUninstall);
        MainWindow = win;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        win.Show();
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
