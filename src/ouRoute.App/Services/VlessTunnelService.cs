using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using ouRoute.Shared.Models;
using ouRoute.Shared.Services;

namespace ouRoute.App.Services;

/// <summary>
/// Manages hidden xray-core (ouTunnel.exe) as a local HTTP proxy (127.0.0.1:&lt;port&gt;)
/// configured purely via stdin JSON in memory (zero plaintext secrets on disk, no TUN/VPN driver).
/// </summary>
public sealed class VlessTunnelService : IDisposable
{
    private readonly AppLogger _logger;
    private readonly object _sync = new();
    private Process? _process;
    private IntPtr _jobHandle;
    private bool _stoppingIntentionally;

    public int ListenPort { get; private set; }
    public ProxyServerEntry? ActiveServer { get; private set; }
    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public event Action<string>? UnexpectedExit;

    public VlessTunnelService(AppLogger logger)
    {
        _logger = logger;
        _jobHandle = CreateKillOnCloseJob();
    }

    public static string ResolveTunnelExePath() =>
        Path.Combine(CoreEngineService.ResolveCoreDirectory(), "ouTunnel.exe");

    public async Task StartAsync(ProxyServerEntry server, CancellationToken ct = default)
    {
        Stop();

        string exePath = ResolveTunnelExePath();
        if (!File.Exists(exePath))
            throw new FileNotFoundException($"Не найден туннельный движок {exePath}.", exePath);

        if (!VlessParser.TryParse(server.VlessUri, out var parsed, out string parseError) || parsed is null)
            throw new InvalidOperationException($"Некорректная VLESS-конфигурация сервера {server.Name}: {parseError}");

        int port = FindFreeTcpPort();
        string configJson = VlessParser.BuildXrayHttpConfigJson(parsed, port);

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = "run -c stdin:",
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var stderrLines = new List<string>();
        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (stderrLines)
            {
                if (stderrLines.Count < 16)
                    stderrLines.Add(e.Data.Trim());
            }
            if (e.Data.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                e.Data.Contains("failed", StringComparison.OrdinalIgnoreCase))
            {
                _logger.Warn($"ouTunnel: {e.Data.Trim()}");
            }
        };
        proc.OutputDataReceived += (_, _) => { };
        proc.Exited += (_, _) =>
        {
            bool notify = false;
            lock (_sync)
            {
                if (!_stoppingIntentionally && ReferenceEquals(_process, proc))
                    notify = true;
            }
            if (notify)
            {
                _logger.Warn($"Процесс ouTunnel.exe для {server.Name} неожиданно завершился.");
                UnexpectedExit?.Invoke($"Туннель ({server.Name}) неожиданно остановился.");
            }
        };

        lock (_sync)
        {
            _stoppingIntentionally = false;
            if (!proc.Start())
                throw new InvalidOperationException("Не удалось запустить процесс ouTunnel.exe.");

            _process = proc;
            ListenPort = port;
            ActiveServer = server;
            AssignToJob(proc);
        }

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        // Feed JSON strictly in memory via stdin without writing UUID/pbk to disk
        await proc.StandardInput.WriteAsync(configJson);
        await proc.StandardInput.FlushAsync(ct);
        proc.StandardInput.Close();

        bool ready = await WaitUntilPortOpenAsync(port, proc, TimeSpan.FromSeconds(4), ct);
        if (!ready)
        {
            string details;
            lock (stderrLines)
            {
                details = stderrLines.Count > 0 ? string.Join(" | ", stderrLines) : "таймаут запуска локального порта.";
            }
            Stop();
            throw new InvalidOperationException($"ouTunnel.exe не поднял локальный прокси ({details})");
        }

        _logger.Info($"VLESS-туннель запущен -> {server.Name} (127.0.0.1:{port}, {server.PrimaryProtocolLabel}).");
    }

    public void Stop()
    {
        Process? toStop;
        lock (_sync)
        {
            _stoppingIntentionally = true;
            toStop = _process;
            _process = null;
            ListenPort = 0;
            ActiveServer = null;
        }

        if (toStop is null)
            return;

        try
        {
            if (!toStop.HasExited)
            {
                toStop.Kill(entireProcessTree: true);
                toStop.WaitForExit(1500);
            }
        }
        catch { }
        finally
        {
            toStop.Dispose();
        }
    }

    public static async Task<int?> MeasureLatencyMsAsync(ProxyServerEntry server, int timeoutMs = 2500, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(server.Host) || server.Port <= 0)
            return null;

        try
        {
            using var client = new TcpClient();
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(timeoutMs);

            var sw = Stopwatch.StartNew();
            await client.ConnectAsync(server.Host, server.Port, linkedCts.Token);
            sw.Stop();
            return (int)Math.Max(1, sw.ElapsedMilliseconds);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Selects the lowest-latency reachable VLESS server from candidates (skipping excluded server IDs on failover).
    /// </summary>
    public static async Task<(ProxyServerEntry? Server, int? LatencyMs)> SelectBestServerAsync(
        IReadOnlyList<ProxyServerEntry> candidates,
        ISet<string>? excludeServerIds = null,
        CancellationToken ct = default)
    {
        var eligible = candidates
            .Where(s => s.HasValidVless && (excludeServerIds is null || !excludeServerIds.Contains(s.Id)))
            .ToList();

        if (eligible.Count == 0)
            return (null, null);

        var tasks = eligible.Select(async s => (Server: s, Latency: await MeasureLatencyMsAsync(s, 2200, ct)));
        var results = await Task.WhenAll(tasks);

        var best = results
            .Where(r => r.Latency.HasValue)
            .OrderBy(r => r.Latency!.Value)
            .FirstOrDefault();

        return best.Server is not null ? best : (eligible[0], null);
    }

    /// <summary>
    /// Verifies an actual HTTP response through the active local ouTunnel HTTP port (or fails cleanly).
    /// </summary>
    public async Task<(bool Success, int LatencyMs, string Info)> ProbeActiveHttpAsync(CancellationToken ct = default)
    {
        int port = ListenPort;
        if (port <= 0 || !IsRunning)
            return (false, 0, "Туннель не запущен");

        try
        {
            var handler = new SocketsHttpHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{port}"),
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                AllowAutoRedirect = false
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ouRoute-Probe/1.1");

            var sw = Stopwatch.StartNew();
            using var resp = await http.GetAsync("http://connectivitycheck.gstatic.com/generate_204", ct);
            sw.Stop();
            int code = (int)resp.StatusCode;
            return (code is >= 200 and < 400, (int)sw.ElapsedMilliseconds, $"HTTP {code}");
        }
        catch (Exception ex)
        {
            return (false, 0, ex.Message);
        }
    }

    private static int FindFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<bool> WaitUntilPortOpenAsync(int port, Process proc, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (proc.HasExited)
                return false;

            try
            {
                using var tcp = new TcpClient();
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(250);
                await tcp.ConnectAsync(IPAddress.Loopback, port, attemptCts.Token);
                return true;
            }
            catch
            {
                await Task.Delay(80, ct);
            }
        }
        return false;
    }

    #region Win32 Job Object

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
            info.BasicLimitInformation.LimitFlags = 0x2000;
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
