using System.Diagnostics;

namespace ouRoute.App.Services;

/// <summary>
/// Manages Windows Task Scheduler entry "ouForge\ouRoute" with Highest RunLevel (no UAC prompt on logon).
/// </summary>
public static class TaskSchedulerService
{
    public const string TaskName = @"\ouForge\ouRoute";

    public static bool IsAutostartEnabled()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{TaskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
            return p?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool SetAutostart(bool enable, bool performanceMode = false)
    {
        if (!enable)
            return RemoveAutostartTask();

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
            return false;

        string flag = performanceMode ? "--perf-autostart" : "--autostart";
        string tr = $"\\\"{exePath}\\\" {flag}";
        var psi = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = $"/Create /TN \"{TaskName}\" /TR \"{tr}\" /SC ONLOGON /RL HIGHEST /F",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var p = Process.Start(psi);
        p?.WaitForExit(4000);
        return p?.ExitCode == 0;
    }

    public static bool RemoveAutostartTask()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Delete /TN \"{TaskName}\" /F",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(4000);
            return p?.ExitCode == 0 || !IsAutostartEnabled();
        }
        catch
        {
            return false;
        }
    }
}
