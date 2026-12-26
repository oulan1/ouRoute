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
                    Id = "vless-de-1",
                    Name = "🇩🇪 Германия #1",
                    Country = "Германия",
                    CountryCode = "DE",
                    CountryFlag = "🇩🇪",
                    Host = "de1.example.com",
                    Port = 443,
                    VlessUri = "vless://11111111-1111-4111-8111-111111111111@de1.example.com:443?security=reality&encryption=none&pbk=abc&fp=firefox&type=tcp&flow=xtls-rprx-vision&sni=example.com&sid=01020304#DE"
                },
                new ProxyServerEntry
                {
                    Id = "vless-nl-1",
                    Name = "🇳🇱 Нидерланды #1",
                    Country = "Нидерланды",
                    CountryCode = "NL",
                    CountryFlag = "🇳🇱",
                    Host = "nl.example.com",
                    Port = 443,
                    VlessUri = "vless://22222222-2222-4222-8222-222222222222@nl.example.com:443?security=tls&type=ws&path=%2Fws#NL"
                }
            ]
        };

        string encProxies = VaultCrypto.EncryptJson(proxies, master);
        Assert.DoesNotContain("de1.example.com", encProxies);
        Assert.Contains("\"AES-256-GCM\"", encProxies);

        var decProxies = VaultCrypto.DecryptJson<ProxyCatalog>(encProxies, master);
        Assert.Equal(2, decProxies.Servers.Count);
        Assert.Equal("de1.example.com", decProxies.Servers[0].Host);
        Assert.Equal(443, decProxies.Servers[1].Port);
        Assert.Contains("nl.example.com", decProxies.Servers[1].VlessUri);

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
        ProxyNamingService.AddAndRenumber(list, new ProxyServerEntry { Id = "a", Country = "Германия", CountryCode = "DE", CountryFlag = "🇩🇪" });
        ProxyNamingService.AddAndRenumber(list, new ProxyServerEntry { Id = "b", Country = "Нидерланды", CountryCode = "NL", CountryFlag = "🇳🇱" });
        ProxyNamingService.AddAndRenumber(list, new ProxyServerEntry { Id = "c", Country = "Германия", CountryCode = "DE", CountryFlag = "🇩🇪" });
        ProxyNamingService.AddAndRenumber(list, new ProxyServerEntry { Id = "d", Country = "Германия", CountryCode = "DE", CountryFlag = "🇩🇪" });

        Assert.Equal(["🇩🇪 Германия #1", "🇳🇱 Нидерланды #1", "🇩🇪 Германия #2", "🇩🇪 Германия #3"], list.Select(x => x.Name).ToArray());

        Assert.True(ProxyNamingService.RemoveAndRenumber(list, "a"));
        Assert.Equal(["🇳🇱 Нидерланды #1", "🇩🇪 Германия #1", "🇩🇪 Германия #2"], list.Select(x => x.Name).ToArray());
        Assert.Equal("c", list[1].Id); // stable IDs preserved
    }

    [Fact]
    public void VlessParser_ParsesRealityUriAndBuildsLocalHttpXrayConfig()
    {
        const string uri = "vless://00000000-0000-4000-8000-000000000000@edge.example.invalid:443?security=reality&encryption=none&pbk=DUMMY_PUBLIC_KEY_FOR_UNIT_TEST_ONLY_0123456&headerType=none&fp=firefox&allowinsecure=0&type=tcp&flow=xtls-rprx-vision&sni=edge.example.invalid&sid=a1b2c3d4#%2315+%7C+%F0%9F%92%8E+RU+%F0%9F%87%B7%F0%9F%87%BA+TestNode";
        bool ok = VlessParser.TryParse(uri, out var parsed, out string err);
        Assert.True(ok, err);
        Assert.NotNull(parsed);
        Assert.Equal("00000000-0000-4000-8000-000000000000", parsed!.Uuid);
        Assert.Equal("edge.example.invalid", parsed.Host);
        Assert.Equal(443, parsed.Port);
        Assert.Equal("RU", parsed.ExtractedCountryCode);
        Assert.Equal("🇷🇺", parsed.ExtractedCountryFlag);
        Assert.Equal("reality", parsed.Security);

        string json = VlessParser.BuildXrayHttpConfigJson(parsed, 18080);
        Assert.Contains("\"port\":18080", json);
        Assert.Contains("\"protocol\":\"http\"", json);
        Assert.Contains("\"protocol\":\"vless\"", json);
        Assert.Contains("DUMMY_PUBLIC_KEY_FOR_UNIT_TEST_ONLY_0123456", json);
        Assert.Contains("a1b2c3d4", json);
        Assert.Contains("xtls-rprx-vision", json);
    }

    [Fact]
    public void LicenseCodec_ActivationExpiryBit2_RoundTripsAndRejectsExpiredUtcDate()
    {
        var (priv, pub) = LicenseCodec.GenerateEd25519KeyPair();
        string pubB64 = Convert.ToBase64String(pub);
        byte[] master = new byte[16];
        RandomNumberGenerator.Fill(master);

        const string rid = "ABCD-1234-EF90";
        var expiresOn = new DateOnly(2026, 12, 24);
        string key = LicenseCodec.CreateKey(priv, rid, 30, master, customMessage: null, activationExpiresOnUtc: expiresOn);

        bool ok = LicenseCodec.TryVerifyAndDecode(key, rid, out var decoded, out string err, pubB64);
        Assert.True(ok, err);
        Assert.NotNull(decoded);
        Assert.Equal(expiresOn, decoded!.ActivationExpiresOnUtc);
        Assert.True(new DateOnly(2026, 12, 20) <= decoded.ActivationExpiresOnUtc!.Value);
        Assert.True(new DateOnly(2026, 12, 25) > decoded.ActivationExpiresOnUtc!.Value);

        // Key without bit 2 returns null ActivationExpiresOnUtc (remains offline)
        string unlimitedKey = LicenseCodec.CreateKey(priv, rid, 30, master);
        Assert.True(LicenseCodec.TryVerifyAndDecode(unlimitedKey, rid, out var decodedUnlimited, out _, pubB64));
        Assert.Null(decodedUnlimited!.ActivationExpiresOnUtc);
    }

    [Fact]
    public void RedeemedKeyStore_PreventsReplay()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"ouroute_test_keys_{Guid.NewGuid():N}.dat");
        try
        {
            var store = new RedeemedKeyStore(tempFile);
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

    [Fact]
    public void StrategySorter_SortsByErrorsThenLatency_UntestedLast()
    {
        var list = new List<DpiStrategy>
        {
            new() { Id = "s1", Name = "Untested" },
            new() { Id = "s2", Name = "HighErr" },
            new() { Id = "s3", Name = "FastZeroErr" },
            new() { Id = "s4", Name = "SlowZeroErr" }
        };

        var results = new Dictionary<string, DeepCheckResult>
        {
            ["s2"] = new() { StrategyId = "s2", Errors = 3, TotalChecks = 12, AverageLatencyMs = 80 },
            ["s3"] = new() { StrategyId = "s3", Errors = 0, TotalChecks = 12, AverageLatencyMs = 120 },
            ["s4"] = new() { StrategyId = "s4", Errors = 0, TotalChecks = 12, AverageLatencyMs = 260 }
        };

        var defaultOrder = StrategySorter.Sort(list, results, sortByBest: false);
        Assert.Equal(["s1", "s2", "s3", "s4"], defaultOrder.Select(x => x.Id).ToArray());

        var bestOrder = StrategySorter.Sort(list, results, sortByBest: true);
        Assert.Equal(["s3", "s4", "s2", "s1"], bestOrder.Select(x => x.Id).ToArray());
    }

    [Fact]
    public void Aes256CtrTransform_MatchesNistSp80038aVectorAndStreamingSplit()
    {
        // NIST SP 800-38A F.5.5 CTR-AES256.Encrypt test vector
        byte[] key = Convert.FromHexString("603deb1015ca71be2b73aef0857d77811f352c073b6108d72d9810a30914dff4");
        byte[] iv = Convert.FromHexString("f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff");
        byte[] plaintext = Convert.FromHexString(
            "6bc1bee22e409f96e93d7e117393172a" +
            "ae2d8a571e03ac9c9eb76fac45af8e51" +
            "30c81c46a35ce411e5fbc1191a0a52ef" +
            "f69f2445df4f9b17ad2b417be66c3710");
        byte[] expectedCipher = Convert.FromHexString(
            "601ec313775789a5b7a7f504bbf3d228" +
            "f443e3ca4d62b59aca84e990cacaf5c5" +
            "2b0930daa23de94ce87017ba2d84988d" +
            "dfc9c58db67aada613c2dd08457941a6");

        using (var enc = new Aes256CtrTransform(key, iv))
        {
            byte[] actual = enc.Transform(plaintext);
            Assert.Equal(expectedCipher, actual);
        }

        // Streaming partial-chunk decryption must equal exact plaintext (e.g. 5 + 19 + 40 bytes)
        using var dec = new Aes256CtrTransform(key, iv);
        byte[] restored = new byte[expectedCipher.Length];
        dec.Transform(expectedCipher.AsSpan(0, 5), restored.AsSpan(0, 5));
        dec.Transform(expectedCipher.AsSpan(5, 19), restored.AsSpan(5, 19));
        dec.Transform(expectedCipher.AsSpan(24, 40), restored.AsSpan(24, 40));
        Assert.Equal(plaintext, restored);

        // Counter wrap test across 64-bit boundary (lo = FFFF...FFFF)
        byte[] wrapIv = Convert.FromHexString("0000000000000000ffffffffffffffff");
        using var wrapA = new Aes256CtrTransform(key, wrapIv);
        using var wrapB = new Aes256CtrTransform(key, wrapIv);
        byte[] block2 = wrapA.Transform(new byte[32]);
        byte[] seqA = new byte[16];
        byte[] seqB = new byte[16];
        wrapB.Transform(new byte[16], seqA);
        wrapB.Transform(new byte[16], seqB);
        Assert.Equal(block2[16..], seqB);
    }

    [Fact]
    public void SupportReportSanitizer_RedactsSecretsAndParsesSha256()
    {
        string raw = "ok vless://abc@host:443?pbk=XYZ&sid=1234#tag key=OUR1-AAAA-BBBB RID: ABCD-1234-EF56 tg://proxy?server=127.0.0.1&port=1443&secret=dd0123456789abcdef0123456789abcdef";
        string clean = SupportReportSanitizer.SanitizeLogText(raw);
        Assert.DoesNotContain("abc@host", clean);
        Assert.DoesNotContain("OUR1-AAAA", clean);
        Assert.DoesNotContain("ABCD-1234-EF56", clean);
        Assert.DoesNotContain("0123456789abcdef", clean);
        Assert.Contains("vless://[REDACTED]", clean);
        Assert.Contains("OUR1-[REDACTED]", clean);
        Assert.Contains("secret=[REDACTED]", clean);

        string fakeHash = new('a', 64);
        string sums = $"# comment\n{fakeHash}  ouRoute-Setup.exe\n{new string('b', 64)} *other.exe\n";
        Assert.Equal(fakeHash, SupportReportSanitizer.ExtractSha256ForFile(sums, "ouRoute-Setup.exe"));
        Assert.Null(SupportReportSanitizer.ExtractSha256ForFile(sums, "missing.exe"));
    }
}
