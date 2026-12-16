using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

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
/// Anti-replay store saving redeemed KeyId hashes in both DPAPI file and HKCU registry.
/// </summary>
public sealed class RedeemedKeyStore
{
    private const string RegistryPath = @"Software\ouForge\ouRoute\RedeemedKeys";
    private readonly string _dpapiFilePath;
    private readonly bool _useRegistry;

    public RedeemedKeyStore(string dpapiFilePath, bool useRegistry = true)
    {
        _dpapiFilePath = dpapiFilePath;
        _useRegistry = useRegistry;
    }

    public bool IsRedeemed(string keyIdHex)
    {
        string normalized = keyIdHex.Trim().ToLowerInvariant();
        var set = DpapiStore.LoadProtectedJson<HashSet<string>>(_dpapiFilePath);
        if (set is not null && set.Contains(normalized))
            return true;

        if (_useRegistry)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: false);
                if (key?.GetValue(normalized) is not null)
                    return true;
            }
            catch
            {
                // Best-effort registry check
            }
        }

        return false;
    }

    public void MarkRedeemed(string keyIdHex)
    {
        string normalized = keyIdHex.Trim().ToLowerInvariant();
        var set = DpapiStore.LoadProtectedJson<HashSet<string>>(_dpapiFilePath) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        set.Add(normalized);
        DpapiStore.SaveProtectedJson(_dpapiFilePath, set);

        if (_useRegistry)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RegistryPath, writable: true);
                key?.SetValue(normalized, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), RegistryValueKind.String);
            }
            catch
            {
                // Best-effort registry persistence
            }
        }
    }
}
