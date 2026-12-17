using System.Diagnostics;
using Microsoft.Win32;

namespace ouRoute.App.Services;

/// <summary>
/// Manages Windows Task Scheduler entry "ouForge\ouRoute" with Highest RunLevel (no UAC prompt on logon).
/// Also cleanly disables competing Zapret autostart entries when ouRoute autostart is enabled.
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

        DisableCompetingZapretAutostart();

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

    /// <summary>
    /// Disables competing Zapret / winws services, scheduled tasks, Run keys, and Startup shortcuts.
    /// </summary>
    public static bool DisableCompetingZapretAutostart()
    {
        bool changed = false;

        // 1. Disable zapret / zapret2 Windows services
        foreach (string svc in new[] { "zapret", "zapret2", "winws", "winws2" })
        {
            if (ServiceExists(svc))
            {
                RunQuiet("sc.exe", $"stop \"{svc}\"");
                if (RunQuiet("sc.exe", $"config \"{svc}\" start= disabled"))
                    changed = true;
            }
        }

        // 2. Remove scheduled tasks mentioning zapret or winws (excluding ouForge/ouRoute)
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = "/Query /FO CSV /V /NH",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p is not null)
            {
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(4000);
                foreach (string rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!rawLine.Contains("zapret", StringComparison.OrdinalIgnoreCase) &&
                        !rawLine.Contains("winws", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (rawLine.Contains("ouForge", StringComparison.OrdinalIgnoreCase) ||
                        rawLine.Contains("ouRoute", StringComparison.OrdinalIgnoreCase))
                        continue;

                    // CSV column 2 is TaskName (index 1 after splitting "\",\"")
                    var cols = rawLine.Split("\",\"");
                    if (cols.Length >= 2)
                    {
                        string taskName = cols[1].Trim('"').Trim();
                        if (!string.IsNullOrWhiteSpace(taskName) &&
                            !taskName.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase))
                        {
                            if (RunQuiet("schtasks.exe", $"/Delete /TN \"{taskName}\" /F"))
                                changed = true;
                        }
                    }
                }
            }
        }
        catch { }

        // 3. Clean HKCU Run entries referencing zapret / winws
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (runKey is not null)
            {
                foreach (string name in runKey.GetValueNames())
                {
                    string val = runKey.GetValue(name)?.ToString() ?? string.Empty;
                    if ((name.Contains("zapret", StringComparison.OrdinalIgnoreCase) ||
                         val.Contains("zapret", StringComparison.OrdinalIgnoreCase) ||
                         val.Contains("winws", StringComparison.OrdinalIgnoreCase)) &&
                        !name.Contains("ouRoute", StringComparison.OrdinalIgnoreCase) &&
                        !val.Contains("ouRoute", StringComparison.OrdinalIgnoreCase))
                    {
                        runKey.DeleteValue(name, throwOnMissingValue: false);
                        changed = true;
                    }
                }
            }
        }
        catch { }

        // 4. Clean Startup folder shortcuts/scripts referencing zapret / winws
        try
        {
            string startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (Directory.Exists(startupDir))
            {
                foreach (string file in Directory.EnumerateFiles(startupDir))
                {
                    string fname = Path.GetFileName(file);
                    if (fname.Contains("ouRoute", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (fname.Contains("zapret", StringComparison.OrdinalIgnoreCase) ||
                        fname.Contains("winws", StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(file); changed = true; } catch { }
                    }
                }
            }
        }
        catch { }

        return changed;
    }

    private static bool ServiceExists(string serviceName)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"query \"{serviceName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(2000);
            return p?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool RunQuiet(string exe, string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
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
}
