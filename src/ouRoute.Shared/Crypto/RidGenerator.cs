using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace ouRoute.Shared.Crypto;

/// <summary>
/// Generates and normalizes the device hardware identifier (RID) in XXXX-XXXX-XXXX format.
/// </summary>
public static class RidGenerator
{
    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";

    /// <summary>
    /// Reads HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid (64-bit view) and derives the RID.
    /// </summary>
    public static string GetCurrentDeviceRid()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var cryptoKey = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography", writable: false);
            var guid = cryptoKey?.GetValue("MachineGuid")?.ToString();
            if (!string.IsNullOrWhiteSpace(guid))
                return ComputeRidFromMachineGuid(guid.Trim());
        }
        catch
        {
            // Fallback below if registry access is restricted in a non-Windows/sandboxed test host
        }

        var fallbackSeed = $"{Environment.MachineName}|{Environment.UserName}|ouRoute";
        return ComputeRidFromMachineGuid(fallbackSeed);
    }

    /// <summary>
    /// Deterministically computes a 12-character XXXX-XXXX-XXXX RID from a MachineGuid string.
    /// </summary>
    public static string ComputeRidFromMachineGuid(string machineGuid)
    {
        if (string.IsNullOrWhiteSpace(machineGuid))
            throw new ArgumentException("MachineGuid cannot be empty.", nameof(machineGuid));

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(machineGuid.Trim()));
        Span<char> chars = stackalloc char[14];
        int outIdx = 0;
        for (int i = 0; i < 12; i++)
        {
            if (i > 0 && i % 4 == 0)
                chars[outIdx++] = '-';
            chars[outIdx++] = Alphabet[hash[i] % Alphabet.Length];
        }

        return new string(chars);
    }

    /// <summary>
    /// Normalizes user-entered RID to canonical uppercase XXXX-XXXX-XXXX, or throws if invalid.
    /// </summary>
    public static string Normalize(string rid)
    {
        if (!TryNormalize(rid, out var normalized))
            throw new FormatException("Неверный формат RID. Ожидается XXXX-XXXX-XXXX (12 символов 0-9, A-Z).");
        return normalized;
    }

    /// <summary>
    /// Attempts to normalize a RID string into XXXX-XXXX-XXXX.
    /// </summary>
    public static bool TryNormalize(string? rid, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rid))
            return false;

        Span<char> clean = stackalloc char[12];
        int count = 0;
        foreach (char c in rid.Trim().ToUpperInvariant())
        {
            if (c is '-' or ' ')
                continue;

            bool valid = (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z');
            if (!valid || count >= 12)
                return false;

            clean[count++] = c;
        }

        if (count != 12)
            return false;

        normalized = $"{new string(clean[..4])}-{new string(clean[4..8])}-{new string(clean[8..12])}";
        return true;
    }
}
