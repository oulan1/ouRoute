using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ouRoute.Shared.Models;

namespace ouRoute.App.Services;

/// <summary>
/// Lightweight async local HTTP proxy (127.0.0.1:&lt;port&gt;) bridging browser requests
/// to upstream SOCKS5 (RFC 1928/1929 with remote DNS) or HTTP Basic CONNECT.
/// </summary>
public sealed class LocalProxyServer : IDisposable
{
    private readonly AppLogger _logger;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private ProxyServerEntry? _upstream;

    private long _bytesReceived;
    private long _bytesSent;
    private long _connectionsHandled;
    private long _lastWarnUnixSeconds;
    private int _loggedFirstSuccess;

    public int ListenPort { get; private set; }
    public bool IsRunning => _listener is not null;

    public long BytesReceived => Interlocked.Read(ref _bytesReceived);
    public long BytesSent => Interlocked.Read(ref _bytesSent);
    public long ConnectionsHandled => Interlocked.Read(ref _connectionsHandled);

    public LocalProxyServer(AppLogger logger)
    {
        _logger = logger;
    }

    public void Start(ProxyServerEntry upstream)
    {
        Stop();
        if (!upstream.HasSocks5 && !upstream.HasHttp)
            throw new InvalidOperationException("У выбранного прокси-сервера не указан ни SOCKS5, ни HTTP порт.");

        _upstream = upstream;
        Interlocked.Exchange(ref _loggedFirstSuccess, 0);
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(512);
        ListenPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _ = AcceptLoopAsync(_listener, _cts.Token);
        _logger.Info($"Локальный прокси-мост запущен -> {upstream.Name} ({upstream.PrimaryProtocolLabel}).");
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _listener = null;
        ListenPort = 0;
    }

    public static async Task<int?> MeasureLatencyMsAsync(ProxyServerEntry server, CancellationToken ct = default)
    {
        int? port = server.HasSocks5 ? server.Socks5Port : server.HttpPort;
        if (port is null) return null;

        var sw = Stopwatch.StartNew();
        try
        {
            using var client = new TcpClient();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromSeconds(4));
            await client.ConnectAsync(server.Host, port.Value, linked.Token);
            sw.Stop();
            return (int)Math.Max(1, sw.ElapsedMilliseconds);
        }
        catch
        {
            return null;
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            var upstreamServer = _upstream;
            if (upstreamServer is null) return;

            var clientStream = client.GetStream();
            var headerData = await ReadHttpHeaderAsync(clientStream, ct);
            if (headerData is null) return;

            var (method, targetHost, targetPort, firstLine, headersBlock, remainingBody) = headerData.Value;
            Interlocked.Increment(ref _connectionsHandled);

            TcpClient? upstreamClient = null;
            try
            {
                upstreamClient = await ConnectToTargetViaUpstreamAsync(upstreamServer, targetHost, targetPort, ct);
                upstreamClient.NoDelay = true;
                if (Interlocked.Exchange(ref _loggedFirstSuccess, 1) == 0)
                    _logger.Info($"Прокси-канал подтверждён ({targetHost}:{targetPort}).");
                var upStream = upstreamClient.GetStream();

                if (string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] established = "HTTP/1.1 200 Connection Established\r\nProxy-Agent: ouRoute\r\n\r\n"u8.ToArray();
                    await clientStream.WriteAsync(established, ct);
                    await clientStream.FlushAsync(ct);
                    if (remainingBody.Length > 0)
                    {
                        await upStream.WriteAsync(remainingBody, ct);
                        await upStream.FlushAsync(ct);
                        Interlocked.Add(ref _bytesSent, remainingBody.Length);
                    }
                }
                else
                {
                    // Rewrite absolute-form request URI to origin-form for upstream tunnel
                    string rewritten = RewritePlainHttpRequest(firstLine, headersBlock);
                    byte[] reqBytes = Encoding.ASCII.GetBytes(rewritten);
                    await upStream.WriteAsync(reqBytes, ct);
                    Interlocked.Add(ref _bytesSent, reqBytes.Length);
                    if (remainingBody.Length > 0)
                    {
                        await upStream.WriteAsync(remainingBody, ct);
                        Interlocked.Add(ref _bytesSent, remainingBody.Length);
                    }
                    await upStream.FlushAsync(ct);
                }

                await RelayBidirectionalAsync(clientStream, upStream, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                long prev = Interlocked.Read(ref _lastWarnUnixSeconds);
                if (nowSec - prev >= 5 && Interlocked.CompareExchange(ref _lastWarnUnixSeconds, nowSec, prev) == prev)
                    _logger.Warn($"Прокси-соединение ({targetHost}:{targetPort}): {ex.Message}");

                try
                {
                    byte[] badGw = "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n"u8.ToArray();
                    await clientStream.WriteAsync(badGw, ct);
                }
                catch { }
            }
            finally
            {
                upstreamClient?.Dispose();
            }
        }
    }

    private async Task<TcpClient> ConnectToTargetViaUpstreamAsync(
        ProxyServerEntry upstream,
        string targetHost,
        int targetPort,
        CancellationToken ct)
    {
        Exception? lastEx = null;

        if (upstream.HasSocks5)
        {
            try
            {
                return await ConnectViaSocks5Async(upstream.Host, upstream.Socks5Port!.Value, upstream.Username, upstream.Password, targetHost, targetPort, ct);
            }
            catch (Exception ex)
            {
                lastEx = ex;
                if (!upstream.HasHttp)
                    throw;
            }
        }

        if (upstream.HasHttp)
        {
            return await ConnectViaHttpUpstreamAsync(upstream.Host, upstream.HttpPort!.Value, upstream.Username, upstream.Password, targetHost, targetPort, ct);
        }

        throw lastEx ?? new InvalidOperationException("Нет доступного порта upstream-прокси.");
    }

    private static async Task<TcpClient> ConnectViaSocks5Async(
        string proxyHost,
        int proxyPort,
        string user,
        string pass,
        string targetHost,
        int targetPort,
        CancellationToken ct)
    {
        var tcp = new TcpClient();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
            var tok = timeoutCts.Token;

            await tcp.ConnectAsync(proxyHost, proxyPort, tok);
            tcp.NoDelay = true;
            var stream = tcp.GetStream();

            bool useAuth = !string.IsNullOrEmpty(user);
            byte[] greeting = useAuth ? [0x05, 0x02, 0x00, 0x02] : [0x05, 0x01, 0x00];
            await stream.WriteAsync(greeting, tok);

            byte[] methodResp = new byte[2];
            await stream.ReadExactlyAsync(methodResp, tok);
            if (methodResp[0] != 0x05)
                throw new IOException("Неверный ответ SOCKS5 handshake.");

            if (methodResp[1] == 0x02)
            {
                byte[] uBytes = Encoding.UTF8.GetBytes(user);
                byte[] pBytes = Encoding.UTF8.GetBytes(pass);
                byte[] authReq = new byte[3 + uBytes.Length + pBytes.Length];
                authReq[0] = 0x01;
                authReq[1] = (byte)uBytes.Length;
                Buffer.BlockCopy(uBytes, 0, authReq, 2, uBytes.Length);
                authReq[2 + uBytes.Length] = (byte)pBytes.Length;
                Buffer.BlockCopy(pBytes, 0, authReq, 3 + uBytes.Length, pBytes.Length);
                await stream.WriteAsync(authReq, tok);

                byte[] authResp = new byte[2];
                await stream.ReadExactlyAsync(authResp, tok);
                if (authResp[1] != 0x00)
                    throw new UnauthorizedAccessException("Ошибка авторизации SOCKS5.");
            }
            else if (methodResp[1] != 0x00)
            {
                throw new IOException($"SOCKS5 сервер отклонил метод авторизации (0x{methodResp[1]:X2}).");
            }

            // CONNECT with ATYP=0x01/0x04 for IP literals or ATYP=0x03 for remote DNS domain resolution
            byte[] req;
            if (IPAddress.TryParse(targetHost, out var ip))
            {
                byte[] ipBytes = ip.GetAddressBytes();
                byte atyp = ip.AddressFamily == AddressFamily.InterNetwork ? (byte)0x01 : (byte)0x04;
                req = new byte[6 + ipBytes.Length];
                req[0] = 0x05;
                req[1] = 0x01; // CONNECT
                req[2] = 0x00;
                req[3] = atyp;
                Buffer.BlockCopy(ipBytes, 0, req, 4, ipBytes.Length);
                req[4 + ipBytes.Length] = (byte)(targetPort >> 8);
                req[5 + ipBytes.Length] = (byte)(targetPort & 0xFF);
            }
            else
            {
                byte[] hostBytes = Encoding.ASCII.GetBytes(targetHost);
                req = new byte[7 + hostBytes.Length];
                req[0] = 0x05;
                req[1] = 0x01; // CONNECT
                req[2] = 0x00;
                req[3] = 0x03; // Domain
                req[4] = (byte)hostBytes.Length;
                Buffer.BlockCopy(hostBytes, 0, req, 5, hostBytes.Length);
                req[5 + hostBytes.Length] = (byte)(targetPort >> 8);
                req[6 + hostBytes.Length] = (byte)(targetPort & 0xFF);
            }
            await stream.WriteAsync(req, tok);

            byte[] hdr = new byte[4];
            await stream.ReadExactlyAsync(hdr, tok);
            if (hdr[1] != 0x00)
                throw new IOException($"SOCKS5 CONNECT ошибка: 0x{hdr[1]:X2}");

            int addrLen = hdr[3] switch
            {
                0x01 => 4,
                0x04 => 16,
                0x03 => (await ReadByteAsync(stream, tok)),
                _ => throw new IOException("Неизвестный ATYP в ответе SOCKS5.")
            };
            byte[] skip = new byte[addrLen + 2];
            await stream.ReadExactlyAsync(skip, tok);

            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static async Task<TcpClient> ConnectViaHttpUpstreamAsync(
        string proxyHost,
        int proxyPort,
        string user,
        string pass,
        string targetHost,
        int targetPort,
        CancellationToken ct)
    {
        var tcp = new TcpClient();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
            var tok = timeoutCts.Token;

            await tcp.ConnectAsync(proxyHost, proxyPort, tok);
            tcp.NoDelay = true;
            var stream = tcp.GetStream();

            var sb = new StringBuilder();
            sb.Append($"CONNECT {targetHost}:{targetPort} HTTP/1.1\r\n");
            sb.Append($"Host: {targetHost}:{targetPort}\r\n");
            if (!string.IsNullOrEmpty(user))
            {
                string creds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}"));
                sb.Append($"Proxy-Authorization: Basic {creds}\r\n");
            }
            sb.Append("\r\n");

            await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), tok);
            await stream.FlushAsync(tok);

            byte[] buf = new byte[2048];
            int total = 0;
            while (total < buf.Length)
            {
                int n = await stream.ReadAsync(buf.AsMemory(total), tok);
                if (n <= 0) throw new IOException("Upstream HTTP-прокси закрыл соединение.");
                total += n;
                string head = Encoding.ASCII.GetString(buf, 0, total);
                if (head.Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (!head.StartsWith("HTTP/1.1 200", StringComparison.OrdinalIgnoreCase) &&
                        !head.StartsWith("HTTP/1.0 200", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException($"Upstream HTTP CONNECT отклонён: {head.Split("\r\n")[0]}");
                    }
                    return tcp;
                }
            }

            throw new IOException("Заголовок ответа HTTP-прокси слишком длинный.");
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static async Task<int> ReadByteAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] b = new byte[1];
        await stream.ReadExactlyAsync(b, ct);
        return b[0];
    }

    private async Task RelayBidirectionalAsync(NetworkStream client, NetworkStream upstream, CancellationToken ct)
    {
        using var relayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var t1 = CopyCountingAsync(client, upstream, sent: true, relayCts);
        var t2 = CopyCountingAsync(upstream, client, sent: false, relayCts);
        await Task.WhenAll(t1, t2);
    }

    private async Task CopyCountingAsync(NetworkStream src, NetworkStream dst, bool sent, CancellationTokenSource relayCts)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
        var tok = relayCts.Token;
        try
        {
            while (true)
            {
                int read = await src.ReadAsync(buffer, tok);
                if (read <= 0)
                {
                    try { dst.Socket.Shutdown(SocketShutdown.Send); } catch { }
                    break;
                }
                await dst.WriteAsync(buffer.AsMemory(0, read), tok);
                if (sent)
                    Interlocked.Add(ref _bytesSent, read);
                else
                    Interlocked.Add(ref _bytesReceived, read);
            }
        }
        catch
        {
            // Abort paired half only on unexpected reset/error
            try { relayCts.Cancel(); } catch { }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<(string Method, string Host, int Port, string FirstLine, string HeadersBlock, byte[] Remaining)?> ReadHttpHeaderAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        byte[] buffer = new byte[32768];
        int total = 0;
        int headerEnd = -1;

        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (n <= 0) return null;
            total += n;

            headerEnd = IndexOfHeaderEnd(buffer.AsSpan(0, total));
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0) return null;

        string rawHeaders = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        int firstCrlf = rawHeaders.IndexOf("\r\n", StringComparison.Ordinal);
        if (firstCrlf <= 0) return null;

        string firstLine = rawHeaders[..firstCrlf];
        string headersBlock = rawHeaders[(firstCrlf + 2)..];
        string[] parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;

        string method = parts[0];
        string target = parts[1];
        string host;
        int port;

        if (string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            ParseHostPort(target, 443, out host, out port);
        }
        else if (Uri.TryCreate(target, UriKind.Absolute, out var uri))
        {
            host = uri.Host;
            port = uri.Port > 0 ? uri.Port : (uri.Scheme == "https" ? 443 : 80);
        }
        else
        {
            return null;
        }

        int bodyStart = headerEnd + 4;
        byte[] remaining = total > bodyStart ? buffer[bodyStart..total] : [];
        return (method, host, port, firstLine, headersBlock, remaining);
    }

    private static string RewritePlainHttpRequest(string firstLine, string headersBlock)
    {
        string[] parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3 && Uri.TryCreate(parts[1], UriKind.Absolute, out var uri))
            firstLine = $"{parts[0]} {uri.PathAndQuery} {parts[2]}";

        var filteredHeaders = headersBlock
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
            .Where(h => !h.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase) &&
                        !h.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase));

        return $"{firstLine}\r\n{string.Join("\r\n", filteredHeaders)}\r\nConnection: close\r\n\r\n";
    }

    private static void ParseHostPort(string input, int defaultPort, out string host, out int port)
    {
        int lastColon = input.LastIndexOf(':');
        if (lastColon > 0 && int.TryParse(input[(lastColon + 1)..], out int p))
        {
            host = input[..lastColon].Trim('[', ']');
            port = p;
        }
        else
        {
            host = input.Trim('[', ']');
            port = defaultPort;
        }
    }

    private static int IndexOfHeaderEnd(ReadOnlySpan<byte> span)
    {
        ReadOnlySpan<byte> marker = "\r\n\r\n"u8;
        return span.IndexOf(marker);
    }

    public void Dispose() => Stop();
}
