using System.Buffers.Binary;

namespace ouRoute.App.Services.TgWsProxy;

/// <summary>
/// Splits encrypted TCP bytes into discrete MTProto transport frames
/// matching plaintext Abridged or Intermediate/Padded-Intermediate message lengths.
/// </summary>
public sealed class TgMsgSplitter
{
    private readonly uint _proto;
    private readonly List<byte> _cipherBuf = new(4096);
    private readonly List<byte> _plainBuf = new(4096);
    private bool _disabled;

    public TgMsgSplitter(uint proto) => _proto = proto;

    public List<byte[]> Split(ReadOnlySpan<byte> cipherChunk, ReadOnlySpan<byte> plainChunk)
    {
        var parts = new List<byte[]>();
        if (cipherChunk.Length == 0)
            return parts;

        if (_disabled)
        {
            parts.Add(cipherChunk.ToArray());
            return parts;
        }

        _cipherBuf.AddRange(cipherChunk);
        _plainBuf.AddRange(plainChunk);

        int offset = 0;
        int bufLen = _cipherBuf.Count;
        while (offset < bufLen)
        {
            int? packetLen = NextPacketLength(offset, bufLen - offset);
            if (packetLen is null)
                break;

            if (packetLen.Value <= 0)
            {
                parts.Add(_cipherBuf.GetRange(offset, bufLen - offset).ToArray());
                offset = bufLen;
                _disabled = true;
                break;
            }

            parts.Add(_cipherBuf.GetRange(offset, packetLen.Value).ToArray());
            offset += packetLen.Value;
        }

        if (offset > 0)
        {
            _cipherBuf.RemoveRange(0, offset);
            _plainBuf.RemoveRange(0, offset);
        }

        return parts;
    }

    public byte[]? FlushRemainder()
    {
        if (_cipherBuf.Count == 0)
            return null;
        byte[] tail = _cipherBuf.ToArray();
        _cipherBuf.Clear();
        _plainBuf.Clear();
        return tail;
    }

    private int? NextPacketLength(int offset, int avail)
    {
        if (avail <= 0)
            return null;

        if (_proto == TgWsConstants.ProtoAbridged)
            return NextAbridgedLen(offset, avail);

        if (_proto is TgWsConstants.ProtoIntermediate or TgWsConstants.ProtoPaddedIntermediate)
            return NextIntermediateLen(offset, avail);

        return 0;
    }

    private int? NextAbridgedLen(int offset, int avail)
    {
        byte first = _plainBuf[offset];
        int payloadLen;
        int headerLen;
        if (first is 0x7F or 0xFF)
        {
            if (avail < 4) return null;
            int words = _plainBuf[offset + 1] | (_plainBuf[offset + 2] << 8) | (_plainBuf[offset + 3] << 16);
            payloadLen = words * 4;
            headerLen = 4;
        }
        else
        {
            payloadLen = (first & 0x7F) * 4;
            headerLen = 1;
        }

        if (payloadLen <= 0) return 0;
        int packetLen = headerLen + payloadLen;
        return avail < packetLen ? null : packetLen;
    }

    private int? NextIntermediateLen(int offset, int avail)
    {
        if (avail < 4) return null;
        Span<byte> b = [_plainBuf[offset], _plainBuf[offset + 1], _plainBuf[offset + 2], _plainBuf[offset + 3]];
        uint raw = BinaryPrimitives.ReadUInt32LittleEndian(b);
        int payloadLen = (int)(raw & 0x7FFFFFFF);
        if (payloadLen <= 0) return 0;
        int packetLen = 4 + payloadLen;
        return avail < packetLen ? null : packetLen;
    }
}
