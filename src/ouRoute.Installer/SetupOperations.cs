using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using ouRoute.Shared.Services;

namespace ouRoute.Installer;

public static class SetupOperations
{
    public const string UninstallRegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ouRoute";
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    public static string DefaultInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ouForge", "ouRoute");

    public static long GetRequiredDiskSpaceBytes()
    {
        long total = 0;
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            string? resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("payload.zip", StringComparison.OrdinalIgnoreCase));
            if (resName is not null)
            {
                using var stream = asm.GetManifestResourceStream(resName)!;
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                foreach (var entry in archive.Entries)
                    total += entry.Length;
            }

            string? selfExe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(selfExe) && File.Exists(selfExe))
                total += new FileInfo(selfExe).Length;
        }
        catch { }

        return total > 0 ? total : 85L * 1024 * 1024;
    }

    public static long? GetAvailableDiskSpaceBytes(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root)) return null;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    public static void StopRunningProcesses()
    {
        foreach (string name in new[] { "ouCore", "ouTunnel", "ouRoute" })
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        if (!p.HasExited)
                        {
                            p.Kill(entireProcessTree: true);
                            p.WaitForExit(3000);
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
        }
    }

    public static void InstallPayload(
        string installDir,
        bool desktopShortcut,
        bool startMenuShortcut,
        IProgress<(double Percent, string Stage)>? progress)
    {
        progress?.Report((10, "Остановка активных процессов..."));
        StopRunningProcesses();
        UnloadWinDivertIfRunning();
        RollbackPacIfOwned();

        Directory.CreateDirectory(installDir);
        progress?.Report((30, "Распаковка файлов ouRoute и ядра ouCore..."));

        var asm = Assembly.GetExecutingAssembly();
        string? resName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("payload.zip", StringComparison.OrdinalIgnoreCase));

        if (resName is null)
            throw new InvalidOperationException("В установщике отсутствует встроенный payload.zip.");

        using (var stream = asm.GetManifestResourceStream(resName)!)
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            int total = Math.Max(1, archive.Entries.Count);
            int done = 0;
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;

                string destPath = Path.GetFullPath(Path.Combine(installDir, entry.FullName));
                if (!destPath.StartsWith(Path.GetFullPath(installDir), StringComparison.OrdinalIgnoreCase))
                    continue;

                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                entry.ExtractToFile(destPath, overwrite: true);
                done++;
                progress?.Report((30 + 45.0 * done / total, $"Распаковка: {entry.Name}"));
            }
        }

        progress?.Report((80, "Регистрация деинсталлятора..."));
        string uninstallerPath = Path.Combine(installDir, "Uninstall.exe");
        string? selfExe = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(selfExe) && File.Exists(selfExe) &&
            !string.Equals(Path.GetFullPath(selfExe), Path.GetFullPath(uninstallerPath), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(selfExe, uninstallerPath, overwrite: true);
        }

        RegisterUninstallEntry(installDir, uninstallerPath);

        progress?.Report((92, "Создание ярлыков..."));
        string mainExe = Path.Combine(installDir, "ouRoute.exe");
        if (desktopShortcut)
            CreateShortcut(GetDesktopShortcutPath(), mainExe, installDir);
        if (startMenuShortcut)
            CreateShortcut(GetStartMenuShortcutPath(), mainExe, installDir);

        progress?.Report((100, "Установка завершена"));
    }

    public static void RunSilentUpdate(string? targetDir, int? waitPid)
    {
        if (waitPid.HasValue)
        {
            try
            {
                using var oldProc = Process.GetProcessById(waitPid.Value);
                oldProc.WaitForExit(12000);
            }
            catch { }
        }

        StopRunningProcesses();

        string installDir = !string.IsNullOrWhiteSpace(targetDir) ? targetDir : ResolveExistingInstallDir();
        Directory.CreateDirectory(installDir);

        var asm = Assembly.GetExecutingAssembly();
        string? resName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("payload.zip", StringComparison.OrdinalIgnoreCase));
        if (resName is null) return;

        using (var stream = asm.GetManifestResourceStream(resName)!)
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                string destPath = Path.GetFullPath(Path.Combine(installDir, entry.FullName));
                if (!destPath.StartsWith(Path.GetFullPath(installDir), StringComparison.OrdinalIgnoreCase))
                    continue;
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                entry.ExtractToFile(destPath, overwrite: true);
            }
        }

        string uninstallerPath = Path.Combine(installDir, "Uninstall.exe");
        string? selfExe = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(selfExe) && File.Exists(selfExe) &&
            !string.Equals(Path.GetFullPath(selfExe), Path.GetFullPath(uninstallerPath), StringComparison.OrdinalIgnoreCase))
        {
            try { File.Copy(selfExe, uninstallerPath, overwrite: true); } catch { }
        }

        RegisterUninstallEntry(installDir, uninstallerPath);

        string mainExe = Path.Combine(installDir, "ouRoute.exe");
        if (File.Exists(mainExe))
        {
            string cleanupArg = !string.IsNullOrWhiteSpace(selfExe) ? $"--cleanup-setup \"{selfExe}\"" : string.Empty;
            Process.Start(new ProcessStartInfo
            {
                FileName = mainExe,
                Arguments = cleanupArg,
                WorkingDirectory = installDir,
                UseShellExecute = true
            });
        }
    }

    public static void Uninstall(bool removeUserData, IProgress<(double Percent, string Stage)>? progress)
    {
        progress?.Report((15, "Остановка ouRoute, ouCore и драйвера WinDivert..."));
        StopRunningProcesses();
        UnloadWinDivertIfRunning();

        progress?.Report((35, "Удаление задачи автозапуска..."));
        RemoveAutostartTask();

        progress?.Report((55, "Проверка и откат системного PAC-прокси..."));
        RollbackPacIfOwned();

        progress?.Report((75, "Удаление ярлыков и записи реестра..."));
        TryDeleteFile(GetDesktopShortcutPath());
        TryDeleteFile(GetStartMenuShortcutPath());

        string installDir = ResolveExistingInstallDir();
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallRegKey, throwOnMissingSubKey: false); } catch { }

        progress?.Report((90, "Удаление файлов программы..."));
        string dataDir = AppPaths.DataDir;
        if (Directory.Exists(installDir))
        {
            foreach (string file in Directory.GetFiles(installDir))
            {
                if (string.Equals(Path.GetFileName(file), "Uninstall.exe", StringComparison.OrdinalIgnoreCase))
                    continue;
                TryDeleteFile(file);
            }

            string coreDir = Path.Combine(installDir, "core");
            if (Directory.Exists(coreDir))
            {
                try { Directory.Delete(coreDir, recursive: true); } catch { }
            }
        }

        if (removeUserData && Directory.Exists(dataDir))
        {
            try { Directory.Delete(dataDir, recursive: true); } catch { }
        }

        progress?.Report((100, "Удаление завершено"));

        // Schedule silent self-delete of Uninstall.exe (and installDir if empty)
        if (Directory.Exists(installDir))
        {
            string parentForge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ouForge");
            string cmd = removeUserData
                ? $"/c timeout /t 2 /nobreak >nul & rmdir /s /q \"{installDir}\" & rmdir \"{parentForge}\" 2>nul"
                : $"/c timeout /t 2 /nobreak >nul & del /f /q \"{Path.Combine(installDir, "Uninstall.exe")}\" & rmdir \"{installDir}\" 2>nul & rmdir \"{parentForge}\" 2>nul";
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = cmd,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
            }
            catch { }
        }
    }

    public static void UnloadWinDivertIfRunning()
    {
        if (!IsServiceInstalled("WinDivert") && !IsServiceInstalled("WinDivert14"))
            return;

        RunSc("stop WinDivert");
        RunSc("delete WinDivert");
        RunSc("stop WinDivert14");
        RunSc("delete WinDivert14");

        if (!IsServiceInstalled("WinDivert") && !IsServiceInstalled("WinDivert14"))
            return;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c sc stop WinDivert & sc delete WinDivert & sc stop WinDivert14 & sc delete WinDivert14",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(5000);
        }
        catch { }
    }

    private static bool IsServiceInstalled(string serviceName)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"query {serviceName}",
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

    private static void RunSc(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(2500);
        }
        catch { }
    }

    public static void LaunchInstalledApp(string installDir)
    {
        string exe = Path.Combine(installDir, "ouRoute.exe");
        if (File.Exists(exe))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = installDir,
                UseShellExecute = true
            });
        }
    }

    public static void ScheduleInstallerSelfDelete()
    {
        try
        {
            string? selfExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(selfExe) || !File.Exists(selfExe))
                return;
            if (string.Equals(Path.GetFileName(selfExe), "Uninstall.exe", StringComparison.OrdinalIgnoreCase))
                return;

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c ping 127.0.0.1 -n 3 >nul & del /f /q \"{selfExe}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch { }
    }

    private static string ResolveExistingInstallDir()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallRegKey, false);
            string? loc = key?.GetValue("InstallLocation")?.ToString();
            if (!string.IsNullOrWhiteSpace(loc))
                return loc;
        }
        catch { }

        string? selfDir = Path.GetDirectoryName(Environment.ProcessPath);
        return !string.IsNullOrWhiteSpace(selfDir) ? selfDir : DefaultInstallDir;
    }

    private static void RegisterUninstallEntry(string installDir, string uninstallerPath)
    {
        long sizeKb = 0;
        if (Directory.Exists(installDir))
        {
            foreach (var fi in new DirectoryInfo(installDir).GetFiles("*", SearchOption.AllDirectories))
            {
                if (fi.FullName.StartsWith(AppPaths.DataDir, StringComparison.OrdinalIgnoreCase))
                    continue;
                sizeKb += fi.Length / 1024;
            }
        }

        using var key = Registry.CurrentUser.CreateSubKey(UninstallRegKey, writable: true);
        if (key is null) return;
        string displayVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.1.7";
        key.SetValue("DisplayName", "ouRoute", RegistryValueKind.String);
        key.SetValue("Publisher", "ouForge", RegistryValueKind.String);
        key.SetValue("DisplayVersion", displayVersion, RegistryValueKind.String);
        key.SetValue("DisplayIcon", $"\"{Path.Combine(installDir, "ouRoute.exe")}\",0", RegistryValueKind.String);
        key.SetValue("InstallLocation", installDir, RegistryValueKind.String);
        key.SetValue("UninstallString", $"\"{uninstallerPath}\" --uninstall", RegistryValueKind.String);
        key.SetValue("EstimatedSize", (int)Math.Max(1024, sizeKb), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void RemoveAutostartTask()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = "/Delete /TN \"\\ouForge\\ouRoute\" /F",
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
        }
        catch { }
    }

    private static void RollbackPacIfOwned()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, writable: true);
            string? pac = key?.GetValue("AutoConfigURL")?.ToString();
            if (pac is not null && pac.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) &&
                pac.EndsWith("/proxy.pac", StringComparison.OrdinalIgnoreCase))
            {
                key!.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
                InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);
                InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
            }
        }
        catch { }
    }

    private static string GetDesktopShortcutPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "ouRoute.lnk");

    private static string GetStartMenuShortcutPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "ouForge", "ouRoute.lnk");

    private static void CreateShortcut(string lnkPath, string targetExe, string workingDir)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(lnkPath)!);
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            shortcut.TargetPath = targetExe;
            shortcut.WorkingDirectory = workingDir;
            shortcut.Description = "ouRoute by ouForge";
            shortcut.IconLocation = $"{targetExe},0";
            shortcut.Save();
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
