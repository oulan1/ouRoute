using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ouRoute.Shared.Crypto;

/// <summary>
/// Stateful symmetric AES-256-CTR stream cipher matching OpenSSL / Python cryptography modes.CTR
/// (128-bit big-endian counter increment per 16-byte block).
/// </summary>
public sealed class Aes256CtrTransform : IDisposable
{
    private readonly Aes _aes;
    private readonly ICryptoTransform _ecbEncryptor;
    private readonly byte[] _counterBlock = new byte[16];
    private readonly byte[] _keystreamBlock = new byte[16];
    private int _keystreamOffset = 16; // force keystream generation on first byte

    public Aes256CtrTransform(byte[] key32, byte[] iv16)
    {
        if (key32.Length != 32)
            throw new ArgumentException("AES-256 key must be exactly 32 bytes.", nameof(key32));
        if (iv16.Length != 16)
            throw new ArgumentException("CTR IV must be exactly 16 bytes.", nameof(iv16));

        _aes = Aes.Create();
        _aes.KeySize = 256;
        _aes.Mode = CipherMode.ECB;
        _aes.Padding = PaddingMode.None;
        _aes.Key = key32;

        _ecbEncryptor = _aes.CreateEncryptor();
        Buffer.BlockCopy(iv16, 0, _counterBlock, 0, 16);
    }

    public byte[] Transform(ReadOnlySpan<byte> input)
    {
        byte[] output = new byte[input.Length];
        Transform(input, output);
        return output;
    }

    public void Transform(ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (output.Length < input.Length)
            throw new ArgumentException("Output span is smaller than input.", nameof(output));

        int pos = 0;
        while (pos < input.Length)
        {
            if (_keystreamOffset >= 16)
            {
                _ecbEncryptor.TransformBlock(_counterBlock, 0, 16, _keystreamBlock, 0);
                IncrementCounterBigEndian();
                _keystreamOffset = 0;
            }

            int chunk = Math.Min(16 - _keystreamOffset, input.Length - pos);
            for (int i = 0; i < chunk; i++)
                output[pos + i] = (byte)(input[pos + i] ^ _keystreamBlock[_keystreamOffset + i]);

            _keystreamOffset += chunk;
            pos += chunk;
        }
    }

    private void IncrementCounterBigEndian()
    {
        ulong lo = BinaryPrimitives.ReadUInt64BigEndian(_counterBlock.AsSpan(8, 8));
        ulong nextLo = lo + 1;
        BinaryPrimitives.WriteUInt64BigEndian(_counterBlock.AsSpan(8, 8), nextLo);
        if (nextLo == 0)
        {
            ulong hi = BinaryPrimitives.ReadUInt64BigEndian(_counterBlock.AsSpan(0, 8));
            BinaryPrimitives.WriteUInt64BigEndian(_counterBlock.AsSpan(0, 8), hi + 1);
        }
    }

    public void Dispose()
    {
        _ecbEncryptor.Dispose();
        _aes.Dispose();
        CryptographicOperations.ZeroMemory(_counterBlock);
        CryptographicOperations.ZeroMemory(_keystreamBlock);
    }
}
