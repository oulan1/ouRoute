using System.Security.Cryptography;
using ouRoute.Shared.Crypto;
using ouRoute.Shared.Models;
using ouRoute.Shared.Services;
using Xunit;

namespace ouRoute.Tests;

public sealed class CoreTests
{
    [Theory]
    [InlineData(6, 10)]
    [InlineData(30, 49)]
    [InlineData(90, 137)]
    [InlineData(180, 248)]
    [InlineData(365, 410)]
    public void PricingFormula_MatchesSpecifiedPrices(int days, int expectedPrice)
    {
        var (price, savings) = PricingCalculator.CalculatePrice(days);
        Assert.Equal(expectedPrice, price);
        Assert.True(savings >= 0);
    }

    [Fact]
    public void RidGenerator_ProducesCanonicalFormatAndNormalizes()
    {
        string rid1 = RidGenerator.ComputeRidFromMachineGuid("a1b2c3d4-e5f6-7890-abcd-ef1234567890");
        string rid2 = RidGenerator.ComputeRidFromMachineGuid("a1b2c3d4-e5f6-7890-abcd-ef1234567890");

        Assert.Equal(rid1, rid2);
        Assert.Matches(@"^[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}$", rid1);

        string noHyphens = rid1.Replace("-", "").ToLowerInvariant();
        Assert.Equal(rid1, RidGenerator.Normalize(noHyphens));
        Assert.False(RidGenerator.TryNormalize("BAD-RID", out _));
    }

    [Fact]
    public void CompactTextCodec_RoundTripsRussianAndMixedUtf8Fallback()
    {
        const string russianNote = "Спасибо за поддержку! Работаем дальше без рекламы и ограничений, версия 1.0.";
        var encoded = CompactTextCodec.Encode(russianNote);
        Assert.False(encoded.IsUtf8Fallback); // 6-bit codec compresses Russian text smaller than UTF-8
        Assert.Equal(russianNote, CompactTextCodec.Decode(encoded.Bytes, encoded.IsUtf8Fallback));

        const string mixedWithEmoji = "Привет, Alex! 🚀 Тест #1 — 100% ok.";
        var encodedMixed = CompactTextCodec.Encode(mixedWithEmoji);
        Assert.Equal(mixedWithEmoji, CompactTextCodec.Decode(encodedMixed.Bytes, encodedMixed.IsUtf8Fallback));

        string maxLen = new('а', 200);
        var encodedMax = CompactTextCodec.Encode(maxLen);
        Assert.Equal(maxLen, CompactTextCodec.Decode(encodedMax.Bytes, encodedMax.IsUtf8Fallback));

        Assert.Throws<ArgumentException>(() => CompactTextCodec.Encode(new string('а', 201)));
    }

    [Fact]
    public void LicenseCodec_DefaultThankYouUsesZeroExtraBytes_AndDoesNotContainRid()
    {
        var (priv, pub) = LicenseCodec.GenerateEd25519KeyPair();
        string pubB64 = Convert.ToBase64String(pub);
        byte[] master = new byte[16];
        RandomNumberGenerator.Fill(master);

        const string rid = "ABCD-1234-EF90";
        string key = LicenseCodec.CreateKey(priv, rid, 30, master, customMessage: null);

        Assert.StartsWith("OUR1-", key);
        // Key must NOT embed the RID string
        Assert.DoesNotContain("ABCD", key, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("EF90", key, StringComparison.OrdinalIgnoreCase);

        byte[] raw = LicenseCodec.Base64UrlDecode(key["OUR1-".Length..]);
        Assert.Equal(LicenseCodec.BasePayloadLength + LicenseCodec.SignatureLength, raw.Length); // 27 + 64 = 91 bytes
        Assert.InRange(key.Length, 125, 130); // ~127 chars

        bool ok = LicenseCodec.TryVerifyAndDecode(key, rid, out var decoded, out string err, pubB64);
        Assert.True(ok, err);
        Assert.NotNull(decoded);
        Assert.Equal((ushort)30, decoded!.Days);
        Assert.Null(decoded.CustomMessage);
        Assert.Equal(master, decoded.ProMasterSecret);

        // Wrong RID must fail
        Assert.False(LicenseCodec.TryVerifyAndDecode(key, "ZZZZ-1234-EF90", out _, out _, pubB64));
    }

    [Fact]
    public void LicenseCodec_CustomMessage_PreservesTextAndRejectsTampering()
    {
        var (priv, pub) = LicenseCodec.GenerateEd25519KeyPair();
        string pubB64 = Convert.ToBase64String(pub);
        byte[] master = new byte[16];
        RandomNumberGenerator.Fill(master);

        const string rid = "9X2A-K0P1-77QW";
        const string msg = "Личная благодарность от ouForge! Пользуйся без ограничений.";
        string key = LicenseCodec.CreateKey(priv, rid, 90, master, msg);

        Assert.True(LicenseCodec.TryVerifyAndDecode(key, rid, out var decoded, out string err, pubB64), err);
        Assert.Equal(msg, decoded!.CustomMessage);
        Assert.Equal((ushort)90, decoded.Days);

        // Tamper a character in the middle of the Base64Url payload
        char[] chars = key.ToCharArray();
        chars[10] = chars[10] == 'A' ? 'B' : 'A';
        string tampered = new(chars);
        Assert.False(LicenseCodec.TryVerifyAndDecode(tampered, rid, out _, out _, pubB64));
    }

    [Fact]
    public void VaultCrypto_RoundTripsProxiesAndProStrategies_AndDetectsTampering()
    {
        byte[] master = new byte[16];
        RandomNumberGenerator.Fill(master);

        var proxies = new ProxyCatalog
        {
            Servers =
            [
                new ProxyServerEntry
                {
                    Id = "srv1",
                    Name = "Германия #1",
                    Country = "Германия",
                    CountryCode = "DE",
                    Host = "de1.example.com",
                    HttpPort = 3071,
                    Socks5Port = 3072,
                    Username = "u",
                    Password = "p"
                },
                new ProxyServerEntry
                {
                    Id = "srv2",
                    Name = "Нидерланды #1",
                    Country = "Нидерланды",
                    CountryCode = "NL",
                    Host = "nl.example.com",
                    HttpPort = null,
                    Socks5Port = 1080,
                    Username = "u2",
                    Password = "p2"
                }
            ]
        };

        string encProxies = VaultCrypto.EncryptJson(proxies, master);
        Assert.DoesNotContain("de1.example.com", encProxies);
        Assert.Contains("\"AES-256-GCM\"", encProxies);

        var decProxies = VaultCrypto.DecryptJson<ProxyCatalog>(encProxies, master);
        Assert.Equal(2, decProxies.Servers.Count);
        Assert.Null(decProxies.Servers[1].HttpPort);
        Assert.Equal(1080, decProxies.Servers[1].Socks5Port);

        var proStrategies = new StrategyCatalog
        {
            Strategies =
            [
                new DpiStrategy
                {
                    Id = "pro-01",
                    Name = "Pro 1 · Тест",
                    IsPro = true,
                    ArgumentsTemplate = "--wf-tcp-out=443"
                }
            ]
        };
        string encStrats = VaultCrypto.EncryptJson(proStrategies, master);
        var decStrats = VaultCrypto.DecryptJson<StrategyCatalog>(encStrats, master);
        Assert.Single(decStrats.Strategies);
        Assert.True(decStrats.Strategies[0].IsPro);

        // Wrong key fails
        byte[] wrongMaster = new byte[16];
        RandomNumberGenerator.Fill(wrongMaster);
        Assert.ThrowsAny<CryptographicException>(() => VaultCrypto.DecryptJson<ProxyCatalog>(encProxies, wrongMaster));
    }

    [Fact]
    public void ProxyNamingService_NumbersIndependentlyPerCountryAndRenumbersOnDelete()
    {
        var list = new List<ProxyServerEntry>();
        ProxyNamingService.AddAndRenumber(list, new ProxyServerEntry { Id = "a", Country = "Германия", CountryCode = "DE" });
        ProxyNamingService.AddAndRenumber(list, new ProxyServerEntry { Id = "b", Country = "Нидерланды", CountryCode = "NL" });
        ProxyNamingService.AddAndRenumber(list, new ProxyServerEntry { Id = "c", Country = "Германия", CountryCode = "DE" });
        ProxyNamingService.AddAndRenumber(list, new ProxyServerEntry { Id = "d", Country = "Германия", CountryCode = "DE" });

        Assert.Equal(["Германия #1", "Нидерланды #1", "Германия #2", "Германия #3"], list.Select(x => x.Name).ToArray());

        Assert.True(ProxyNamingService.RemoveAndRenumber(list, "a"));
        Assert.Equal(["Нидерланды #1", "Германия #1", "Германия #2"], list.Select(x => x.Name).ToArray());
        Assert.Equal("c", list[1].Id); // stable IDs preserved
    }

    [Fact]
    public void RedeemedKeyStore_PreventsReplay()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"ouroute_test_keys_{Guid.NewGuid():N}.dat");
        try
        {
            var store = new RedeemedKeyStore(tempFile, useRegistry: false);
            Assert.False(store.IsRedeemed("0102030405060708"));
            store.MarkRedeemed("0102030405060708");
            Assert.True(store.IsRedeemed("0102030405060708"));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void PacScriptGenerator_RoutesCorrectly()
    {
        string pacSelective = PacScriptGenerator.Generate(
            18080,
            ["openai.com", "chatgpt.com"],
            ["sberbank.ru", "steampowered.com"],
            proxyAllBrowserTraffic: false,
            activeUpstreamHost: "de1.example.com");

        Assert.Contains("var PROXY_ALL = false;", pacSelective);
        Assert.Contains("openai.com", pacSelective);
        Assert.Contains("sberbank.ru", pacSelective);
        Assert.Contains("de1.example.com", pacSelective);

        string pacAll = PacScriptGenerator.Generate(
            18080,
            ["openai.com"],
            ["sberbank.ru"],
            proxyAllBrowserTraffic: true);

        Assert.Contains("var PROXY_ALL = true;", pacAll);
    }

    [Fact]
    public void SubscriptionState_FormatsRemainingCountdown_DaysHoursMinutes()
    {
        var start = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var state = new SubscriptionState
        {
            Status = SubscriptionStatus.Active,
            DurationDays = 30,
            StartedAtUtc = start
        };

        var check = start.AddDays(3).AddHours(5).AddMinutes(18).AddSeconds(42);
        // 30d - (3d 5h 18m 42s) = 26d 18h 41m 18s
        Assert.Equal("26 дн. 18 ч. 41 мин.", state.FormatRemainingCountdown(check));
        Assert.Equal("0 дн. 00 ч. 00 мин.", state.FormatRemainingCountdown(start.AddDays(31)));
    }
}
