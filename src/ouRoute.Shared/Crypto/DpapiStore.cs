using System.Security.Cryptography;
using System.Text.Json;

namespace ouRoute.Shared.Crypto;

/// <summary>
/// Wraps Windows DPAPI (CurrentUser scope) for storing Pro secrets and anti-replay state.
/// </summary>
public static class DpapiStore
{
    public static void SaveProtectedJson<T>(string filePath, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(value);
        byte[] protectedBytes = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(filePath, protectedBytes);
    }

    public static T? LoadProtectedJson<T>(string filePath)
    {
        if (!File.Exists(filePath))
            return default;

        try
        {
            byte[] protectedBytes = File.ReadAllBytes(filePath);
            byte[] plain = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<T>(plain);
        }
        catch
        {
            return default;
        }
    }
}

/// <summary>
/// Anti-replay store saving redeemed KeyId hashes exclusively in a DPAPI-protected file (zero registry trace).
/// </summary>
public sealed class RedeemedKeyStore
{
    private readonly string _dpapiFilePath;

    public RedeemedKeyStore(string dpapiFilePath)
    {
        _dpapiFilePath = dpapiFilePath;
    }

    public bool IsRedeemed(string keyIdHex)
    {
        string normalized = keyIdHex.Trim().ToLowerInvariant();
        var set = DpapiStore.LoadProtectedJson<HashSet<string>>(_dpapiFilePath);
        return set is not null && set.Contains(normalized);
    }

    public void MarkRedeemed(string keyIdHex)
    {
        string normalized = keyIdHex.Trim().ToLowerInvariant();
        var set = DpapiStore.LoadProtectedJson<HashSet<string>>(_dpapiFilePath)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        set.Add(normalized);
        DpapiStore.SaveProtectedJson(_dpapiFilePath, set);
    }
}
