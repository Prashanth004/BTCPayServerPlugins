#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.Bringin.Core;

/// <summary>BTCPay Server as the engine sees it: it pays invoices and addresses, and says what became of it.</summary>
public interface IPayouts
{
    /// <summary>What the wallet for this method can send now in sats, or null when it cannot send by itself.</summary>
    Task<Funds?> Spendable(string storeId, string method, CancellationToken ct);
    /// <summary>The store has a wallet for this method that was not there, or was another one, at the last save.</summary>
    Task<bool> NeedsSaving(string storeId, string method, CancellationToken ct);
    /// <summary>
    /// Creates an approved payout of exactly this amount. Throws <see cref="WrongDestinationException"/> when
    /// the invoice or address is not what was asked for. Null: BTCPay does not take it now.
    /// </summary>
    Task<string?> Create(Forward forward, CancellationToken ct);
    /// <summary>The payout made for this forward, also when its id was never saved.</summary>
    Task<Payout?> Find(Forward forward, CancellationToken ct);
    /// <summary>True only when it is certain that it has not paid and never will.</summary>
    Task<bool> TryCancel(Forward forward, CancellationToken ct);
}

/// <param name="FeeSats">What sending all of it would cost at most.</param>
public record Funds(long Sats, long FeeSats = 0);
public enum PayoutProgress { Waiting, InProgress, Paid, Cancelled }
public record Payout(string Id, PayoutProgress Progress, string? Txid);
public class WrongDestinationException(string message) : Exception(message);

/// <param name="Rules">Null when it is switched off.</param>
public record StoreConfig(string StoreId, string StoreName, BringinApi Api, ForwardPlanner.Rules? Rules, string? WalletId);

/// <summary>What the merchant should know. A null problem means all is well.</summary>
public record StoreReport(string? Problem, long WaitingSats)
{
    public static readonly StoreReport Fine = new(null, 0);
}

/// <summary>
/// Takes each forward one step further, then plans new ones. Every step is saved before the next begins and
/// can be repeated, so it does not matter where the server stopped. The caller runs one round per store at a time.
/// </summary>
public class ForwardEngine(IForwardStore store, IPayouts payouts, Func<DateTimeOffset>? clock = null, Action<Exception>? log = null)
{
    /// <summary>An invoice this close to its end is not paid any more.</summary>
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(2);
    /// <summary>For an answer without an expiry: shorter than any invoice we get.</summary>
    private static readonly TimeSpan AssumedExpiry = TimeSpan.FromMinutes(5);
    /// <summary>After this long the merchant hears that a transfer is stuck.</summary>
    private static readonly TimeSpan LateLightning = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LateOnchain = TimeSpan.FromHours(2);
    /// <summary>An onchain payout that was not sent for so long is cancelled and planned again.</summary>
    private static readonly TimeSpan GiveUpOnchain = TimeSpan.FromDays(1);
    /// <summary>More Lightning payments at once only fill the channel.</summary>
    private const int MaxOpenLightning = 5;
    /// <summary>What was paid shortly before the invoice expired may reach Bringin a little later.</summary>
    private static readonly TimeSpan ExpiryGrace = TimeSpan.FromMinutes(3);
    /// <summary>Paid according to BTCPay, but after this long Bringin should have seen it.</summary>
    private static readonly TimeSpan LateArrival = TimeSpan.FromHours(6);
    /// <summary>Deposits asked about in one round, so a busy shop stays within Bringin's limits.</summary>
    private const int MaxFollowed = 20;

    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();

    private class Round(StoreConfig config)
    {
        public StoreConfig Config { get; } = config;
        public string? Problem;
        /// <summary>A transfer that needs the merchant.</summary>
        public string? Stuck;
        public long Waiting;
        public BringinApi.DepositOptions? Options;
    }

    public async Task<StoreReport> Run(StoreConfig config, CancellationToken ct = default)
    {
        var round = new Round(config);
        try
        {
            var followed = 0;
            foreach (var forward in await store.GetOpen(config.StoreId))
            {
                if (forward is { State: ForwardState.Sent, DepositStatus: "waiting" or "expired" } &&
                    Age(forward) > LateArrival && Age(forward) < TimeSpan.FromDays(14))
                    round.Stuck ??= "A payment has not arrived at Bringin. Contact support@bringin.xyz.";
                if (forward.State == ForwardState.Sent && (!IsDue(forward) || followed++ >= MaxFollowed))
                    continue;
                // One forward in trouble does not hold up the others.
                await Try(round, () => Advance(round, forward, ct), ct);
            }
            if (config.Rules is { } rules)
                await Try(round, async () =>
                {
                    var reason = await PlanNew(round, rules, ct);
                    round.Stuck ??= reason;
                }, ct);
        }
        catch (BringinApiException e)
        {
            // The key is refused, or Bringin is away: every other request would end the same way.
            if (config.Rules is { } rules)
                round.Waiting = (await Received(config, rules)).Sum(c => c.AmountSats);
            return new StoreReport(e.Message, round.Waiting);
        }
        return new StoreReport(round.Problem ?? round.Stuck, round.Waiting);
    }

    private async Task Try(Round round, Func<Task> step, CancellationToken ct)
    {
        try
        {
            await step();
        }
        catch (BringinApiException e) when (!e.IsAboutKey && !e.IsAway)
        {
            round.Problem ??= e.Message;
        }
        // Also a timeout, which looks like a cancellation but is none of ours.
        catch (Exception e) when (e is not BringinApiException && !ct.IsCancellationRequested)
        {
            log?.Invoke(e);
            round.Problem ??= "Something went wrong. We'll try again in a minute.";
        }
    }

    /// <summary>
    /// Stops what has not been paid, when the store is disconnected. A payment that is under way arrives at
    /// Bringin as usual.
    /// </summary>
    public async Task Stop(StoreConfig config, CancellationToken ct = default)
    {
        const string reason = "Disconnected.";
        var round = new Round(config);
        foreach (var forward in await store.GetOpen(config.StoreId))
        {
            if (forward.State is ForwardState.Sent)
                continue;
            try
            {
                if (await payouts.Find(forward, ct) is not { } payout)
                {
                    // One that had a payout and lost it may have paid.
                    if (forward.State != ForwardState.Sending)
                        await Release(forward, reason);
                    continue;
                }
                forward.PayoutId = payout.Id;
                if (forward.State != ForwardState.Sending)
                    await Move(forward, ForwardState.Sending);
                if (payout.Progress == PayoutProgress.Cancelled ||
                    (payout.Progress == PayoutProgress.Waiting && await payouts.TryCancel(forward, ct)))
                    await ReleaseUnlessArrived(round, forward, reason, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // Its payout is cancelled or on its way. The records stay as they are, so nothing is sent twice.
                log?.Invoke(e);
            }
        }
    }

    private async Task Advance(Round round, Forward forward, CancellationToken ct)
    {
        // Each state falls through to the next one as far as it goes now.
        var isOn = round.Config.Rules is not null;
        if (forward.State == ForwardState.Planned)
        {
            if (!isOn)
                await Release(forward, "Switched off.");
            else
                await Order(round, forward, ct);
        }
        if (forward.State == ForwardState.Created)
            await CreatePayout(round, forward, isOn, ct);
        if (forward.State == ForwardState.Sending)
            await FollowPayout(round, forward, isOn, ct);
        else if (forward.State == ForwardState.Sent && IsDue(forward))
            await FollowDeposit(round, forward, ct);
    }

    private async Task Order(Round round, Forward forward, CancellationToken ct)
    {
        var config = round.Config;
        var reference = new string($"BTCPay {config.StoreName}".Where(c => !char.IsControl(c) &&
            char.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)).ToArray()).Trim();
        if (reference.Length > 100)
            reference = reference[..100];
        BringinApi.Deposit deposit;
        try
        {
            deposit = forward.Method == Method.Lightning
                ? await config.Api.CreateLightningDeposit(forward.Id, forward.AmountSats, reference, ct)
                : await config.Api.CreateOnchainDeposit(forward.Id, forward.AmountSats, config.WalletId ?? "", reference, ct);
        }
        catch (BringinApiException e) when (e.IsFinal)
        {
            await Release(forward, e.Message);
            return;
        }
        var destination = deposit.Invoice ?? deposit.Address;
        if (string.IsNullOrEmpty(destination) || deposit.AmountSats != forward.AmountSats)
        {
            await Release(forward, "Bringin gave a wrong amount or no address.");
            return;
        }
        forward.DepositId = deposit.DepositId;
        forward.DepositStatus = deposit.Status;
        forward.Destination = destination;
        forward.ExpiresAt = deposit.ExpiresAt?.UtcDateTime ??
                            (forward.Method == Method.Lightning ? (Now + AssumedExpiry).UtcDateTime : null);
        await Move(forward, ForwardState.Created);
    }

    private async Task CreatePayout(Round round, Forward forward, bool isOn, CancellationToken ct)
    {
        // The server may have stopped between creating it and writing it down.
        var existing = await payouts.Find(forward, ct);
        if (existing is null)
        {
            if (!isOn)
            {
                await Release(forward, "Switched off.");
                return;
            }
            if (HasExpired(forward, ExpiryMargin))
            {
                await Release(forward, "The invoice expired.");
                return;
            }
            if (Age(forward) > GiveUpOnchain)
            {
                await Release(forward, "Not sent within a day.");
                return;
            }
            // It waited since: the wallet or the auto-swap may have changed.
            if (await payouts.Spendable(forward.StoreId, forward.Method, ct) is null)
            {
                round.Stuck ??= NoWallet;
                return;
            }
            if (Age(forward) > ExpiryMargin && !(await GetOptions(round, ct)).AutoSwapActive)
            {
                round.Stuck ??= AutoSwapOff;
                return;
            }
            try
            {
                forward.PayoutId = await payouts.Create(forward, ct);
            }
            catch (WrongDestinationException e)
            {
                await Release(forward, e.Message);
                return;
            }
            if (forward.PayoutId is null)
            {
                if (Age(forward) > LateOnchain)
                    round.Stuck ??= "Another payout to Bringin is still open. Check Payouts.";
                return;
            }
        }
        else
        {
            forward.PayoutId = existing.Id;
        }
        await Move(forward, ForwardState.Sending);
    }

    private async Task FollowPayout(Round round, Forward forward, bool isOn, CancellationToken ct)
    {
        var payout = await payouts.Find(forward, ct);
        // Gone from BTCPay: nobody knows whether it paid, so it is neither sent again nor called paid.
        if (payout is null)
        {
            if (forward.Error is null)
            {
                forward.Error = "Payout not found. Check your wallet.";
                await Move(forward, ForwardState.Sending);
            }
            return;
        }
        // Saved before anything else: once a transaction exists, its payments are never freed. Also after a fee
        // bump, which gives the payment another id.
        if (payout.Txid is { } txid && txid != forward.Txid)
        {
            (forward.Txid, forward.IsTxidReported) = (txid, false);
            await Move(forward, ForwardState.Sending);
        }
        var isLightning = forward.Method == Method.Lightning;
        var isLate = isLightning ? HasExpired(forward, -LateLightning) : Age(forward) > LateOnchain;
        await ReportTransaction(round, forward, ct);
        switch (payout.Progress)
        {
            case PayoutProgress.Paid:
                forward.Error = null;
                await Move(forward, ForwardState.Sent);
                break;
            case PayoutProgress.Cancelled:
                await ReleaseUnlessArrived(round, forward, "The payout was cancelled.", ct);
                break;
            // A transaction to this address that BTCPay did not make: the merchant paid it from another wallet.
            case PayoutProgress.Waiting when forward.Txid is not null && await payouts.TryCancel(forward, ct):
                await ReleaseUnlessArrived(round, forward, "", ct);
                break;
            case PayoutProgress.Waiting when !isOn && await payouts.TryCancel(forward, ct):
                await ReleaseUnlessArrived(round, forward, "Switched off.", ct);
                break;
            case PayoutProgress.Waiting when (HasExpired(forward, TimeSpan.Zero) || (!isLightning && Age(forward) > GiveUpOnchain)) &&
                                             await payouts.TryCancel(forward, ct):
                await ReleaseUnlessArrived(round, forward, isLightning
                    ? "The invoice expired."
                    : "Not sent within a day.", ct);
                break;
            case PayoutProgress.Waiting when isLate:
                round.Stuck ??= isLightning
                    ? "Your Lightning node couldn't send a payment. Check your node."
                    : "A payment hasn't left your wallet. Check that it has enough Bitcoin.";
                break;
            case PayoutProgress.InProgress when isLate:
                // Your node may never say how it ended, for example after a crash. Bringin knows if it arrived.
                if (!await MovedBecauseArrived(round, forward, ct))
                    round.Stuck ??= isLightning
                        ? "A Lightning payment is still pending on your node."
                        : "A payment is waiting for confirmation on the Bitcoin network.";
                break;
        }
    }

    /// <summary>
    /// BTCPay has not paid it, but the merchant may have paid the same invoice by hand, or marked a payment that
    /// went out as unpaid. So Bringin is asked first; without an answer nothing is released.
    /// </summary>
    private async Task ReleaseUnlessArrived(Round round, Forward forward, string reason, CancellationToken ct)
    {
        if (forward.Txid is not null)
        {
            // A transaction went out. If it was dropped, only the merchant can tell.
            forward.Error = "Payout cancelled, but a transaction exists. Check your wallet.";
            await Move(forward, ForwardState.Sent);
            return;
        }
        if (HasExpired(forward, TimeSpan.Zero) && !HasExpired(forward, -ExpiryGrace))
            return;
        if (await MovedBecauseArrived(round, forward, ct))
            return;
        await Release(forward, reason);
    }

    /// <summary>Bringin follows an onchain deposit by its transaction. Repeated until it has been told.</summary>
    private async Task ReportTransaction(Round round, Forward forward, CancellationToken ct)
    {
        if (forward is not { Txid: { } txid, IsTxidReported: false, DepositId: { } depositId })
            return;
        try
        {
            await round.Config.Api.SetTransaction(depositId, txid, ct);
        }
        catch (BringinApiException e) when (e.Status is HttpStatusCode.Conflict || e.IsUnknownDeposit)
        {
            // Bringin knows this transaction from another deposit, or the store has another key by now.
            // The payment is not affected, only the status shown here.
        }
        forward.IsTxidReported = true;
        await Move(forward, forward.State);
    }

    private async Task<bool> MovedBecauseArrived(Round round, Forward forward, CancellationToken ct)
    {
        if (forward.DepositId is null)
            return false;
        try
        {
            var deposit = await round.Config.Api.GetDeposit(forward.DepositId, ct);
            if (deposit.Status is "waiting" or "expired")
                return false;
            forward.DepositStatus = deposit.Status;
        }
        catch (BringinApiException e) when (e.IsUnknownDeposit)
        {
            // Another business is connected now, so nobody can tell: not sent again.
            forward.Error = OtherConnection;
        }
        await Move(forward, ForwardState.Sent);
        return true;
    }

    private const string AutoSwapOff = "Turn on auto-swap in Bringin to convert payments.";
    private const string NoWallet = "Add a Lightning node or a hot wallet to convert payments.";
    private const string OtherConnection = "Made with another API key. Check it in Bringin.";

    /// <summary>Once a minute for an hour, then once an hour: some deposits take longer.</summary>
    private bool IsDue(Forward forward)
    {
        var sinceUpdate = Now.UtcDateTime - forward.UpdatedAt;
        return Age(forward) < TimeSpan.FromHours(1) ? sinceUpdate >= TimeSpan.FromSeconds(50)
            : Age(forward) < TimeSpan.FromDays(60) && sinceUpdate >= TimeSpan.FromHours(1);
    }

    private async Task FollowDeposit(Round round, Forward forward, CancellationToken ct)
    {
        await ReportTransaction(round, forward, ct);
        BringinApi.Deposit deposit;
        try
        {
            deposit = await round.Config.Api.GetDeposit(forward.DepositId!, ct);
        }
        catch (BringinApiException e) when (e.IsUnknownDeposit)
        {
            forward.Error = OtherConnection;
            await Move(forward, ForwardState.Sent);
            return;
        }
        forward.DepositStatus = deposit.Status;
        forward.Euros = deposit.EurosCredited;
        forward.Error = deposit.Status switch
        {
            "on_hold" => "On hold for a check. The euros arrive after it.",
            "needs_attention" => "Received, but not converted. Contact support@bringin.xyz.",
            "waiting" or "expired" => forward.Error,
            _ => null
        };
        await Move(forward, deposit.Status == "converted" ? ForwardState.Converted : ForwardState.Sent);
    }

    private TimeSpan Age(Forward forward) => Now.UtcDateTime - forward.CreatedAt;

    private bool HasExpired(Forward forward, TimeSpan margin) =>
        forward.ExpiresAt is { } at && at < (Now + margin).UtcDateTime;

    private async Task<BringinApi.DepositOptions> GetOptions(Round round, CancellationToken ct) =>
        round.Options ??= await round.Config.Api.GetDepositOptions(ct);

    /// <summary>Only what came in since it was switched on.</summary>
    private async Task<List<Credit>> Received(StoreConfig config, ForwardPlanner.Rules rules) => (await store.GetWaiting(config.StoreId))
        .Where(c => rules.Since is null || c.ReceivedAt >= rules.Since).ToList();

    /// <summary>What keeps it from sending more, or null.</summary>
    private async Task<string?> PlanNew(Round round, ForwardPlanner.Rules rules, CancellationToken ct)
    {
        var config = round.Config;
        var spendable = new Dictionary<string, Funds>();
        async Task<List<Credit>> Credits()
        {
            var received = await Received(config, rules);
            round.Waiting = received.Sum(c => c.AmountSats);
            return received;
        }
        var credits = await Credits();
        if (credits.Count == 0)
            return null;
        string? note = null;
        foreach (var method in new[] { Method.Lightning, Method.Onchain })
            try
            {
                if (await payouts.Spendable(config.StoreId, method, ct) is { } funds)
                    spendable[method] = funds;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // The other wallet goes on.
                log?.Invoke(e);
                note = method == Method.Lightning ? "Your Lightning node doesn't answer. Check your node." : "Your Bitcoin wallet doesn't answer.";
            }
        // What a wallet holds that cannot send stays there, and the merchant sees it.
        List<Credit> Sendable(List<Credit> all) => all.Where(c => spendable.ContainsKey(c.Method)).ToList();
        foreach (var method in credits.Select(c => c.Method).Distinct().Where(m => !spendable.ContainsKey(m)))
            note ??= await payouts.NeedsSaving(config.StoreId, method, ct) ? "Save the settings again to use your new wallet."
                : spendable.Count == 0 ? NoWallet
                : method == Method.Onchain ? "Onchain payments stay in your wallet. Converting them needs a hot wallet."
                : "Lightning payments stay in your wallet. Converting them needs a Lightning node.";
        credits = Sendable(credits);
        if (credits.Count == 0)
            return note;
        var options = await GetOptions(round, ct);
        if (!options.AutoSwapActive)
            return AutoSwapOff;

        foreach (var (method, funds) in spendable)
            // Trouble with one wallet does not hold up the other.
            await Try(round, () => Send(method, funds), ct);
        return note;

        async Task Send(string method, Funds funds)
        {
            for (var i = 0; i < MaxOpenLightning; i++)
            {
                var open = (await store.GetOpen(config.StoreId)).Where(f => f.State != ForwardState.Sent && f.Method == method).ToList();
                var outcome = ForwardPlanner.For(credits, i == 0 ? rules : rules with { ThresholdEuros = 0 }, options,
                    new ForwardPlanner.Wallet(method, Math.Max(0, funds.Sats - open.Sum(f => f.AmountSats)), funds.FeeSats));
                if (outcome.TooLarge > 0)
                    note = $"A payment above €{ForwardPlanner.LightningMaxEuros} stays in your Lightning wallet.";
                else if (outcome.Lack == ForwardPlanner.Lack.Payments && rules.Now)
                    note ??= "There is too little to convert yet.";
                else if (outcome.Lack == ForwardPlanner.Lack.Balance && open.Count == 0)
                    note ??= $"Your {(method == Method.Lightning ? "Lightning" : "Bitcoin")} wallet holds less than what is waiting.";
                // One that hangs on the node for long does not take a place for ever. Onchain every deposit goes to
                // the same address, which BTCPay pays one at a time.
                var places = open.Count(f => !(method == Method.Lightning && HasExpired(f, -LateLightning)));
                if (outcome.Next is not { } plan || places >= (method == Method.Lightning ? MaxOpenLightning : 1))
                    return;
                // After failures the next try waits longer each time: 5, 10, 20, 40, then 60 minutes.
                var (failures, last) = await store.GetFailures(config.StoreId, method);
                if (!rules.Now && failures > 0 && last is { } at &&
                    Now.UtcDateTime - at < TimeSpan.FromMinutes(Math.Min(60, 5 * Math.Pow(2, Math.Min(failures, 10) - 1))))
                {
                    note = failures < 3 ? note : "The last payments to Bringin failed. We'll try again within an hour.";
                    return;
                }
                var forward = await store.Plan(config.StoreId, method, plan.Credits, plan.AmountSats);
                if (forward is null)
                    return;
                await Advance(round, forward, ct);
                credits = Sendable(await Credits());
                if (forward.State == ForwardState.Released)
                    return;
            }
        }
    }

    private async Task Move(Forward forward, string to)
    {
        var from = forward.State;
        forward.State = to;
        forward.UpdatedAt = Now.UtcDateTime;
        if (!await store.Move(forward, from))
            throw new InvalidOperationException($"Forward {forward.Id} was changed by somebody else");
    }

    private async Task Release(Forward forward, string reason)
    {
        if (!await store.Release(forward, forward.State, reason))
            throw new InvalidOperationException($"Forward {forward.Id} was changed by somebody else");
        forward.State = ForwardState.Released;
        forward.Error = reason;
    }
}
