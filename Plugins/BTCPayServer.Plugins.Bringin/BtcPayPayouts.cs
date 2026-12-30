#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Data.Payouts.LightningLike;
using BTCPayServer.HostedServices;
using BTCPayServer.Lightning;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Lightning;
using BTCPayServer.PayoutProcessors;
using BTCPayServer.PayoutProcessors.Lightning;
using BTCPayServer.PayoutProcessors.OnChain;
using BTCPayServer.Payouts;
using BTCPayServer.Plugins.Bringin.Core;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using BTCPayServer.Services.Wallets;
using NBitcoin;
using NBXplorer;
using NBXplorer.DerivationStrategy;
using Newtonsoft.Json.Linq;
using MarkPayoutRequest = BTCPayServer.HostedServices.MarkPayoutRequest;
using PayoutProcessorData = BTCPayServer.Data.PayoutProcessorData;
using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.Bringin;

/// <summary>Pays through BTCPay Server's own payouts, which its automated payout processors send.</summary>
public class BtcPayPayouts(
    StoreRepository stores,
    PullPaymentHostedService payouts,
    PayoutProcessorService processors,
    PaymentMethodHandlerDictionary handlers,
    PayoutMethodHandlerDictionary payoutHandlers,
    BTCPayNetworkJsonSerializerSettings serializers,
    BTCPayNetworkProvider networks,
    ExplorerClientProvider explorers,
    BTCPayWalletProvider wallets,
    IFeeProviderFactory fees,
    EventAggregator events) : IPayouts
{
    /// <summary>In the payout's metadata, to find it again when its id was not saved.</summary>
    private const string ForwardKey = "bringinForward";

    public BTCPayNetwork Network => networks.GetNetwork<BTCPayNetwork>("BTC");

    private static PayoutMethodId PayoutMethodOf(string method) =>
        (method == Method.Lightning ? PayoutTypes.LN : PayoutTypes.CHAIN).GetPayoutMethodId("BTC");

    public async Task<Funds?> Spendable(string storeId, string method, CancellationToken ct)
    {
        var store = await stores.FindStore(storeId);
        if (store is null || await FindProcessor(storeId, method) is not { } processor)
            return null;
        if (method == Method.Onchain)
        {
            var settings = await stores.GetSettingAsync<BringinSettings>(storeId, BringinSettings.Name);
            var wallet = GetWallet(store);
            if (wallet is not { IsHotWallet: true } || settings is not { WalletVerified: true } ||
                settings.WalletDerivation != wallet.AccountDerivation.ToString())
                return null;
            var coins = await wallets.GetWallet(Network).GetUnspentCoins(wallet.AccountDerivation, true, ct);
            // As BTCPay's sender takes it, with room for a rise until it sends. Never more than all coins cost together.
            var rate = await fees.CreateFeeProvider(Network).GetFeeRateAsync(Math.Max(OnChainAutomatedPayoutProcessor.GetBlob(processor).FeeTargetBlock, 1));
            var size = 100 + coins.Length * (wallet.AccountDerivation is DirectDerivationStrategy { Segwit: true } ? 68 : 148);
            return new Funds(coins.Sum(c => c.Value is Money value ? value.Satoshi : 0), rate.GetFee(size).Satoshi * 5 / 4);
        }
        if (!await HasLightning(store) || GetNode(store) is not { } node)
            return null;
        // A node that never answers must not hold up the other stores.
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var balance = await ((LightningLikePaymentHandler)handlers[LightningId]).CreateLightningClient(node)
                .GetBalance(patience.Token).WaitAsync(patience.Token);
            if (balance?.OffchainBalance?.Local is { } local)
                return new Funds(local.MilliSatoshi / 1000);
        }
        // Not every node tells. Then a payment that it cannot make fails, and is tried again.
        catch (NotSupportedException) { }
        return new Funds(long.MaxValue / 1000);
    }

    public async Task<bool> NeedsSaving(string storeId, string method, CancellationToken ct)
    {
        if (await stores.FindStore(storeId) is not { } store)
            return false;
        var isSetUp = await FindProcessor(storeId, method) is not null;
        if (method == Method.Lightning)
            return !isSetUp && await HasLightning(store);
        return HasHotWallet(store) && (!isSetUp || await stores.GetSettingAsync<BringinSettings>(storeId, BringinSettings.Name) is not { } settings ||
            NeedsVerification(store, settings));
    }

    private static readonly PaymentMethodId LightningId = PaymentTypes.LN.GetPaymentMethodId("BTC");

    private LightningPaymentMethodConfig? GetNode(StoreData store) =>
        store.GetPaymentMethodConfig<LightningPaymentMethodConfig>(LightningId, handlers);

    /// <summary>BTCPay's own rule: it pays from the server's node only for stores of a server admin.</summary>
    public async Task<bool> HasLightning(StoreData store) =>
        GetNode(store) is { } node && (!node.IsInternalNode || await stores.InternalNodePayoutAuthorized(store.Id));

    public bool HasHotWallet(StoreData store) => GetWallet(store) is { IsHotWallet: true };

    /// <summary>The store's hot wallet is not the one Bringin knows.</summary>
    public bool NeedsVerification(StoreData store, BringinSettings settings) => GetWallet(store) is { IsHotWallet: true } wallet &&
        (!settings.WalletVerified || settings.WalletDerivation != wallet.AccountDerivation.ToString());

    private DerivationSchemeSettings? GetWallet(StoreData store) =>
        store.GetPaymentMethodConfig<DerivationSchemeSettings>(PaymentTypes.CHAIN.GetPaymentMethodId("BTC"), handlers);

    public record HotWallet(string Derivation, string Xpub, string ScriptType, ExtKey AccountKey);

    /// <summary>The store's wallet with its account key, or the reason why it cannot be verified.</summary>
    public async Task<(HotWallet? Wallet, string? Problem)> GetHotWallet(StoreData store)
    {
        var wallet = GetWallet(store);
        if (wallet is null)
            return (null, "This store has no Bitcoin wallet.");
        // Only single-key Native SegWit and legacy wallets can be verified.
        var scriptType = wallet.AccountDerivation switch
        {
            DirectDerivationStrategy { Segwit: true } => WalletProof.NativeSegwit,
            DirectDerivationStrategy => WalletProof.Legacy,
            _ => null
        };
        if (scriptType is null)
            return (null, "Onchain needs a Native SegWit or legacy wallet with one key.");
        var key = wallet.IsHotWallet
            ? await explorers.GetExplorerClient("BTC").GetMetadataAsync<string>(wallet.AccountDerivation, WellknownMetadataKeys.AccountHDKey)
            : null;
        if (string.IsNullOrEmpty(key))
            return (null, "Onchain needs a hot wallet.");
        var accountKey = ExtKey.Parse(key, Network.NBitcoinNetwork);
        var xpub = accountKey.Neuter().ToString(Network.NBitcoinNetwork);
        return xpub == wallet.GetFirstAccountKeySettings().AccountKey.ToString()
            ? (new HotWallet(wallet.AccountDerivation.ToString(), xpub, scriptType, accountKey), null)
            : (null, "The keys on this server do not belong to the wallet of this store.");
    }

    public async Task<string?> Create(Forward forward, CancellationToken ct)
    {
        var network = Network.NBitcoinNetwork;
        var amount = Money.Satoshis(forward.AmountSats);
        IClaimDestination destination;
        try
        {
            if (forward.Method == Method.Lightning)
            {
                var invoice = BOLT11PaymentRequest.Parse(forward.Destination, network);
                // Bringin's answer is not trusted with the wallet: exactly what was ordered, or nothing.
                if (invoice.MinimumAmount != new LightMoney(forward.AmountSats, LightMoneyUnit.Satoshi))
                    throw new WrongDestinationException("The invoice is for another amount.");
                destination = new BoltInvoiceClaimDestination(forward.Destination, invoice);
            }
            else
            {
                destination = new AddressClaimDestination(BitcoinAddress.Create(forward.Destination, network));
            }
        }
        catch (Exception e) when (e is not WrongDestinationException)
        {
            throw new WrongDestinationException("The invoice or address could not be read.");
        }
        var claim = await payouts.Claim(new ClaimRequest
        {
            PayoutMethodId = PayoutMethodOf(forward.Method),
            StoreId = forward.StoreId,
            Destination = destination,
            ClaimedAmount = amount.ToUnit(MoneyUnit.BTC),
            PreApprove = true,
            Metadata = new JObject { ["source"] = "Bringin", [ForwardKey] = forward.Id }
        });
        // Duplicate: another payout to this address is still open. Tried again in the next round.
        return claim.Result == ClaimRequest.ClaimResult.Ok ? claim.PayoutData?.Id : null;
    }

    private async Task<Data.PayoutData?> FindPayout(Forward forward)
    {
        if (forward.PayoutId is not null)
            return (await payouts.GetPayouts(new PullPaymentHostedService.PayoutQuery
            {
                PayoutIds = [forward.PayoutId],
                Stores = [forward.StoreId],
                IncludeArchived = true
            })).FirstOrDefault();
        // A day earlier: the clock of the database may differ.
        var since = new DateTimeOffset(DateTime.SpecifyKind(forward.CreatedAt, DateTimeKind.Utc)).AddDays(-1);
        return (await payouts.GetPayouts(new PullPaymentHostedService.PayoutQuery
        {
            Stores = [forward.StoreId],
            PayoutMethods = [PayoutMethodOf(forward.Method).ToString()],
            From = since,
            IncludeArchived = true
        })).FirstOrDefault(p => p.GetBlob(serializers).Metadata?[ForwardKey]?.ToString() == forward.Id);
    }

    public async Task<Payout?> Find(Forward forward, CancellationToken ct)
    {
        var payout = await FindPayout(forward);
        if (payout is null)
            return null;
        var progress = payout.State switch
        {
            PayoutState.Completed => PayoutProgress.Paid,
            PayoutState.Cancelled => PayoutProgress.Cancelled,
            PayoutState.InProgress => PayoutProgress.InProgress,
            _ => PayoutProgress.Waiting
        };
        // In every state: BTCPay also notes a payment that was made from another wallet, while the payout still waits.
        var proof = forward.Method == Method.Onchain
            ? payoutHandlers.TryGet(payout.GetPayoutMethodId())?.ParseProof(payout) as PayoutTransactionOnChainBlob
            : null;
        var txid = (proof?.TransactionId ?? proof?.Candidates?.FirstOrDefault())?.ToString();
        return new Payout(payout.Id, progress, txid);
    }

    public async Task<bool> TryCancel(Forward forward, CancellationToken ct)
    {
        if (forward.PayoutId is null)
            return false;
        // BTCPay cancels only what is not being paid.
        var result = await payouts.Cancel(new PullPaymentHostedService.CancelRequest([forward.PayoutId], [forward.StoreId]));
        return result.TryGetValue(forward.PayoutId, out var outcome) && outcome == MarkPayoutRequest.PayoutPaidResult.Ok;
    }

    private static string ProcessorOf(string method) => method == Method.Lightning
        ? LightningAutomatedPayoutSenderFactory.ProcessorName
        : OnChainAutomatedPayoutSenderFactory.ProcessorName;

    private async Task<PayoutProcessorData?> FindProcessor(string storeId, string method) =>
        (await processors.GetProcessors(new PayoutProcessorService.PayoutProcessorQuery
        {
            Stores = [storeId],
            Processors = [ProcessorOf(method)],
            PayoutMethods = [PayoutMethodOf(method)]
        })).FirstOrDefault();

    /// <summary>
    /// Switches on BTCPay's automated sender for this store. An existing one keeps its settings, except that
    /// Lightning payouts go out at once: an invoice does not wait an hour.
    /// </summary>
    public async Task SetUpSending(string storeId, string method)
    {
        var existing = await FindProcessor(storeId, method);
        var data = existing ?? new PayoutProcessorData
        {
            StoreId = storeId,
            Processor = ProcessorOf(method),
            PayoutMethodId = PayoutMethodOf(method).ToString()
        };
        if (method == Method.Lightning)
        {
            var blob = existing is null
                ? new LightningAutomatedPayoutBlob { Interval = TimeSpan.FromMinutes(5) }
                : LightningAutomatedPayoutProcessor.GetBlob(existing);
            blob.ProcessNewPayoutsInstantly = true;
            data.HasTypedBlob<LightningAutomatedPayoutBlob>().SetBlob(blob);
        }
        else if (existing is null)
        {
            data.HasTypedBlob<OnChainAutomatedPayoutBlob>().SetBlob(new OnChainAutomatedPayoutBlob
            {
                Interval = TimeSpan.FromMinutes(10),
                FeeTargetBlock = 6
            });
        }
        else
        {
            return;
        }
        var saved = new TaskCompletionSource();
        events.Publish(new PayoutProcessorUpdated { Id = data.Id, Data = data, Processed = saved });
        await saved.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
