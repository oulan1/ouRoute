using System.Net.Http;
using System.Text;
using ouRoute.Shared.Crypto;
using ouRoute.Shared.Models;
using ouRoute.Shared.Services;

namespace ouRoute.App.Services;

public sealed record ActivationOutcome(bool Success, string ErrorMessage, string? ThankYouCustomMessage, int Days);

/// <summary>
/// Manages Pro subscription, RID, offline Ed25519 key redemption, anti-replay,
/// deferred start, and strict in-memory decryption of proxies.enc / pro_strategies.enc.
/// </summary>
public sealed class SubscriptionService
{
    private readonly AppLogger _logger;
    private readonly SettingsStore _store;
    private readonly RedeemedKeyStore _redeemedKeys;

    public string CurrentRid { get; }
    public IReadOnlyList<ProxyServerEntry> DecryptedProxies { get; private set; } = [];
    public IReadOnlyList<DpiStrategy> DecryptedProStrategies { get; private set; } = [];

    public SubscriptionService(AppLogger logger, SettingsStore store)
    {
        _logger = logger;
        _store = store;
        _redeemedKeys = new RedeemedKeyStore(AppPaths.UsedKeysPath);
        CurrentRid = RidGenerator.GetCurrentDeviceRid();
    }

    public SubscriptionState State => _store.Subscription;

    public void RefreshClockAndExpiration(DateTimeOffset? trustedNetworkUtc = null)
    {
        var sub = _store.Subscription;
        var now = DateTimeOffset.UtcNow;

        if (sub.LastSeenUtc.HasValue && now < sub.LastSeenUtc.Value - TimeSpan.FromMinutes(10))
        {
            sub.ClockTamperDetected = true;
            _logger.Warn("Обнаружен откат системного времени. Доступ Pro приостановлен до синхронизации.");
            _store.SaveSubscription();
            ReloadInMemoryProVaults();
            return;
        }

        if (trustedNetworkUtc.HasValue)
        {
            var drift = Math.Abs((trustedNetworkUtc.Value - now).TotalMinutes);
            if (drift > 1440) // >24h mismatch with HTTP Date header
            {
                sub.ClockTamperDetected = true;
                _logger.Warn($"Системные часы расходятся с сетевым временем ({drift:F0} мин). Проверьте дату/время Windows.");
                _store.SaveSubscription();
                ReloadInMemoryProVaults();
                return;
            }

            if (sub.ClockTamperDetected)
            {
                sub.ClockTamperDetected = false;
                _logger.Info("Сетевое время подтверждено, блокировка по часам снята.");
            }
        }

        if (now > (sub.LastSeenUtc ?? DateTimeOffset.MinValue))
            sub.LastSeenUtc = now;

        if (sub.Status == SubscriptionStatus.Active && sub.ExpiresAtUtc.HasValue && now >= sub.ExpiresAtUtc.Value)
        {
            sub.Status = SubscriptionStatus.Expired;
            sub.ProMasterSecretBase64 = null;
            _logger.Info("Срок действия подписки ouRoute Pro истёк.");
        }

        _store.SaveSubscription();
        ReloadInMemoryProVaults();
    }

    public async Task<ActivationOutcome> ActivateKeyAsync(string rawKey, CancellationToken ct = default)
    {
        if (!LicenseCodec.TryVerifyAndDecode(rawKey, CurrentRid, out var payload, out string err))
            return new ActivationOutcome(false, err, null, 0);

        if (_redeemedKeys.IsRedeemed(payload!.KeyIdHex))
            return new ActivationOutcome(false, "Этот ключ уже был использован на данном устройстве.", null, 0);

        DateTimeOffset now = DateTimeOffset.UtcNow;

        // Enforce key expiry date ONLY when bit 2 (ActivationExpiresOnUtc) is embedded in the key
        if (payload.ActivationExpiresOnUtc.HasValue)
        {
            var trustedUtc = await FetchTrustedUtcDateAsync(ct);
            if (!trustedUtc.HasValue)
            {
                return new ActivationOutcome(
                    false,
                    "Этот ключ ограничен по сроку активации. Подключите интернет для проверки текущей даты UTC и повторите.",
                    null,
                    0);
            }

            now = trustedUtc.Value;
            var utcDate = DateOnly.FromDateTime(now.UtcDateTime);
            if (utcDate > payload.ActivationExpiresOnUtc.Value)
            {
                return new ActivationOutcome(
                    false,
                    $"Срок активации этого ключа истёк {payload.ActivationExpiresOnUtc.Value:dd.MM.yyyy} (UTC).",
                    null,
                    0);
            }
        }

        _redeemedKeys.MarkRedeemed(payload.KeyIdHex);

        var sub = _store.Subscription;

        if (sub.Status == SubscriptionStatus.Active && sub.ExpiresAtUtc.HasValue && sub.ExpiresAtUtc.Value > now)
        {
            // Extend existing active subscription
            sub.DurationDays += payload.Days;
        }
        else if (sub.Status == SubscriptionStatus.PendingActivation)
        {
            // Stack pending days before first Pro connection
            sub.DurationDays += payload.Days;
        }
        else
        {
            sub.Status = SubscriptionStatus.PendingActivation;
            sub.DurationDays = payload.Days;
            sub.StartedAtUtc = null;
        }

        sub.ActivatedAtUtc = now;
        sub.LastSeenUtc = now;
        sub.ClockTamperDetected = false;
        sub.LastKeyId = payload.KeyIdHex;
        sub.CustomThankYou = payload.CustomMessage;
        sub.ProMasterSecretBase64 = Convert.ToBase64String(payload.ProMasterSecret);

        _store.SaveSubscription();
        ReloadInMemoryProVaults();

        _logger.Info($"Активирован Pro-ключ (+{payload.Days} дн., KeyId={payload.KeyIdHex}). Отсчёт начнётся после первого успешного Pro-подключения.");
        return new ActivationOutcome(true, string.Empty, payload.CustomMessage, payload.Days);
    }

    public static async Task<DateTimeOffset?> FetchTrustedUtcDateAsync(CancellationToken ct = default)
    {
        string[] hosts =
        [
            "https://ya.ru/",
            "https://cdn.jsdelivr.net/",
            "https://github.com/"
        ];

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ouRoute-ClockCheck/1.1");

        foreach (string url in hosts)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, url);
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.Headers.Date.HasValue)
                    return resp.Headers.Date.Value.ToUniversalTime();
            }
            catch
            {
                // try next host
            }
        }

        return null;
    }

    /// <summary>
    /// Starts the Pro countdown ONLY after confirmed HTTP success using Proxy, Smart, or a Pro strategy.
    /// </summary>
    public bool TryStartDeferredCountdown()
    {
        var sub = _store.Subscription;
        if (sub.Status != SubscriptionStatus.PendingActivation || sub.ClockTamperDetected)
            return false;

        var now = DateTimeOffset.UtcNow;
        sub.Status = SubscriptionStatus.Active;
        sub.StartedAtUtc = now;
        sub.LastSeenUtc = now;
        _store.SaveSubscription();

        _logger.Info($"Подтверждён первый Pro-трафик: отсчёт {sub.DurationDays} дн. запущен (до {sub.ExpiresAtUtc:dd.MM.yyyy}).");
        return true;
    }

    public void ReloadInMemoryProVaults()
    {
        var sub = _store.Subscription;
        if (!sub.HasProAccess || string.IsNullOrWhiteSpace(sub.ProMasterSecretBase64))
        {
            DecryptedProxies = [];
            DecryptedProStrategies = [];
            return;
        }

        byte[] master;
        try
        {
            master = Convert.FromBase64String(sub.ProMasterSecretBase64);
        }
        catch
        {
            DecryptedProxies = [];
            DecryptedProStrategies = [];
            return;
        }

        try
        {
            if (File.Exists(AppPaths.CachedProxiesEncPath))
            {
                string enc = File.ReadAllText(AppPaths.CachedProxiesEncPath, Encoding.UTF8);
                var catalog = VaultCrypto.DecryptJson<ProxyCatalog>(enc, master);
                DecryptedProxies = catalog.Servers;
            }
            else
            {
                DecryptedProxies = [];
            }
        }
        catch (Exception ex)
        {
            DecryptedProxies = [];
            _logger.Warn($"Не удалось расшифровать proxies.enc в памяти: {ex.Message}");
        }

        try
        {
            if (File.Exists(AppPaths.CachedProStrategiesEncPath))
            {
                string enc = File.ReadAllText(AppPaths.CachedProStrategiesEncPath, Encoding.UTF8);
                var catalog = VaultCrypto.DecryptJson<StrategyCatalog>(enc, master);
                foreach (var s in catalog.Strategies) s.IsPro = true;
                DecryptedProStrategies = catalog.Strategies;
            }
            else
            {
                DecryptedProStrategies = [];
            }
        }
        catch (Exception ex)
        {
            DecryptedProStrategies = [];
            _logger.Warn($"Не удалось расшифровать pro_strategies.enc в памяти: {ex.Message}");
        }
    }
}
