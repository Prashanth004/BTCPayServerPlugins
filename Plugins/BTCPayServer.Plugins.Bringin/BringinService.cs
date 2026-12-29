#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AsyncKeyedLock;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.HostedServices;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Bringin.Core;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Notifications;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NBitcoin;
using Npgsql;

namespace BTCPayServer.Plugins.Bringin;

/// <summary>
/// Notes every settled payment of a connected store and turns it into euros at Bringin. The money goes from
/// the store's wallet through BTCPay's payouts; this service only decides what is sent and when.
/// </summary>
public class BringinService : EventHostedServiceBase
{
    private static readonly TimeSpan Round = TimeSpan.FromMinutes(1);
    /// <summary>Payments that settled while the server was off are found again up to this age of the invoice.</summary>
    private static readonly TimeSpan CatchUp = TimeSpan.FromDays(7);

    private readonly StoreRepository _stores;
    private readonly InvoiceRepository _invoices;
    private readonly IHttpClientFactory _http;
    private readonly BtcPayPayouts _payouts;
    private readonly NotificationSender _notifications;
    private readonly ILogger<BringinService> _logger;
    private readonly IDataProtector _protector;
    private readonly ForwardStore _forwards;
    private readonly ForwardEngine _engine;
    private readonly AsyncKeyedLocker<string> _locks = new();
    private readonly ConcurrentDictionary<string, BringinSettings> _connected = new();
    private readonly ConcurrentDictionary<string, StoreReport> _reports = new();
    private readonly ConcurrentDictionary<string, bool> _queued = new();
    private Task _rounds = Task.CompletedTask;

    public BringinService(EventAggregator events, ILogger<BringinService> logger, StoreRepository stores,
        InvoiceRepository invoices, IHttpClientFactory http, BtcPayPayouts payouts, NotificationSender notifications,
        IDataProtectionProvider protection, IOptions<DatabaseOptions> database) : base(events, logger)
    {
        _stores = stores;
        _invoices = invoices;
        _http = http;
        _payouts = payouts;
        _notifications = notifications;
        _logger = logger;
        _protector = protection.CreateProtector("BTCPayServer.Plugins.Bringin.ApiKey");
        _forwards = new ForwardStore(async () =>
        {
            DbConnection connection = new NpgsqlConnection(database.Value.ConnectionString);
            await connection.OpenAsync();
            return connection;
        });
        _engine = new ForwardEngine(_forwards, payouts);
    }

    protected override void SubscribeToEvents()
    {
        Subscribe<InvoiceEvent>();
        Subscribe<PayoutEvent>();
        Subscribe<StoreEvent.Removed>();
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await _forwards.CreateTables();
        foreach (var (storeId, settings) in await _stores.GetSettingsAsync<BringinSettings>(BringinSettings.Name))
            if (settings is not null)
                _connected[storeId] = settings;
        await base.StartAsync(cancellationToken);
        _rounds = RunRounds();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try { await _rounds; } catch (OperationCanceledException) { }
    }

    private async Task RunRounds()
    {
        using var timer = new PeriodicTimer(Round);
        var caughtUp = DateTimeOffset.MinValue;
        do
        {
            // At the start, and every hour in case an event was missed.
            var catchUp = DateTimeOffset.UtcNow - caughtUp > TimeSpan.FromHours(1);
            await Parallel.ForEachAsync(_connected.Keys, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = CancellationToken },
                async (storeId, _) =>
                {
                    if (catchUp)
                        await Guard(storeId, () => FindMissedPayments(storeId));
                    await Run(storeId);
                });
            if (catchUp)
                caughtUp = DateTimeOffset.UtcNow;
        } while (await timer.WaitForNextTickAsync(CancellationToken));
    }

    private async Task Guard(string storeId, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested) { }
        catch (Exception e)
        {
            _logger.LogError(e, "Bringin: store {StoreId}", storeId);
        }
    }

    protected override async Task ProcessEvent(object evt, CancellationToken cancellationToken)
    {
        switch (evt)
        {
            case StoreEvent.Removed removed when _connected.TryRemove(removed.StoreId, out _):
                using (await _locks.LockAsync(removed.StoreId, cancellationToken))
                    await _forwards.RemoveStore(removed.StoreId);
                break;
            case InvoiceEvent { Invoice: { Status: InvoiceStatus.Settled } invoice } when _connected.ContainsKey(invoice.StoreId):
                if (await NotePayments(invoice))
                    RunSoon(invoice.StoreId);
                break;
            case PayoutEvent { Payout.StoreDataId: { } storeId } when _connected.ContainsKey(storeId):
                RunSoon(storeId);
                break;
        }
    }

    /// <summary>Settled payments of a settled invoice, once each. Lightning came into the node, the rest into the wallet.</summary>
    private Task<bool> NotePayments(InvoiceEntity invoice)
    {
        if (!_connected.TryGetValue(invoice.StoreId, out var settings))
            return Task.FromResult(false);
        var onchain = PaymentTypes.CHAIN.GetPaymentMethodId("BTC");
        var lightning = new[] { PaymentTypes.LN.GetPaymentMethodId("BTC"), PaymentTypes.LNURL.GetPaymentMethodId("BTC") };
        var credits = invoice.GetPayments("BTC", true)
            .Where(p => p.Status == PaymentStatus.Settled)
            .Select(p => (Payment: p, Method: p.PaymentMethodId == onchain ? Method.Onchain
                : lightning.Contains(p.PaymentMethodId) ? Method.Lightning : null))
            .Where(p => p.Method is not null &&
                        p.Payment.ReceivedTime >= (p.Method == Method.Lightning ? settings.LightningSince : settings.OnchainSince))
            .Select(p => new Credit(p.Payment.Id, invoice.Id, p.Method!, Money.Coins(p.Payment.Value).Satoshi, p.Payment.ReceivedTime))
            .Where(c => c.AmountSats > 0)
            .ToList();
        return credits.Count == 0 ? Task.FromResult(false) : _forwards.AddCredits(invoice.StoreId, credits);
    }

    private async Task FindMissedPayments(string storeId)
    {
        if (!_connected.TryGetValue(storeId, out var settings) || (settings.LightningSince ?? settings.OnchainSince) is null)
            return;
        var invoices = await _invoices.GetInvoices(new InvoiceQuery
        {
            StoreId = [storeId],
            Status = [nameof(InvoiceStatus.Settled)],
            StartDate = DateTimeOffset.UtcNow - CatchUp
        }, CancellationToken);
        foreach (var invoice in invoices)
            await NotePayments(invoice);
    }

    /// <summary>Never waits, so one store cannot hold up the events of the others.</summary>
    private void RunSoon(string storeId)
    {
        if (_queued.TryAdd(storeId, true))
            _ = Task.Run(() => Run(storeId));
    }

    private Task Run(string storeId, bool now = false) => Guard(storeId, async () =>
    {
        using var held = await _locks.LockAsync(storeId, CancellationToken);
        _queued.TryRemove(storeId, out _);
        if (!_connected.TryGetValue(storeId, out var settings))
            return;
        var store = await _stores.FindStore(storeId);
        if (store is null)
            return;
        ForwardPlanner.Rules Rules(decimal threshold) => new(threshold, settings.FeeReserve, now);
        StoreReport report;
        if (Unprotect(settings) is { } key)
            report = await _engine.Run(new StoreConfig(storeId, store.StoreName, CreateApi(key),
                settings.LightningSince is null ? null : Rules(settings.LightningThreshold),
                settings.OnchainSince is null ? null : Rules(settings.OnchainThreshold), settings.WalletId), CancellationToken);
        else
            report = StoreReport.Fine with { Problem = "The saved API key cannot be read on this server. Connect again." };
        _reports[storeId] = report;
        await Tell(storeId, settings, report);
    });

    /// <summary>One notification when something stops, not one a minute. Short outages are not news.</summary>
    private readonly ConcurrentDictionary<string, (string Problem, DateTimeOffset Since)> _troubles = new();
    private async Task Tell(string storeId, BringinSettings settings, StoreReport report)
    {
        var problem = report.Problem ?? report.LightningProblem ?? report.OnchainProblem;
        if (problem is null)
        {
            _troubles.TryRemove(storeId, out _);
            if (settings.NotifiedProblem is null)
                return;
        }
        else
        {
            var trouble = _troubles.AddOrUpdate(storeId, _ => (problem, DateTimeOffset.UtcNow),
                (_, known) => known.Problem == problem ? known : (problem, DateTimeOffset.UtcNow));
            if (settings.NotifiedProblem == problem || DateTimeOffset.UtcNow - trouble.Since < TimeSpan.FromMinutes(15))
                return;
            await _notifications.SendNotification(new StoreScope(storeId) { Policy = Policies.CanModifyStoreSettings },
                new BringinNotification { StoreId = storeId, Problem = problem });
        }
        settings.NotifiedProblem = problem;
        await _stores.UpdateSetting(storeId, BringinSettings.Name, settings);
    }

    private string? Unprotect(BringinSettings settings)
    {
        try
        {
            return _protector.Unprotect(settings.ProtectedKey);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private Uri ApiAddress => new(_payouts.Network.NBitcoinNetwork.ChainName == ChainName.Mainnet
        ? "https://api.bringin.xyz"
        : "https://dev.bringin.xyz");

    public Uri AppAddress => new(_payouts.Network.NBitcoinNetwork.ChainName == ChainName.Mainnet
        ? "https://app.bringin.xyz"
        : "https://dev-app.bringin.xyz");

    private BringinApi CreateApi(string key)
    {
        var client = _http.CreateClient(BringinPlugin.HttpClient);
        client.BaseAddress = ApiAddress;
        client.Timeout = TimeSpan.FromSeconds(30);
        return new BringinApi(client, key);
    }

    /* ------------------------------ For the page ------------------------------ */

    public BringinSettings? Get(string storeId) => _connected.TryGetValue(storeId, out var settings) ? settings : null;
    public StoreReport Report(string storeId) => _reports.TryGetValue(storeId, out var report) ? report : StoreReport.Fine;
    public Task<IReadOnlyList<Forward>> Recent(string storeId, int count = 20) => _forwards.GetRecent(storeId, count);

    public async Task<long> Waiting(string storeId, string method) =>
        (await _forwards.GetWaiting(storeId, method)).Sum(c => c.AmountSats);

    /// <summary>True when the store still has the settings of version 1.x.</summary>
    public async Task<bool> HasOldConnection(string storeId) =>
        await _stores.GetSettingAsync<OldSettings>(storeId, BringinSettings.OldName) is { ApiKey.Length: > 0 };

    private class OldSettings
    {
        public string? ApiKey { get; set; }
    }

    /// <summary>Null when it worked, else what is wrong with the key.</summary>
    public async Task<string?> Connect(string storeId, string key)
    {
        key = key.Trim();
        if (!BringinApi.LooksLikeKey(key))
            return "This is not a key of the new Bringin API. It starts with brg_live_. Keys of older versions do not work here.";
        BringinApi.KeyInfo info;
        try
        {
            info = await CreateApi(key).GetKeyInfo(CancellationToken);
        }
        catch (BringinApiException e)
        {
            return e.Message;
        }
        if (!info.OwnWalletsConfirmed || !info.Scopes.Contains("deposits:create") || !info.Scopes.Contains("deposits:read"))
            return "This key cannot create deposits. Make a new one in Bringin and confirm that payments come from your own wallets.";
        await Change(storeId, settings =>
        {
            settings.ProtectedKey = _protector.Protect(key);
            // Another business: what was verified there says nothing here.
            if (settings.Business is not null && settings.Business != info.Business)
                (settings.WalletId, settings.WalletVerified, settings.OnchainSince) = (null, false, null);
            settings.Business = info.Business;
            settings.KeyName = info.KeyName;
            settings.KeyExpiresAt = info.ExpiresAt;
            settings.NotifiedProblem = null;
        }, create: true);
        // The old key could do far more than bring money in. It is not kept.
        await _stores.UpdateSetting<OldSettings>(storeId, BringinSettings.OldName, null);
        return null;
    }

    public async Task Change(string storeId, Action<BringinSettings> change, bool create = false)
    {
        using (await _locks.LockAsync(storeId, CancellationToken))
        {
            var settings = Get(storeId) ?? (create ? new BringinSettings() : null);
            if (settings is null)
                return;
            change(settings);
            await _stores.UpdateSetting(storeId, BringinSettings.Name, settings);
            _connected[storeId] = settings;
            _reports.TryRemove(storeId, out _);
        }
        RunSoon(storeId);
    }

    /// <summary>
    /// Forgets the key and stops what has not been paid. The records stay, so a later connection does not
    /// forward the same payments again.
    /// </summary>
    public async Task Disconnect(string storeId)
    {
        using (await _locks.LockAsync(storeId, CancellationToken))
        {
            _connected.TryRemove(storeId, out _);
            _reports.TryRemove(storeId, out _);
            await _stores.UpdateSetting<BringinSettings>(storeId, BringinSettings.Name, null);
            await _engine.Stop(storeId, CancellationToken);
            foreach (var method in new[] { Method.Lightning, Method.Onchain })
                await _forwards.KeepWaiting(storeId, method);
        }
    }

    public Task ForwardNow(string storeId) => Run(storeId, now: true);

    public async Task KeepWaiting(string storeId, string method)
    {
        using (await _locks.LockAsync(storeId, CancellationToken))
            await _forwards.KeepWaiting(storeId, method);
        await Run(storeId);
    }

    /// <summary>Declares the store's hot wallet as the merchant's own and proves it with one signature.</summary>
    public async Task<string?> VerifyWallet(string storeId)
    {
        if (Get(storeId) is not { } settings || Unprotect(settings) is not { } key || await _stores.FindStore(storeId) is not { } store)
            return "Connect the store first.";
        var (wallet, problem) = await _payouts.GetHotWallet(store);
        if (wallet is null)
            return problem;
        var api = CreateApi(key);
        try
        {
            var declared = await api.DeclareWallet(wallet.Xpub, wallet.ScriptType, CancellationToken);
            if (!declared.IsVerified && declared.Proof is { } proof)
                declared = await api.VerifyWallet(declared.WalletId, WalletProof.Sign(wallet.AccountKey, wallet.ScriptType,
                    proof.Address, proof.Message, _payouts.Network.NBitcoinNetwork), CancellationToken);
            await Change(storeId, s => (s.WalletId, s.WalletDerivation, s.WalletVerified) = (declared.WalletId, wallet.Derivation, declared.IsVerified));
            return declared.IsVerified ? null : "The signature was accepted and is being checked. Try again in a few minutes.";
        }
        catch (Exception e) when (e is BringinApiException or InvalidOperationException)
        {
            return e.Message;
        }
    }
}
