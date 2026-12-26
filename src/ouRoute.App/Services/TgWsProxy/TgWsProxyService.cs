using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ouRoute.Shared.Crypto;

namespace ouRoute.App.Services.TgWsProxy;

/// <summary>
/// Native C# implementation of Telegram MTProto WebSocket Bridge Proxy (no Python/sidecar).
/// Mirrors tg-ws-proxy: obfuscated2 64-byte handshake, SHA256(prekey+secret) AES-256-CTR re-encryption,
/// pooled TLS/Domain-Fronted WebSockets to DC2/DC4, CF Proxy WS fallback, and raw TCP DC fallback.
/// </summary>
public sealed class TgWsProxyService : IDisposable
{
    private static readonly byte[] Zero64 = new byte[64];
    private static readonly int[] CfConnectTimeoutsMs = [3000, 3000, 5000, 5000, 10000];

    private readonly AppLogger _logger;
    private readonly object _lifecycleSync = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cfCooldownUntil = new();
    private readonly ConcurrentDictionary<(string Host, int Port), (int Fails, DateTimeOffset RetryAfter)> _tcpBackoff = new();
    private readonly ConcurrentDictionary<string, (string Ip, DateTimeOffset ExpiresUtc)> _dohCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _cfDomains = [.. TgWsConstants.DefaultCfProxyDomains];
    private readonly ConcurrentDictionary<int, string> _dcToCfDomain = new();

    private TcpListener? _listener;
    private TgWsPool? _wsPool;
    private CancellationTokenSource? _cts;
    private int _activeConnections;
    private int _tlsWins;
    private int _plainWins;
    private int _port = 1444;
    private volatile bool _compatMode;
    private byte[] _secretBytes = [];
    private string _secretHex = string.Empty;

    public bool IsRunning => _listener is not null && _cts is { IsCancellationRequested: false };
    public int Port => _port;
    public bool CompatMode => _compatMode;
    public int ActiveConnections => Volatile.Read(ref _activeConnections);
    public string? LastError { get; private set; }

    public event Action? StateChanged;

    public TgWsProxyService(AppLogger logger)
    {
        _logger = logger;
        ShuffleCfBalancer();
    }

    public string GetTgProxyUrl(int port, string secretHex) =>
        $"tg://proxy?server=127.0.0.1&port={port}&secret=dd{secretHex}";

    public Task StartAsync(int port, string secretHex, bool compatMode = false, CancellationToken ct = default)
    {
        Stop();
        LastError = null;

        try
        {
            byte[] secret = Convert.FromHexString(secretHex.Trim());
            if (secret.Length != 16)
                throw new ArgumentException("Secret TG Proxy должен быть длиной ровно 32 hex-символа (16 байт).");

            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Server.NoDelay = true;
            listener.Start(256);

            var cts = new CancellationTokenSource();
            var pool = new TgWsPool();

            lock (_lifecycleSync)
            {
                _port = port;
                _compatMode = compatMode;
                _secretHex = secretHex.Trim().ToLowerInvariant();
                _secretBytes = secret;
                _listener = listener;
                _cts = cts;
                _wsPool = pool;
                _cfCooldownUntil.Clear();
                _tcpBackoff.Clear();
            }

            if (!compatMode)
                pool.Warmup(isTestDc: false);
            _ = AcceptLoopAsync(listener, pool, secret, cts.Token);
            _ = RefreshCfDomainsFromGitHubAsync(cts.Token);

            _logger.Info($"TG WS Proxy запущен на 127.0.0.1:{port} (C# native{(compatMode ? ", усиленный режим ДНР/ТСПУ" : "")}).");
            StateChanged?.Invoke();
            return Task.CompletedTask;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            string msg = $"Порт {port} уже занят другой программой (возможно, запущен другой TG WS Proxy). Закройте его или выберите другой порт.";
            LastError = msg;
            _logger.Error($"Ошибка запуска TG WS Proxy: {msg}");
            Stop();
            StateChanged?.Invoke();
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _logger.Error($"Ошибка запуска TG WS Proxy: {ex.Message}");
            Stop();
            StateChanged?.Invoke();
            return Task.CompletedTask;
        }
    }

    public void Stop()
    {
        TcpListener? l;
        CancellationTokenSource? cts;
        TgWsPool? pool;

        lock (_lifecycleSync)
        {
            l = _listener;
            cts = _cts;
            pool = _wsPool;
            _listener = null;
            _cts = null;
            _wsPool = null;
        }

        if (l is null && cts is null && pool is null)
            return;

        try { cts?.Cancel(); } catch { }
        try { l?.Stop(); } catch { }
        if (pool is not null)
        {
            _ = Task.Run(async () =>
            {
                try { await pool.DisposeAsync(); } catch { }
            });
        }
        try { cts?.Dispose(); } catch { }

        _logger.Info("TG WS Proxy остановлен.");
        StateChanged?.Invoke();
    }

    private async Task AcceptLoopAsync(TcpListener listener, TgWsPool pool, byte[] secret, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, pool, secret, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                LastError = ex.Message;
                _logger.Warn($"TG WS Proxy listener завершён: {ex.Message}");
                StateChanged?.Invoke();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, TgWsPool pool, byte[] secret, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeConnections);
        try
        {
            client.NoDelay = true;
            client.ReceiveBufferSize = TgWsConstants.DefaultBufferSize;
            client.SendBufferSize = TgWsConstants.DefaultBufferSize;

            await using NetworkStream clientStream = client.GetStream();

            byte[] handshake = new byte[TgWsConstants.HandshakeLen];
            using (var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                hsCts.CancelAfter(TimeSpan.FromSeconds(10));
                if (!await ReadExactAsync(clientStream, handshake, hsCts.Token))
                    return;
            }

            if (!TryParseClientHandshake(handshake, secret, out int dc, out bool isMedia, out bool isTestDc, out uint protoTag, out byte[] clientDecPrekeyIv))
            {
                _logger.Warn("TG WS Proxy: некорректный MTProto handshake от клиента.");
                return;
            }

            int dcIdx = isMedia ? -dc : dc;
            byte[] relayInit = GenerateRelayInit(protoTag, dcIdx);

            using var cltDec = BuildClientDecryptor(clientDecPrekeyIv, secret);
            using var cltEnc = BuildClientEncryptor(clientDecPrekeyIv, secret);
            using var tgEnc = BuildRelayEncryptor(relayInit);
            using var tgDec = BuildRelayDecryptor(relayInit);

            var splitter = new TgMsgSplitter(protoTag);
            bool compatMode = _compatMode;

            if (compatMode && !isTestDc)
            {
                // Enhanced DNR/TSPU mode: race Cloudflare WS relays with DoH/Anycast first (avoids blackholed 149.154.167.220 timeouts)
                RawWebSocketClient? cfWs = await TryConnectCfFallbackAsync(dc, isMedia, preferParallelDoh: true, ct);
                if (cfWs is not null)
                {
                    await using (cfWs)
                    {
                        await cfWs.SendBinaryAsync(relayInit, ct);
                        await BridgeWebSocketAsync(clientStream, cfWs, cltDec, cltEnc, tgEnc, tgDec, splitter, ct);
                    }
                    return;
                }
            }

            // 1) Try pre-warmed direct WS pool (or fresh direct WS for DC2/DC4)
            RawWebSocketClient? ws = await pool.GetAsync(dc, isMedia, isTestDc, ct);
            if (ws is null && TgWsConstants.DcRedirects.ContainsKey(dc))
                ws = await pool.TryConnectDirectOnceAsync(dc, isMedia, isTestDc, ct);

            if (ws is not null)
            {
                await using (ws)
                {
                    await ws.SendBinaryAsync(relayInit, ct);
                    await BridgeWebSocketAsync(clientStream, ws, cltDec, cltEnc, tgEnc, tgDec, splitter, ct);
                }
                return;
            }

            // 2) Try Cloudflare proxy WebSocket fallback (kws{dc}.{cfDomain}) for non-test DCs
            if (!isTestDc && !compatMode)
            {
                RawWebSocketClient? cfWs = await TryConnectCfFallbackAsync(dc, isMedia, preferParallelDoh: false, ct);
                if (cfWs is not null)
                {
                    await using (cfWs)
                    {
                        await cfWs.SendBinaryAsync(relayInit, ct);
                        await BridgeWebSocketAsync(clientStream, cfWs, cltDec, cltEnc, tgEnc, tgDec, splitter, ct);
                    }
                    return;
                }
            }

            // 3) Fallback to raw TCP direct DC IP
            var ipTable = isTestDc ? TgWsConstants.DcTestIps : TgWsConstants.DcDefaultIps;
            if (ipTable.TryGetValue(dc, out string? fallbackIp))
            {
                await TryTcpFallbackAsync(clientStream, fallbackIp, 443, relayInit, cltDec, cltEnc, tgEnc, tgDec, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
        finally
        {
            Interlocked.Decrement(ref _activeConnections);
            try { client.Dispose(); } catch { }
        }
    }

    private static bool TryParseClientHandshake(
        byte[] handshake,
        byte[] secret,
        out int dcId,
        out bool isMedia,
        out bool isTestDc,
        out uint protoTag,
        out byte[] decPrekeyAndIv)
    {
        dcId = 0;
        isMedia = false;
        isTestDc = false;
        protoTag = 0;

        decPrekeyAndIv = handshake[TgWsConstants.SkipLen..(TgWsConstants.SkipLen + TgWsConstants.PrekeyLen + TgWsConstants.IvLen)];
        byte[] prekey = decPrekeyAndIv[..TgWsConstants.PrekeyLen];
        byte[] iv = decPrekeyAndIv[TgWsConstants.PrekeyLen..];

        byte[] keyInput = new byte[prekey.Length + secret.Length];
        Buffer.BlockCopy(prekey, 0, keyInput, 0, prekey.Length);
        Buffer.BlockCopy(secret, 0, keyInput, prekey.Length, secret.Length);
        byte[] decKey = SHA256.HashData(keyInput);

        using var ctr = new Aes256CtrTransform(decKey, iv);
        byte[] decrypted = ctr.Transform(handshake);

        protoTag = BinaryPrimitives.ReadUInt32BigEndian(decrypted.AsSpan(TgWsConstants.ProtoTagPos, 4));
        if (protoTag is not (TgWsConstants.ProtoAbridged or TgWsConstants.ProtoIntermediate or TgWsConstants.ProtoPaddedIntermediate))
            return false;

        short rawDc = BinaryPrimitives.ReadInt16LittleEndian(decrypted.AsSpan(TgWsConstants.DcIdxPos, 2));
        if (rawDc == 0) return false;

        isMedia = rawDc < 0;
        int absDc = Math.Abs((int)rawDc);
        if (absDc >= 10000)
        {
            isTestDc = true;
            absDc -= 10000;
        }
        dcId = absDc;
        return dcId > 0;
    }

    private static byte[] GenerateRelayInit(uint protoTag, int dcIdx)
    {
        byte[] rnd = new byte[TgWsConstants.HandshakeLen];
        do
        {
            RandomNumberGenerator.Fill(rnd);
        }
        while (TgWsConstants.IsReservedInitPrefix(rnd));

        byte[] encKey = rnd[TgWsConstants.SkipLen..(TgWsConstants.SkipLen + TgWsConstants.PrekeyLen)];
        byte[] encIv = rnd[(TgWsConstants.SkipLen + TgWsConstants.PrekeyLen)..(TgWsConstants.SkipLen + TgWsConstants.PrekeyLen + TgWsConstants.IvLen)];

        byte[] tailPlain = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(tailPlain.AsSpan(0, 4), protoTag);
        BinaryPrimitives.WriteInt16LittleEndian(tailPlain.AsSpan(4, 2), (short)dcIdx);
        RandomNumberGenerator.Fill(tailPlain.AsSpan(6, 2));

        using var enc = new Aes256CtrTransform(encKey, encIv);
        byte[] encFull = enc.Transform(rnd);

        byte[] result = (byte[])rnd.Clone();
        for (int i = 0; i < 8; i++)
        {
            byte keystreamByte = (byte)(encFull[56 + i] ^ rnd[56 + i]);
            result[56 + i] = (byte)(tailPlain[i] ^ keystreamByte);
        }

        return result;
    }

    private static Aes256CtrTransform BuildClientDecryptor(byte[] decPrekeyAndIv, byte[] secret)
    {
        byte[] keyInput = [.. decPrekeyAndIv[..TgWsConstants.PrekeyLen], .. secret];
        byte[] key = SHA256.HashData(keyInput);
        byte[] iv = decPrekeyAndIv[TgWsConstants.PrekeyLen..];
        var ctr = new Aes256CtrTransform(key, iv);
        Span<byte> scratch = stackalloc byte[64];
        ctr.Transform(Zero64, scratch);
        return ctr;
    }

    private static Aes256CtrTransform BuildClientEncryptor(byte[] decPrekeyAndIv, byte[] secret)
    {
        byte[] rev = (byte[])decPrekeyAndIv.Clone();
        Array.Reverse(rev);
        byte[] keyInput = [.. rev[..TgWsConstants.PrekeyLen], .. secret];
        byte[] key = SHA256.HashData(keyInput);
        byte[] iv = rev[TgWsConstants.PrekeyLen..];
        return new Aes256CtrTransform(key, iv);
    }

    private static Aes256CtrTransform BuildRelayEncryptor(byte[] relayInit)
    {
        byte[] key = relayInit[TgWsConstants.SkipLen..(TgWsConstants.SkipLen + TgWsConstants.KeyLen)];
        byte[] iv = relayInit[(TgWsConstants.SkipLen + TgWsConstants.KeyLen)..(TgWsConstants.SkipLen + TgWsConstants.KeyLen + TgWsConstants.IvLen)];
        var ctr = new Aes256CtrTransform(key, iv);
        Span<byte> scratch = stackalloc byte[64];
        ctr.Transform(Zero64, scratch);
        return ctr;
    }

    private static Aes256CtrTransform BuildRelayDecryptor(byte[] relayInit)
    {
        byte[] rev = relayInit[TgWsConstants.SkipLen..(TgWsConstants.SkipLen + TgWsConstants.KeyLen + TgWsConstants.IvLen)];
        Array.Reverse(rev);
        byte[] key = rev[..TgWsConstants.KeyLen];
        byte[] iv = rev[TgWsConstants.KeyLen..];
        return new Aes256CtrTransform(key, iv);
    }

    private static async Task BridgeWebSocketAsync(
        NetworkStream clientStream,
        RawWebSocketClient ws,
        Aes256CtrTransform cltDec,
        Aes256CtrTransform cltEnc,
        Aes256CtrTransform tgEnc,
        Aes256CtrTransform tgDec,
        TgMsgSplitter splitter,
        CancellationToken outerCt)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        var ct = linkedCts.Token;

        Task upTask = Task.Run(async () =>
        {
            byte[] buf = new byte[65536];
            byte[] plain = new byte[65536];
            byte[] outCipher = new byte[65536];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int n = await clientStream.ReadAsync(buf, ct);
                    if (n <= 0)
                    {
                        byte[]? tail = splitter.FlushRemainder();
                        if (tail is not null)
                            await ws.SendBinaryAsync(tail, ct);
                        break;
                    }

                    cltDec.Transform(buf.AsSpan(0, n), plain.AsSpan(0, n));
                    tgEnc.Transform(plain.AsSpan(0, n), outCipher.AsSpan(0, n));

                    var parts = splitter.Split(outCipher.AsSpan(0, n), plain.AsSpan(0, n));
                    if (parts.Count > 0)
                        await ws.SendBinaryBatchAsync(parts, ct);
                }
            }
            catch { }
        }, ct);

        Task downTask = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    byte[]? data = await ws.ReceiveBinaryAsync(ct);
                    if (data is null) break;

                    byte[] plain = new byte[data.Length];
                    byte[] toClient = new byte[data.Length];
                    tgDec.Transform(data, plain);
                    cltEnc.Transform(plain, toClient);

                    await clientStream.WriteAsync(toClient, ct);
                    await clientStream.FlushAsync(ct);
                }
            }
            catch { }
        }, ct);

        await Task.WhenAny(upTask, downTask);
        linkedCts.Cancel();
        await Task.WhenAll(upTask, downTask);
    }

    private async Task<RawWebSocketClient?> TryConnectCfFallbackAsync(int dc, bool isMedia, bool preferParallelDoh, CancellationToken ct)
    {
        var candidates = GetBalancedCfDomains(dc);
        if (preferParallelDoh)
        {
            var fast = await TryRaceCfBatchAsync(dc, isMedia, candidates, useTls: true, preferDoh: true, ct);
            if (fast is not null) return fast;

            var plain = await TryRaceCfBatchAsync(dc, isMedia, candidates, useTls: false, preferDoh: true, ct);
            if (plain is not null) return plain;
            return null;
        }

        int timeouts = 0;
        bool tlsFirst = Volatile.Read(ref _tlsWins) >= Volatile.Read(ref _plainWins);

        foreach (string baseDomain in candidates)
        {
            bool useTls = tlsFirst != ((timeouts & 1) == 1);
            string host = isMedia && dc != 203 ? $"kws{dc}-1.{baseDomain}" : $"kws{dc}.{baseDomain}";
            string cooldownKey = $"{baseDomain}:{useTls}";
            if (_cfCooldownUntil.TryGetValue(cooldownKey, out var until) && DateTimeOffset.UtcNow < until)
                continue;

            try
            {
                int timeoutMs = CfConnectTimeoutsMs[Math.Min(timeouts, CfConnectTimeoutsMs.Length - 1)];
                string target = await ResolveCfTargetAsync(host, preferDoh: false, ct);
                var ws = await RawWebSocketClient.ConnectAsync(
                    target, host,
                    TimeSpan.FromMilliseconds(timeoutMs),
                    TgWsConstants.WsPath,
                    customSni: null,
                    secure: useTls,
                    ct: ct);

                if (useTls) Interlocked.Increment(ref _tlsWins);
                else Interlocked.Increment(ref _plainWins);

                _dcToCfDomain[dc] = baseDomain;
                _cfCooldownUntil.TryRemove(cooldownKey, out _);
                return ws;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception)
            {
                _cfCooldownUntil[cooldownKey] = DateTimeOffset.UtcNow.AddSeconds(30);
                timeouts++;
                if (timeouts >= CfConnectTimeoutsMs.Length)
                    break;
            }
        }

        return null;
    }

    private async Task<RawWebSocketClient?> TryRaceCfBatchAsync(
        int dc,
        bool isMedia,
        List<string> candidates,
        bool useTls,
        bool preferDoh,
        CancellationToken outerCt)
    {
        var active = candidates
            .Where(d => !_cfCooldownUntil.TryGetValue($"{d}:{useTls}", out var until) || DateTimeOffset.UtcNow >= until)
            .Take(6)
            .ToList();
        if (active.Count == 0)
            active = candidates.Take(4).ToList();

        for (int offset = 0; offset < active.Count; offset += 3)
        {
            var batch = active.Skip(offset).Take(3).ToList();
            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            var tasks = batch.Select(async baseDomain =>
            {
                string host = isMedia && dc != 203 ? $"kws{dc}-1.{baseDomain}" : $"kws{dc}.{baseDomain}";
                try
                {
                    string target = await ResolveCfTargetAsync(host, preferDoh, raceCts.Token);
                    var ws = await RawWebSocketClient.ConnectAsync(
                        target, host,
                        TimeSpan.FromMilliseconds(3500),
                        TgWsConstants.WsPath,
                        customSni: null,
                        secure: useTls,
                        ct: raceCts.Token);
                    return (Domain: baseDomain, Ws: (RawWebSocketClient?)ws);
                }
                catch
                {
                    _cfCooldownUntil[$"{baseDomain}:{useTls}"] = DateTimeOffset.UtcNow.AddSeconds(25);
                    return (Domain: baseDomain, Ws: (RawWebSocketClient?)null);
                }
            }).ToList();

            RawWebSocketClient? winner = null;
            while (tasks.Count > 0)
            {
                var finished = await Task.WhenAny(tasks);
                tasks.Remove(finished);
                var res = await finished;
                if (res.Ws is not null)
                {
                    if (winner is null)
                    {
                        winner = res.Ws;
                        _dcToCfDomain[dc] = res.Domain;
                        _cfCooldownUntil.TryRemove($"{res.Domain}:{useTls}", out _);
                        raceCts.Cancel();
                    }
                    else
                    {
                        _ = res.Ws.DisposeAsync();
                    }
                }
            }

            if (winner is not null)
                return winner;
        }

        return null;
    }

    private async Task<string> ResolveCfTargetAsync(string host, bool preferDoh, CancellationToken ct)
    {
        if (_dohCache.TryGetValue(host, out var cached) && DateTimeOffset.UtcNow < cached.ExpiresUtc)
            return cached.Ip;

        if (!preferDoh)
        {
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(host, ct);
                var ipv4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (ipv4 is not null)
                {
                    string ip = ipv4.ToString();
                    _dohCache[host] = (ip, DateTimeOffset.UtcNow.AddMinutes(10));
                    return ip;
                }
            }
            catch { }
        }

        foreach (string dohUrl in new[]
        {
            $"https://1.1.1.1/dns-query?name={Uri.EscapeDataString(host)}&type=A",
            $"https://dns.google/resolve?name={Uri.EscapeDataString(host)}&type=A"
        })
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(2200) };
                using var req = new HttpRequestMessage(HttpMethod.Get, dohUrl);
                req.Headers.TryAddWithoutValidation("Accept", "application/dns-json");
                using var resp = await http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) continue;

                using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                if (doc.RootElement.TryGetProperty("Answer", out var answers) && answers.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ans in answers.EnumerateArray())
                    {
                        if (ans.TryGetProperty("type", out var t) && t.GetInt32() == 1 &&
                            ans.TryGetProperty("data", out var data))
                        {
                            string? ip = data.GetString();
                            if (!string.IsNullOrWhiteSpace(ip) && IPAddress.TryParse(ip, out _))
                            {
                                _dohCache[host] = (ip, DateTimeOffset.UtcNow.AddMinutes(10));
                                return ip;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        // Last resort: Cloudflare Anycast edge IP (HTTP Host & TLS SNI still carry the real domain)
        return TgWsConstants.CloudflareAnycastIps[Random.Shared.Next(TgWsConstants.CloudflareAnycastIps.Length)];
    }

    private async Task TryTcpFallbackAsync(
        NetworkStream clientStream,
        string dstIp,
        int port,
        byte[] relayInit,
        Aes256CtrTransform cltDec,
        Aes256CtrTransform cltEnc,
        Aes256CtrTransform tgEnc,
        Aes256CtrTransform tgDec,
        CancellationToken ct)
    {
        var key = (dstIp, port);
        if (_tcpBackoff.TryGetValue(key, out var st) && DateTimeOffset.UtcNow < st.RetryAfter)
            return;

        using var remote = new TcpClient { NoDelay = true };
        try
        {
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connCts.CancelAfter(TimeSpan.FromSeconds(10));
            await remote.ConnectAsync(dstIp, port, connCts.Token);

            await using NetworkStream remoteStream = remote.GetStream();
            await remoteStream.WriteAsync(relayInit, connCts.Token);
            await remoteStream.FlushAsync(connCts.Token);

            _tcpBackoff.TryRemove(key, out _);

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task upTask = Task.Run(async () =>
            {
                byte[] buf = new byte[65536];
                byte[] plain = new byte[65536];
                byte[] cipher = new byte[65536];
                try
                {
                    while (!linkedCts.IsCancellationRequested)
                    {
                        int n = await clientStream.ReadAsync(buf, linkedCts.Token);
                        if (n <= 0) break;
                        cltDec.Transform(buf.AsSpan(0, n), plain.AsSpan(0, n));
                        tgEnc.Transform(plain.AsSpan(0, n), cipher.AsSpan(0, n));
                        await remoteStream.WriteAsync(cipher.AsMemory(0, n), linkedCts.Token);
                        await remoteStream.FlushAsync(linkedCts.Token);
                    }
                }
                catch { }
            }, linkedCts.Token);

            Task downTask = Task.Run(async () =>
            {
                byte[] buf = new byte[65536];
                byte[] plain = new byte[65536];
                byte[] cipher = new byte[65536];
                try
                {
                    while (!linkedCts.IsCancellationRequested)
                    {
                        int n = await remoteStream.ReadAsync(buf, linkedCts.Token);
                        if (n <= 0) break;
                        tgDec.Transform(buf.AsSpan(0, n), plain.AsSpan(0, n));
                        cltEnc.Transform(plain.AsSpan(0, n), cipher.AsSpan(0, n));
                        await clientStream.WriteAsync(cipher.AsMemory(0, n), linkedCts.Token);
                        await clientStream.FlushAsync(linkedCts.Token);
                    }
                }
                catch { }
            }, linkedCts.Token);

            await Task.WhenAny(upTask, downTask);
            linkedCts.Cancel();
            await Task.WhenAll(upTask, downTask);
        }
        catch
        {
            var next = _tcpBackoff.AddOrUpdate(key,
                _ => (1, DateTimeOffset.UtcNow.AddSeconds(30)),
                (_, prev) =>
                {
                    int fails = prev.Fails + 1;
                    double sec = Math.Min(30.0 * Math.Pow(2, Math.Min(fails - 1, 7)), 3600.0);
                    return (fails, DateTimeOffset.UtcNow.AddSeconds(sec));
                });
        }
    }

    private List<string> GetBalancedCfDomains(int dc)
    {
        List<string> snapshot;
        lock (_cfDomains)
            snapshot = [.. _cfDomains];

        var list = new List<string>(snapshot.Count);
        if (_dcToCfDomain.TryGetValue(dc, out string? pinned) && snapshot.Contains(pinned))
            list.Add(pinned);

        var remaining = snapshot.Where(d => !string.Equals(d, pinned, StringComparison.OrdinalIgnoreCase)).ToList();
        Random.Shared.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(remaining));
        list.AddRange(remaining);
        return list;
    }

    private void ShuffleCfBalancer()
    {
        lock (_cfDomains)
        {
            foreach (int dc in new[] { 1, 2, 3, 4, 5, 203 })
                _dcToCfDomain[dc] = _cfDomains[Random.Shared.Next(_cfDomains.Count)];
        }
    }

    private async Task RefreshCfDomainsFromGitHubAsync(CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ouRoute-TgProxy/1.1");
            string? text = null;
            foreach (string url in new[]
            {
                "https://cdn.jsdelivr.net/gh/Flowseal/tg-ws-proxy@main/.github/cfproxy-domains.txt",
                "https://raw.githubusercontent.com/Flowseal/tg-ws-proxy/main/.github/cfproxy-domains.txt"
            })
            {
                try
                {
                    text = await http.GetStringAsync(url, ct);
                    if (!string.IsNullOrWhiteSpace(text)) break;
                }
                catch { }
            }
            if (string.IsNullOrWhiteSpace(text)) return;
            var parsed = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => !string.IsNullOrEmpty(l) && !l.StartsWith('#'))
                .Select(TgWsConstants.DecodeCfDomain)
                .Where(d => d.Contains('.'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (parsed.Count >= 3)
            {
                lock (_cfDomains)
                {
                    _cfDomains.Clear();
                    _cfDomains.AddRange(parsed);
                }
                ShuffleCfBalancer();
            }
        }
        catch { }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    public static int FindFreeLoopbackPort(int preferredPort, int maxTries = 25)
    {
        int start = preferredPort is >= 1024 and <= 65500 ? preferredPort + 1 : 1445;
        for (int p = start; p < Math.Min(65535, start + maxTries); p++)
        {
            try
            {
                using var probe = new TcpListener(IPAddress.Loopback, p);
                probe.Start();
                probe.Stop();
                return p;
            }
            catch { }
        }
        return preferredPort + 1;
    }

    public static string EnsureOrCreateSecret(string? existing)
    {
        if (!string.IsNullOrWhiteSpace(existing) && existing.Trim().Length == 32)
        {
            try
            {
                _ = Convert.FromHexString(existing.Trim());
                return existing.Trim().ToLowerInvariant();
            }
            catch { }
        }
        byte[] bytes = new byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public void Dispose() => Stop();
}
