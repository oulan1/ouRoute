using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ouRoute.Shared.Models;
using ouRoute.Shared.Services;

namespace ouRoute.App.Services;

/// <summary>
/// Manages hidden ouCore.exe lifecycle, merged runtime lists, WinDivert cleanup, and Windows Job Object binding.
/// </summary>
public sealed class CoreEngineService : IDisposable
{
    private readonly AppLogger _logger;
    private readonly object _lock = new();
    private Process? _process;
    private IntPtr _jobHandle;

    public bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _process is not null && !_process.HasExited;
            }
        }
    }

    public event Action<string>? ProcessExitedUnexpectedly;

    public CoreEngineService(AppLogger logger)
    {
        _logger = logger;
        _jobHandle = CreateKillOnCloseJob();
    }

    public static string ResolveCoreDirectory()
    {
        string baseDir = AppContext.BaseDirectory;
        string installedCore = Path.Combine(baseDir, "core");
        if (File.Exists(Path.Combine(installedCore, "ouCore.exe")))
            return installedCore;

        // Dev fallback: walk up to repo root\core-assets
        DirectoryInfo? dir = new(baseDir);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "core-assets");
            if (File.Exists(Path.Combine(candidate, "ouCore.exe")))
                return candidate;
            dir = dir.Parent;
        }

        return installedCore;
    }

    public async Task StartAsync(
        DpiStrategy strategy,
        AppSettings settings,
        string? extraExcludeHost = null,
        CancellationToken ct = default,
        bool lightPerfFilter = false,
        bool unloadDriverBeforeStart = true)
    {
        Stop(unloadDriver: unloadDriverBeforeStart);
        StopCompetingZapret(_logger);
        KillOrphanCoreProcesses();

        string coreDir = ResolveCoreDirectory();
        string coreExe = Path.Combine(coreDir, "ouCore.exe");
        if (!File.Exists(coreExe))
            throw new FileNotFoundException($"Не найден модуль ядра: {coreExe}");

        bool effectiveGameFilter = !lightPerfFilter && settings.GameFilterEnabled;
        var runtimeLists = PrepareRuntimeLists(settings, extraExcludeHost, lightPerfFilter);
        string args = BuildArguments(strategy.ArgumentsTemplate, runtimeLists, effectiveGameFilter, lightPerfFilter);

        _logger.Info($"Запуск ouCore.exe ({strategy.Name}{(lightPerfFilter ? " · лёгкий фильтр" : "")})...");

        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            var psi = new ProcessStartInfo
            {
                FileName = coreExe,
                Arguments = args,
                WorkingDirectory = coreDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.Environment["LANG"] = "C.UTF-8";
            psi.Environment["LC_ALL"] = "C.UTF-8";

            var startupOutput = new StringBuilder();
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            bool isStarting = true;

            proc.OutputDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                lock (startupOutput) { if (startupOutput.Length < 2000) startupOutput.AppendLine(e.Data); }
                _logger.Info($"[core] {e.Data}");
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                lock (startupOutput) { if (startupOutput.Length < 2000) startupOutput.AppendLine(e.Data); }
                _logger.Warn($"[core] {e.Data}");
            };
            proc.Exited += (_, _) =>
            {
                int code = -1;
                try { code = proc.ExitCode; } catch { }
                lock (_lock)
                {
                    if (_process == proc)
                    {
                        _process = null;
                        if (!isStarting && code != 0)
                            ProcessExitedUnexpectedly?.Invoke($"ouCore.exe завершился с кодом {code}");
                    }
                }
            };

            if (!proc.Start())
                throw new InvalidOperationException("Не удалось запустить ouCore.exe.");

            AssignToJob(proc);
            lock (_lock)
            {
                _process = proc;
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            await Task.Delay(500, ct);

            bool exitedEarly = false;
            int exitCode = 0;
            try
            {
                exitedEarly = proc.HasExited;
                if (exitedEarly) exitCode = proc.ExitCode;
            }
            catch
            {
                exitedEarly = true;
            }

            isStarting = false;
            if (!exitedEarly)
            {
                _logger.Info($"ouCore.exe запущен (PID {proc.Id}).");
                return;
            }

            lock (_lock)
            {
                if (_process == proc) _process = null;
            }
            string details;
            lock (startupOutput) { details = startupOutput.ToString().Trim(); }
            try { proc.Dispose(); } catch { }

            bool transientInitFailure = exitCode == -1073741502 || exitCode == -1073741819 || string.IsNullOrWhiteSpace(details);
            if (attempt < maxAttempts && transientInitFailure)
            {
                _logger.Warn($"Повторный запуск ouCore.exe после сбоя инициализации (код {exitCode}, попытка {attempt + 1}/{maxAttempts})...");
                KillOrphanCoreProcesses();
                UnloadWinDivertDriver();
                await Task.Delay(450 * attempt, ct);
                continue;
            }

            string msg = string.IsNullOrWhiteSpace(details)
                ? $"ouCore.exe завершился сразу после запуска (код {exitCode}). Проверьте права администратора и драйвер WinDivert."
                : $"ouCore.exe завершился (код {exitCode}): {details}";
            throw new InvalidOperationException(msg);
        }
    }

    public void Stop(bool unloadDriver = true)
    {
        Process? proc;
        lock (_lock)
        {
            proc = _process;
            _process = null;
        }

        bool stoppedProcess = false;
        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                    stoppedProcess = true;
                }
            }
            catch (Exception ex)
            {
                _logger.Warn($"Ошибка остановки ouCore.exe: {ex.Message}");
            }
            finally
            {
                proc.Dispose();
            }

            _logger.Info("ouCore.exe остановлен.");
        }

        KillOrphanCoreProcesses();
        if (stoppedProcess)
            Thread.Sleep(180);
        if (unloadDriver)
            UnloadWinDivertDriver();
    }

    public static void UnloadWinDivertDriver()
    {
        foreach (string svc in new[] { "WinDivert", "WinDivert14" })
        {
            RunScQuiet($"stop {svc}");
            RunScQuiet($"delete {svc}");
        }
    }

    private static void RunScQuiet(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(2000);
        }
        catch { }
    }

    public static bool StopCompetingZapret(AppLogger? logger = null)
    {
        bool stoppedAny = false;

        foreach (string svc in new[] { "zapret", "zapret2", "winws", "winws2" })
        {
            if (IsServiceActive(svc))
            {
                RunScQuiet($"stop {svc}");
                stoppedAny = true;
            }
        }

        foreach (string procName in new[] { "winws", "winws2" })
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    try
                    {
                        if (!p.HasExited)
                        {
                            p.Kill(entireProcessTree: true);
                            p.WaitForExit(2000);
                            stoppedAny = true;
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
        }

        if (stoppedAny)
        {
            logger?.Info("Обнаружен запущенный Zapret (winws) — остановлен для запуска ouCore.exe.");
            UnloadWinDivertDriver();
            Thread.Sleep(250);
        }

        return stoppedAny;
    }

    private static bool IsServiceActive(string serviceName)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"query \"{serviceName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p is null) return false;
            string outText = p.StandardOutput.ReadToEnd();
            p.WaitForExit(2000);
            return p.ExitCode == 0 && outText.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static void KillOrphanCoreProcesses()
    {
        foreach (string procName in new[] { "ouCore", "ouTunnel" })
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    try
                    {
                        if (!p.HasExited)
                        {
                            p.Kill(entireProcessTree: true);
                            p.WaitForExit(1500);
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
        }
    }

    public static (int DomainCount, int IpCount) CountSyncedEntries()
    {
        var general = ParseListLines(SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedListGeneralPath, "list-general.txt"));
        var google = ParseListLines(SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedListGooglePath, "list-google.txt"));
        var proxy = ParseListLines(SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedProxyDomainsPath, "proxy-domains.txt"));
        var ipset = ParseListLines(SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedIpSetPath, "ipset.txt"));

        var mergedDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        mergedDomains.UnionWith(general);
        mergedDomains.UnionWith(google);
        mergedDomains.UnionWith(proxy);

        return (mergedDomains.Count, ipset.Count);
    }

    private sealed record RuntimeListPaths(
        string ListGeneral,
        string ListGeneralUser,
        string ListGoogle,
        string ListExclude,
        string ListExcludeUser,
        string IpSet,
        string IpSetExclude,
        string IpSetExcludeUser);

    private RuntimeListPaths PrepareRuntimeLists(AppSettings settings, string? extraExcludeHost, bool lightPerfFilter = false)
    {
        AppPaths.EnsureDataDirectories();
        string dir = AppPaths.RuntimeListsDir;

        var baseGeneral = ParseListLines(SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedListGeneralPath, "list-general.txt"));
        var customDpi = ParseListLines(File.ReadAllText(AppPaths.CustomDpiDomainsPath, Encoding.UTF8));
        var mergedGeneral = MergeDistinct(baseGeneral, customDpi);

        var listGoogle = ParseListLines(SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedListGooglePath, "list-google.txt"));

        var baseExclude = ParseListLines(SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedListExcludePath, "list-exclude.txt"));
        if (!string.IsNullOrWhiteSpace(extraExcludeHost))
            baseExclude.Add(extraExcludeHost.Trim().ToLowerInvariant());

        var ipsetExclude = ParseListLines(SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedIpSetExcludePath, "ipset-exclude.txt"));

        var effectiveIpSetMode = lightPerfFilter && settings.IpSetMode == IpSetMode.Any
            ? IpSetMode.Loaded
            : settings.IpSetMode;

        List<string> ipsetLines = effectiveIpSetMode switch
        {
            IpSetMode.Any => [],
            IpSetMode.None => ["203.0.113.113/32"],
            _ => MergeDistinct(
                ParseListLines(SettingsStore.ReadCachedOrFallbackText(AppPaths.CachedIpSetPath, "ipset.txt")),
                ParseListLines(File.ReadAllText(AppPaths.CustomIpSetPath, Encoding.UTF8)))
        };

        string pGeneral = Path.Combine(dir, "list-general.txt");
        string pGeneralUser = Path.Combine(dir, "list-general-user.txt");
        string pGoogle = Path.Combine(dir, "list-google.txt");
        string pExclude = Path.Combine(dir, "list-exclude.txt");
        string pExcludeUser = Path.Combine(dir, "list-exclude-user.txt");
        string pIpSet = Path.Combine(dir, "ipset-all.txt");
        string pIpSetEx = Path.Combine(dir, "ipset-exclude.txt");
        string pIpSetExUser = Path.Combine(dir, "ipset-exclude-user.txt");

        WriteLines(pGeneral, mergedGeneral.Count > 0 ? mergedGeneral : ["domain.example.abc"]);
        WriteLines(pGeneralUser, customDpi.Count > 0 ? customDpi : ["domain.example.abc"]);
        WriteLines(pGoogle, listGoogle.Count > 0 ? listGoogle : ["youtube.com"]);
        WriteLines(pExclude, baseExclude.Count > 0 ? baseExclude : ["domain.example.abc"]);
        WriteLines(pExcludeUser, ["domain.example.abc"]);
        WriteLines(pIpSet, ipsetLines); // Empty file means "any" in zapret2
        WriteLines(pIpSetEx, ipsetExclude);
        WriteLines(pIpSetExUser, ["203.0.113.113/32"]);

        return new RuntimeListPaths(
            ToShortPathIfAvailable(pGeneral),
            ToShortPathIfAvailable(pGeneralUser),
            ToShortPathIfAvailable(pGoogle),
            ToShortPathIfAvailable(pExclude),
            ToShortPathIfAvailable(pExcludeUser),
            ToShortPathIfAvailable(pIpSet),
            ToShortPathIfAvailable(pIpSetEx),
            ToShortPathIfAvailable(pIpSetExUser));
    }

    private static string BuildArguments(
        string template,
        RuntimeListPaths lists,
        bool gameFilterEnabled,
        bool lightPerfFilter = false)
    {
        // Relative to WorkingDirectory = coreDir, avoiding any non-ASCII user folder paths for Cygwin/Lua
        const string luaDir = @"lua\";
        const string binDir = @".\";
        string gamePorts = gameFilterEnabled ? "1024-65535" : "12";

        // Baked-in YouTube WS (ws-disorder) from zapret for gemini, using {LUA} path
        const string ytWsOptions =
            "--wf-tcp-empty=1 --ipcache-hostname=1 --lua-init=@\"{LUA}wssize-compensate.lua\" --lua-init=@\"{LUA}wssize-retry.lua\"";
        const string ytWsProfile =
            "--name=GooglevideoWS --filter-tcp=443 --hostlist-domains=googlevideo.com --payload=all --in-range=-s1 --lua-desync=wssize_first_retry --lua-desync=wssize_compensate --in-range=x --lua-desync=wssize:wsize=1:scale=1 --payload=tls_client_hello --lua-desync=multidisorder:pos=1,midsld-1:ip_id=zero --new";

        string result = template
            .Replace("{YT_WS_OPTIONS}", ytWsOptions)
            .Replace("{YT_WS_PROFILE}", ytWsProfile)
            .Replace("{BIN}", binDir)
            .Replace("{LUA}", luaDir)
            .Replace("{GAME_TCP}", gamePorts)
            .Replace("{GAME_UDP}", gamePorts)
            .Replace("{LIST_GENERAL}", lists.ListGeneral)
            .Replace("{LIST_GENERAL_USER}", lists.ListGeneralUser)
            .Replace("{LIST_GOOGLE}", lists.ListGoogle)
            .Replace("{LIST_EXCLUDE}", lists.ListExclude)
            .Replace("{LIST_EXCLUDE_USER}", lists.ListExcludeUser)
            .Replace("{IPSET}", lists.IpSet)
            .Replace("{IPSET_EXCLUDE}", lists.IpSetExclude)
            .Replace("{IPSET_EXCLUDE_USER}", lists.IpSetExcludeUser);

        if (lightPerfFilter)
        {
            result = System.Text.RegularExpressions.Regex.Replace(result, @"--wf-tcp-out=\S+", "--wf-tcp-out=80,443");
            result = System.Text.RegularExpressions.Regex.Replace(result, @"--wf-udp-out=\S+", "--wf-udp-out=443");
        }

        return result;
    }

    private static List<string> ParseListLines(string raw)
    {
        var list = new List<string>();
        foreach (string lineRaw in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = lineRaw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                continue;
            if (string.Equals(line, "domain.example.abc", StringComparison.OrdinalIgnoreCase))
                continue;
            list.Add(line);
        }
        return list;
    }

    private static List<string> MergeDistinct(IEnumerable<string> first, IEnumerable<string> second)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (string item in first.Concat(second))
        {
            if (seen.Add(item))
                result.Add(item);
        }
        return result;
    }

    private static void WriteLines(string path, IEnumerable<string> lines)
    {
        File.WriteAllLines(path, lines, new UTF8Encoding(false));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathName(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);

    private static string ToShortPathIfAvailable(string path)
    {
        try
        {
            var sb = new StringBuilder(512);
            uint len = GetShortPathName(path, sb, (uint)sb.Capacity);
            if (len > 0 && len < sb.Capacity)
                return sb.ToString();
        }
        catch { }
        return path;
    }

    #region Windows Job Object P/Invoke

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    private static IntPtr CreateKillOnCloseJob()
    {
        try
        {
            IntPtr job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                SetInformationJobObject(job, 9, ptr, (uint)size);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
            return job;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private void AssignToJob(Process proc)
    {
        if (_jobHandle != IntPtr.Zero)
        {
            try { AssignProcessToJobObject(_jobHandle, proc.Handle); }
            catch { }
        }
    }

    public void Dispose()
    {
        Stop();
        if (_jobHandle != IntPtr.Zero)
        {
            CloseHandle(_jobHandle);
            _jobHandle = IntPtr.Zero;
        }
    }

    #endregion
}
