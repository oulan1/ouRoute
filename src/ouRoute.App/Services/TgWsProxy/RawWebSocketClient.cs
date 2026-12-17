using System.Buffers;
using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace ouRoute.App.Services.TgWsProxy;

public sealed class WsHandshakeException : Exception
{
    public int StatusCode { get; }
    public WsHandshakeException(int statusCode, string message) : base($"HTTP {statusCode}: {message}")
        => StatusCode = statusCode;
}

/// <summary>
/// Raw TcpClient + SslStream RFC 6455 WebSocket client matching tg-ws-proxy's RawWebSocket:
/// connects by explicit IP with custom TLS SNI (for domain fronting) and manual HTTP/1.1 Upgrade.
/// </summary>
public sealed class RawWebSocketClient : IAsyncDisposable
{
    private const byte OpCont = 0x0;
    private const byte OpText = 0x1;
    private const byte OpBinary = 0x2;
    private const byte OpClose = 0x8;
    private const byte OpPing = 0x9;
    private const byte OpPong = 0xA;
    private const int MaxMessageLen = 16 * 1024 * 1024;

    private readonly TcpClient _tcp;
    private readonly Stream _stream;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly MemoryStream _fragBuffer = new();
    private volatile bool _closed;

    public DateTimeOffset CreatedUtc { get; } = DateTimeOffset.UtcNow;
    public bool IsStaleOrClosed => _closed || !_tcp.Connected;

    private RawWebSocketClient(TcpClient tcp, Stream stream)
    {
        _tcp = tcp;
        _stream = stream;
    }

    public static async Task<RawWebSocketClient> ConnectAsync(
        string connectHostOrIp,
        string httpHostDomain,
        TimeSpan timeout,
        string path = TgWsConstants.WsPath,
        string? customSni = null,
        bool secure = true,
        CancellationToken ct = default)
    {
        bool disableHostnameCheck = !string.IsNullOrWhiteSpace(customSni);
        string sni = string.IsNullOrWhiteSpace(customSni) ? httpHostDomain : customSni;
        int port = secure ? 443 : 80;

        var tcp = new TcpClient
        {
            NoDelay = true,
            ReceiveBufferSize = TgWsConstants.DefaultBufferSize,
            SendBufferSize = TgWsConstants.DefaultBufferSize
        };

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            if (System.Net.IPAddress.TryParse(connectHostOrIp, out var literalIp))
            {
                await tcp.ConnectAsync(literalIp, port, timeoutCts.Token);
            }
            else
            {
                var addrs = await System.Net.Dns.GetHostAddressesAsync(connectHostOrIp, timeoutCts.Token);
                var ipv4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                await tcp.ConnectAsync(ipv4 ?? addrs[0], port, timeoutCts.Token);
            }

            Stream activeStream;
            if (secure)
            {
                var ssl = new SslStream(
                    tcp.GetStream(),
                    leaveInnerStreamOpen: false,
                    (_, _, _, errors) => disableHostnameCheck || errors == SslPolicyErrors.None);

                var opts = new SslClientAuthenticationOptions
                {
                    TargetHost = sni,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http11]
                };
                await ssl.AuthenticateAsClientAsync(opts, timeoutCts.Token);
                activeStream = ssl;
            }
            else
            {
                activeStream = tcp.GetStream();
            }

            byte[] keyBytes = new byte[16];
            RandomNumberGenerator.Fill(keyBytes);
            string wsKey = Convert.ToBase64String(keyBytes);

            string req =
                $"GET {path} HTTP/1.1\r\n" +
                $"Host: {httpHostDomain}\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Key: {wsKey}\r\n" +
                "Sec-WebSocket-Version: 13\r\n" +
                "Sec-WebSocket-Protocol: binary\r\n" +
                "\r\n";

            byte[] reqBytes = Encoding.ASCII.GetBytes(req);
            await activeStream.WriteAsync(reqBytes, timeoutCts.Token);
            await activeStream.FlushAsync(timeoutCts.Token);

            string statusLine = await ReadHeaderLineAsync(activeStream, timeoutCts.Token)
                ?? throw new WsHandshakeException(0, "empty response");

            int statusCode = 0;
            string[] parts = statusLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
                int.TryParse(parts[1], out statusCode);

            // Drain remaining HTTP response headers cleanly before returning stream
            while (true)
            {
                string? line = await ReadHeaderLineAsync(activeStream, timeoutCts.Token);
                if (string.IsNullOrEmpty(line))
                    break;
            }

            if (statusCode != 101)
                throw new WsHandshakeException(statusCode, statusLine);

            return new RawWebSocketClient(tcp, activeStream);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public async Task SendBinaryAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        if (_closed) throw new IOException("WebSocket closed");
        byte[] frame = BuildMaskedFrame(OpBinary, payload.Span);
        await _sendLock.WaitAsync(ct);
        try
        {
            await _stream.WriteAsync(frame, ct);
            await _stream.FlushAsync(ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task SendBinaryBatchAsync(IReadOnlyList<byte[]> parts, CancellationToken ct = default)
    {
        if (_closed) throw new IOException("WebSocket closed");
        if (parts.Count == 1)
        {
            await SendBinaryAsync(parts[0], ct);
            return;
        }

        await _sendLock.WaitAsync(ct);
        try
        {
            foreach (byte[] part in parts)
            {
                byte[] frame = BuildMaskedFrame(OpBinary, part);
                await _stream.WriteAsync(frame, ct);
            }
            await _stream.FlushAsync(ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<byte[]?> ReceiveBinaryAsync(CancellationToken ct = default)
    {
        while (!_closed)
        {
            var (opcode, payload, fin) = await ReadFrameAsync(ct);

            if (opcode == OpClose)
            {
                _closed = true;
                try
                {
                    byte[] closePayload = payload.Length >= 2 ? payload[..2] : [];
                    byte[] closeFrame = BuildMaskedFrame(OpClose, closePayload);
                    await _sendLock.WaitAsync(ct);
                    try
                    {
                        await _stream.WriteAsync(closeFrame, ct);
                        await _stream.FlushAsync(ct);
                    }
                    finally
                    {
                        _sendLock.Release();
                    }
                }
                catch { }
                return null;
            }

            if (opcode == OpPing)
            {
                try
                {
                    byte[] pong = BuildMaskedFrame(OpPong, payload);
                    await _sendLock.WaitAsync(ct);
                    try
                    {
                        await _stream.WriteAsync(pong, ct);
                        await _stream.FlushAsync(ct);
                    }
                    finally
                    {
                        _sendLock.Release();
                    }
                }
                catch { }
                continue;
            }

            if (opcode == OpPong)
                continue;

            if (opcode is OpCont or OpText or OpBinary)
            {
                if (fin && _fragBuffer.Length == 0)
                    return payload;

                if (_fragBuffer.Length + payload.Length > MaxMessageLen)
                    throw new IOException("WebSocket message exceeded max length");

                _fragBuffer.Write(payload);
                if (!fin)
                    continue;

                byte[] full = _fragBuffer.ToArray();
                _fragBuffer.SetLength(0);
                return full;
            }
        }

        return null;
    }

    private async Task<(byte Opcode, byte[] Payload, bool Fin)> ReadFrameAsync(CancellationToken ct)
    {
        byte[] hdr = new byte[2];
        await ReadExactlyAsync(hdr, ct);
        bool fin = (hdr[0] & 0x80) != 0;
        byte opcode = (byte)(hdr[0] & 0x0F);
        bool masked = (hdr[1] & 0x80) != 0;
        ulong length = (ulong)(hdr[1] & 0x7F);

        if (length == 126)
        {
            byte[] ext = new byte[2];
            await ReadExactlyAsync(ext, ct);
            length = BinaryPrimitives.ReadUInt16BigEndian(ext);
        }
        else if (length == 127)
        {
            byte[] ext = new byte[8];
            await ReadExactlyAsync(ext, ct);
            length = BinaryPrimitives.ReadUInt64BigEndian(ext);
        }

        if (length > MaxMessageLen)
            throw new IOException($"WebSocket frame too large: {length}");

        int len = (int)length;
        byte[]? maskKey = null;
        if (masked)
        {
            maskKey = new byte[4];
            await ReadExactlyAsync(maskKey, ct);
        }

        byte[] payload = len == 0 ? [] : new byte[len];
        if (len > 0)
            await ReadExactlyAsync(payload, ct);

        if (maskKey is not null)
        {
            for (int i = 0; i < payload.Length; i++)
                payload[i] ^= maskKey[i & 3];
        }

        return (opcode, payload, fin);
    }

    private async Task ReadExactlyAsync(byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await _stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (n <= 0)
                throw new EndOfStreamException("Upstream WebSocket closed unexpectedly.");
            offset += n;
        }
    }

    private static byte[] BuildMaskedFrame(byte opcode, ReadOnlySpan<byte> data)
    {
        int len = data.Length;
        int hdrLen = len < 126 ? 2 : len < 65536 ? 4 : 10;
        byte[] frame = new byte[hdrLen + 4 + len];
        frame[0] = (byte)(0x80 | opcode);

        if (len < 126)
        {
            frame[1] = (byte)(0x80 | len);
        }
        else if (len < 65536)
        {
            frame[1] = 0x80 | 126;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), (ushort)len);
        }
        else
        {
            frame[1] = 0x80 | 127;
            BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(2, 8), (ulong)len);
        }

        Span<byte> mask = frame.AsSpan(hdrLen, 4);
        RandomNumberGenerator.Fill(mask);

        int payloadOffset = hdrLen + 4;
        for (int i = 0; i < len; i++)
            frame[payloadOffset + i] = (byte)(data[i] ^ mask[i & 3]);

        return frame;
    }

    private static async Task<string?> ReadHeaderLineAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>(128);
        byte[] single = new byte[1];
        while (bytes.Count < 8192)
        {
            int n = await stream.ReadAsync(single.AsMemory(0, 1), ct);
            if (n <= 0)
                return bytes.Count == 0 ? null : Encoding.UTF8.GetString(bytes.ToArray()).TrimEnd('\r');
            if (single[0] == (byte)'\n')
                return Encoding.UTF8.GetString(bytes.ToArray()).TrimEnd('\r');
            bytes.Add(single[0]);
        }
        return Encoding.UTF8.GetString(bytes.ToArray()).TrimEnd('\r');
    }

    public async ValueTask DisposeAsync()
    {
        if (!_closed)
        {
            _closed = true;
            try
            {
                byte[] closeFrame = BuildMaskedFrame(OpClose, []);
                if (await _sendLock.WaitAsync(300))
                {
                    try
                    {
                        await _stream.WriteAsync(closeFrame);
                        await _stream.FlushAsync();
                    }
                    finally
                    {
                        _sendLock.Release();
                    }
                }
            }
            catch { }
        }

        try { _stream.Dispose(); } catch { }
        try { _tcp.Dispose(); } catch { }
        _fragBuffer.Dispose();
        _sendLock.Dispose();
    }
}
