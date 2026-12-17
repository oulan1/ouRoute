using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace ouRoute.Shared.Crypto;

public sealed record LicensePayload(
    ushort Days,
    byte[] KeyId,
    byte[] ProMasterSecret,
    string? CustomMessage,
    bool IsUtf8Fallback,
    DateOnly? ActivationExpiresOnUtc = null)
{
    public string KeyIdHex => Convert.ToHexString(KeyId).ToLowerInvariant();
}

/// <summary>
/// Generates and verifies compact offline Ed25519 Pro keys (OUR1-...).
/// Key string does NOT contain RID; Ed25519 signature binds payload || UTF8(normalizedRid).
/// Supports optional bit 2 (0x04) activation deadline encoded as UInt16 days since 2026-01-01 UTC.
/// </summary>
public static class LicenseCodec
{
    public const string KeyPrefix = "OUR1-";
    public const int KeyIdLength = 8;
    public const int ProMasterSecretLength = 16;
    public const int SignatureLength = 64;
    public const int BasePayloadLength = 1 + 2 + KeyIdLength + ProMasterSecretLength; // 27 bytes
    public static readonly DateOnly KeyExpiryEpochUtc = new(2026, 1, 1);

    public const string DefaultThankYouTitle = "Спасибо за поддержку ouRoute";
    public const string DefaultThankYouBody =
        "Ты только что активировал Pro — и реально помог независимому проекту жить дальше. Благодаря таким людям, как ты, мы оплачиваем быстрые серверы, обновляем обходы и держим всё без рекламы и лишнего мусора.\n\nДоступ уже открыт, а отсчёт дней начнётся только после первого успешного подключения. Приятного пользования!";
    public const string DefaultThankYouSignature = "— ouForge";

    public static (byte[] PrivateKey32, byte[] PublicKey32) GenerateEd25519KeyPair()
    {
        var gen = new Ed25519KeyPairGenerator();
        gen.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var kp = gen.GenerateKeyPair();
        var priv = ((Ed25519PrivateKeyParameters)kp.Private).GetEncoded();
        var pub = ((Ed25519PublicKeyParameters)kp.Public).GetEncoded();
        return (priv, pub);
    }

    /// <summary>
    /// Creates a signed single-use OUR1-... license key bound to targetRid.
    /// When activationExpiresOnUtc is set, bit 2 (0x04) + UInt16 expiresDay is included in the signed payload.
    /// </summary>
    public static string CreateKey(
        byte[] privateKey32,
        string targetRid,
        ushort days,
        byte[] proMasterSecret16,
        string? customMessage = null,
        DateOnly? activationExpiresOnUtc = null)
    {
        if (privateKey32.Length != 32)
            throw new ArgumentException("Приватный ключ Ed25519 должен быть ровно 32 байта.", nameof(privateKey32));
        if (proMasterSecret16.Length != ProMasterSecretLength)
            throw new ArgumentException($"proMasterSecret должен быть ровно {ProMasterSecretLength} байт.", nameof(proMasterSecret16));
        if (days == 0)
            throw new ArgumentOutOfRangeException(nameof(days), "Срок должен быть не менее 1 дня.");

        ushort? expiresDayValue = null;
        if (activationExpiresOnUtc.HasValue)
        {
            int diff = activationExpiresOnUtc.Value.DayNumber - KeyExpiryEpochUtc.DayNumber;
            if (diff is < 0 or > ushort.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(activationExpiresOnUtc), "Дата сгорания ключа вне допустимого диапазона.");
            expiresDayValue = (ushort)diff;
        }

        string normalizedRid = RidGenerator.Normalize(targetRid);
        byte[] keyId = new byte[KeyIdLength];
        RandomNumberGenerator.Fill(keyId);

        bool hasCustom = !string.IsNullOrWhiteSpace(customMessage);
        CompactTextCodec.EncodedText? encoded = hasCustom
            ? CompactTextCodec.Encode(customMessage!.Trim())
            : null;

        int payloadSize = BasePayloadLength
            + (expiresDayValue.HasValue ? 2 : 0)
            + (encoded.HasValue ? 1 + encoded.Value.Bytes.Length : 0);
        byte[] payload = new byte[payloadSize];

        byte flags = 0;
        if (encoded.HasValue)
        {
            flags |= 0x01;
            if (encoded.Value.IsUtf8Fallback)
                flags |= 0x02;
        }
        if (expiresDayValue.HasValue)
            flags |= 0x04;

        payload[0] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(1, 2), days);
        Buffer.BlockCopy(keyId, 0, payload, 3, KeyIdLength);
        Buffer.BlockCopy(proMasterSecret16, 0, payload, 3 + KeyIdLength, ProMasterSecretLength);

        int cursor = BasePayloadLength;
        if (expiresDayValue.HasValue)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(cursor, 2), expiresDayValue.Value);
            cursor += 2;
        }

        if (encoded.HasValue)
        {
            payload[cursor] = (byte)encoded.Value.Bytes.Length;
            Buffer.BlockCopy(encoded.Value.Bytes, 0, payload, cursor + 1, encoded.Value.Bytes.Length);
        }

        byte[] ridBytes = Encoding.UTF8.GetBytes(normalizedRid);
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(privateKey32, 0));
        signer.BlockUpdate(payload, 0, payload.Length);
        signer.BlockUpdate(ridBytes, 0, ridBytes.Length);
        byte[] signature = signer.GenerateSignature();

        byte[] full = new byte[payload.Length + SignatureLength];
        Buffer.BlockCopy(payload, 0, full, 0, payload.Length);
        Buffer.BlockCopy(signature, 0, full, payload.Length, SignatureLength);

        return KeyPrefix + Base64UrlEncode(full);
    }

    /// <summary>
    /// Validates Ed25519 signature against currentRid and decodes payload without revealing secret on failure.
    /// Does not check network time on its own (caller enforces ActivationExpiresOnUtc when non-null).
    /// </summary>
    public static bool TryVerifyAndDecode(
        string? rawKey,
        string currentRid,
        out LicensePayload? result,
        out string error,
        string? publicKeyBase64Override = null)
    {
        result = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rawKey))
        {
            error = "Введите ключ активации.";
            return false;
        }

        string trimmed = rawKey.Trim();
        if (!trimmed.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            error = "Ключ должен начинаться с префикса OUR1-.";
            return false;
        }

        if (!RidGenerator.TryNormalize(currentRid, out string normalizedRid))
        {
            error = "Некорректный RID устройства.";
            return false;
        }

        byte[] fullBytes;
        try
        {
            fullBytes = Base64UrlDecode(trimmed[KeyPrefix.Length..]);
        }
        catch
        {
            error = "Повреждённый формат ключа (ошибка декодирования).";
            return false;
        }

        if (fullBytes.Length < BasePayloadLength + SignatureLength)
        {
            error = "Ключ имеет недопустимую длину.";
            return false;
        }

        int payloadLen = fullBytes.Length - SignatureLength;
        ReadOnlySpan<byte> payload = fullBytes.AsSpan(0, payloadLen);
        ReadOnlySpan<byte> signature = fullBytes.AsSpan(payloadLen, SignatureLength);

        byte[] pubKeyBytes;
        try
        {
            string b64 = publicKeyBase64Override ?? OuRouteKeys.DefaultPublicEd25519KeyBase64;
            pubKeyBytes = Convert.FromBase64String(b64);
        }
        catch
        {
            error = "Ошибка конфигурации публичного ключа проверки.";
            return false;
        }

        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(pubKeyBytes, 0));
        verifier.BlockUpdate(payload.ToArray(), 0, payloadLen);
        var ridBytes = Encoding.UTF8.GetBytes(normalizedRid);
        verifier.BlockUpdate(ridBytes, 0, ridBytes.Length);

        if (!verifier.VerifySignature(signature.ToArray()))
        {
            error = "Ключ недействителен или выдан для другого устройства (RID).";
            return false;
        }

        byte flags = payload[0];
        bool hasCustomMessage = (flags & 0x01) != 0;
        bool isUtf8 = (flags & 0x02) != 0;
        bool hasExpiry = (flags & 0x04) != 0;

        ushort days = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(1, 2));
        if (days == 0)
        {
            error = "Ключ содержит некорректный срок подписки.";
            return false;
        }

        byte[] keyId = payload.Slice(3, KeyIdLength).ToArray();
        byte[] proMasterSecret = payload.Slice(3 + KeyIdLength, ProMasterSecretLength).ToArray();

        int cursor = BasePayloadLength;
        DateOnly? expiresOnUtc = null;
        if (hasExpiry)
        {
            if (payloadLen < cursor + 2)
            {
                error = "Ключ повреждён (отсутствует срок годности ключа).";
                return false;
            }
            ushort expiresDay = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(cursor, 2));
            expiresOnUtc = KeyExpiryEpochUtc.AddDays(expiresDay);
            cursor += 2;
        }

        string? customMessage = null;
        if (hasCustomMessage)
        {
            if (payloadLen < cursor + 1)
            {
                error = "Ключ повреждён (отсутствует длина сообщения).";
                return false;
            }

            int msgLen = payload[cursor];
            if (payloadLen != cursor + 1 + msgLen)
            {
                error = "Ключ повреждён (несоответствие длины сообщения).";
                return false;
            }

            try
            {
                customMessage = CompactTextCodec.Decode(payload.Slice(cursor + 1, msgLen), isUtf8);
            }
            catch
            {
                error = "Не удалось расшифровать текст благодарности в ключе.";
                return false;
            }
        }
        else if (payloadLen != cursor)
        {
            error = "Ключ повреждён (лишние байты в полезной нагрузке).";
            return false;
        }

        result = new LicensePayload(days, keyId, proMasterSecret, customMessage, isUtf8, expiresOnUtc);
        return true;
    }

    public static string Base64UrlEncode(ReadOnlySpan<byte> bytes)
    {
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    public static byte[] Base64UrlDecode(string input)
    {
        string padded = input
            .Replace('-', '+')
            .Replace('_', '/');

        int mod = padded.Length % 4;
        if (mod == 2) padded += "==";
        else if (mod == 3) padded += "=";

        return Convert.FromBase64String(padded);
    }
}
