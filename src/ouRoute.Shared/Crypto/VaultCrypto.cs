using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ouRoute.Shared.Crypto;

public sealed class EncryptedEnvelope
{
    [JsonPropertyName("v")]
    public int V { get; set; } = 1;

    [JsonPropertyName("alg")]
    public string Alg { get; set; } = "AES-256-GCM";

    [JsonPropertyName("nonce")]
    public string Nonce { get; set; } = string.Empty;

    [JsonPropertyName("tag")]
    public string Tag { get; set; } = string.Empty;

    [JsonPropertyName("payload")]
    public string Payload { get; set; } = string.Empty;
}

/// <summary>
/// Encrypts and decrypts proxies.enc and pro_strategies.enc in memory via AES-256-GCM.
/// Key = SHA256(proMasterSecretBytes).
/// </summary>
public static class VaultCrypto
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static byte[] DeriveAesKey(ReadOnlySpan<byte> proMasterSecret)
    {
        if (proMasterSecret.Length != LicenseCodec.ProMasterSecretLength)
            throw new ArgumentException($"proMasterSecret должен быть ровно {LicenseCodec.ProMasterSecretLength} байт.");
        return SHA256.HashData(proMasterSecret);
    }

    public static string EncryptJson<T>(T value, ReadOnlySpan<byte> proMasterSecret)
    {
        byte[] aesKey = DeriveAesKey(proMasterSecret);
        byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOpts);
        byte[] nonce = new byte[12];
        byte[] tag = new byte[16];
        byte[] cipher = new byte[plainBytes.Length];

        RandomNumberGenerator.Fill(nonce);
        using (var gcm = new AesGcm(aesKey, tag.Length))
        {
            gcm.Encrypt(nonce, plainBytes, cipher, tag);
        }

        var envelope = new EncryptedEnvelope
        {
            V = 1,
            Alg = "AES-256-GCM",
            Nonce = Convert.ToBase64String(nonce),
            Tag = Convert.ToBase64String(tag),
            Payload = Convert.ToBase64String(cipher)
        };

        return JsonSerializer.Serialize(envelope, JsonOpts);
    }

    public static T DecryptJson<T>(string envelopeJson, ReadOnlySpan<byte> proMasterSecret)
    {
        var envelope = JsonSerializer.Deserialize<EncryptedEnvelope>(envelopeJson, JsonOpts)
            ?? throw new InvalidDataException("Не удалось разобрать зашифрованный контейнер.");

        if (envelope.V != 1 || !string.Equals(envelope.Alg, "AES-256-GCM", StringComparison.Ordinal))
            throw new InvalidDataException($"Неподдерживаемый формат контейнера: v={envelope.V}, alg={envelope.Alg}");

        byte[] aesKey = DeriveAesKey(proMasterSecret);
        byte[] nonce = Convert.FromBase64String(envelope.Nonce);
        byte[] tag = Convert.FromBase64String(envelope.Tag);
        byte[] cipher = Convert.FromBase64String(envelope.Payload);
        byte[] plain = new byte[cipher.Length];

        using (var gcm = new AesGcm(aesKey, tag.Length))
        {
            gcm.Decrypt(nonce, cipher, tag, plain);
        }

        return JsonSerializer.Deserialize<T>(plain, JsonOpts)
            ?? throw new InvalidDataException("Расшифрованный JSON пуст.");
    }
}
