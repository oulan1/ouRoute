using System.Text;

namespace ouRoute.Shared.Crypto;

/// <summary>
/// Lossless 6-bit Russian/punctuation text codec with automatic UTF-8 fallback.
/// </summary>
public static class CompactTextCodec
{
    public const int MaxCustomMessageChars = 200;

    private const int ShiftUpperCode = 62;
    private const int RawUtf8EscapeCode = 63;

    // 62 base symbols (indices 0..61): space, 33 lowercase Russian letters, 10 digits, 18 common symbols.
    private static readonly char[] Table =
    [
        ' ',
        'а', 'б', 'в', 'г', 'д', 'е', 'ё', 'ж', 'з', 'и', 'й',
        'к', 'л', 'м', 'н', 'о', 'п', 'р', 'с', 'т', 'у', 'ф',
        'х', 'ц', 'ч', 'ш', 'щ', 'ъ', 'ы', 'ь', 'э', 'ю', 'я',
        '0', '1', '2', '3', '4', '5', '6', '7', '8', '9',
        '.', ',', '!', '?', '-', '—', ':', ';', '(', ')', '/', '\n', '+', '"', '«', '»', '@', '%'
    ];

    private static readonly Dictionary<char, int> CharToCode = BuildReverseTable();

    private static Dictionary<char, int> BuildReverseTable()
    {
        var map = new Dictionary<char, int>(Table.Length);
        for (int i = 0; i < Table.Length; i++)
            map[Table[i]] = i;
        return map;
    }

    public readonly record struct EncodedText(bool IsUtf8Fallback, byte[] Bytes);

    /// <summary>
    /// Encodes a custom message (up to 200 chars), picking 6-bit packing or UTF-8 fallback automatically.
    /// </summary>
    public static EncodedText Encode(string text, bool forceUtf8 = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxCustomMessageChars)
            throw new ArgumentException($"Сообщение длиннее {MaxCustomMessageChars} символов ({text.Length}).", nameof(text));

        var utf8 = Encoding.UTF8.GetBytes(text);
        if (forceUtf8)
        {
            if (utf8.Length > byte.MaxValue)
                throw new ArgumentException("UTF-8 представление превышает 255 байт.", nameof(text));
            return new EncodedText(true, utf8);
        }

        var packed = PackSixBit(text);
        if (packed.Length <= byte.MaxValue && (packed.Length <= utf8.Length || utf8.Length > byte.MaxValue))
            return new EncodedText(false, packed);

        if (utf8.Length <= byte.MaxValue)
            return new EncodedText(true, utf8);

        throw new ArgumentException("Сообщение слишком велико для упаковки в 1-байтовую длину.", nameof(text));
    }

    /// <summary>
    /// Decodes either 6-bit packed bytes or UTF-8 fallback bytes back to exact original text.
    /// </summary>
    public static string Decode(ReadOnlySpan<byte> bytes, bool isUtf8Fallback)
    {
        if (isUtf8Fallback)
            return Encoding.UTF8.GetString(bytes);

        return UnpackSixBit(bytes);
    }

    public static byte[] PackSixBit(string text)
    {
        var writer = new BitWriter();
        writer.WriteBits((uint)text.Length, 8); // exact character count prevents trailing zero-padding ambiguity
        Span<byte> utf8Rune = stackalloc byte[4];

        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Utf16SequenceLength == 1)
            {
                char ch = (char)rune.Value;
                if (CharToCode.TryGetValue(ch, out int code))
                {
                    writer.WriteBits((uint)code, 6);
                    continue;
                }

                char lower = char.ToLowerInvariant(ch);
                if (lower != ch && CharToCode.TryGetValue(lower, out int lowerCode) && lowerCode is >= 1 and <= 33)
                {
                    writer.WriteBits(ShiftUpperCode, 6);
                    writer.WriteBits((uint)lowerCode, 6);
                    continue;
                }
            }

            int len = rune.EncodeToUtf8(utf8Rune);
            writer.WriteBits(RawUtf8EscapeCode, 6);
            writer.WriteBits((uint)(len - 1), 2);
            for (int i = 0; i < len; i++)
                writer.WriteBits(utf8Rune[i], 8);
        }

        return writer.ToArray();
    }

    public static string UnpackSixBit(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
            return string.Empty;

        var reader = new BitReader(data);
        int expectedUtf16Len = (int)reader.ReadBits(8);
        var sb = new StringBuilder(expectedUtf16Len);
        Span<byte> utf8Buf = stackalloc byte[4];

        while (sb.Length < expectedUtf16Len)
        {
            int code = (int)reader.ReadBits(6);
            if (code < Table.Length)
            {
                sb.Append(Table[code]);
            }
            else if (code == ShiftUpperCode)
            {
                int nextCode = (int)reader.ReadBits(6);
                if (nextCode < 1 || nextCode > 33)
                    throw new FormatException("Некорректный shift-токен в 6-битном сообщении.");
                sb.Append(char.ToUpperInvariant(Table[nextCode]));
            }
            else if (code == RawUtf8EscapeCode)
            {
                int len = (int)reader.ReadBits(2) + 1;
                for (int i = 0; i < len; i++)
                    utf8Buf[i] = (byte)reader.ReadBits(8);
                sb.Append(Encoding.UTF8.GetString(utf8Buf[..len]));
            }
        }

        return sb.ToString();
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = new();
        private int _currentByte;
        private int _bitPos;

        public void WriteBits(uint value, int bitCount)
        {
            for (int i = bitCount - 1; i >= 0; i--)
            {
                _currentByte = (_currentByte << 1) | (int)((value >> i) & 1u);
                _bitPos++;
                if (_bitPos == 8)
                {
                    _bytes.Add((byte)_currentByte);
                    _currentByte = 0;
                    _bitPos = 0;
                }
            }
        }

        public byte[] ToArray()
        {
            if (_bitPos > 0)
                _bytes.Add((byte)(_currentByte << (8 - _bitPos)));
            return [.. _bytes];
        }
    }

    private ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _byteIdx;
        private int _bitIdx;

        public BitReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _byteIdx = 0;
            _bitIdx = 0;
        }

        public uint ReadBits(int bitCount)
        {
            uint result = 0;
            for (int i = 0; i < bitCount; i++)
            {
                if (_byteIdx >= _data.Length)
                    throw new FormatException("Неожиданный конец 6-битного потока.");

                int bit = (_data[_byteIdx] >> (7 - _bitIdx)) & 1;
                result = (result << 1) | (uint)bit;
                _bitIdx++;
                if (_bitIdx == 8)
                {
                    _bitIdx = 0;
                    _byteIdx++;
                }
            }

            return result;
        }
    }
}
