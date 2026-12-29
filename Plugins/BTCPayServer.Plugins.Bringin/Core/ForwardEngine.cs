#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.Bringin.Core;

/// <summary>BTCPay Server as the engine sees it: it pays invoices and addresses, and says what became of it.</summary>
public interface IPayouts
{
    /// <summary>
    /// Why this store cannot pay with this method now, or null. For Lightning this includes a node that is
    /// not the merchant's own.
    /// </summary>
    Task<string?> WhyNot(string storeId, string method, CancellationToken ct);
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

public enum PayoutProgress { Waiting, InProgress, Paid, Cancelled }
public record Payout(string Id, PayoutProgress Progress, string? Txid);
public class WrongDestinationException(string message) : Exception(message);

public record StoreConfig(string StoreId, string StoreName, BringinApi Api,
    ForwardPlanner.Rules? Lightning, ForwardPlanner.Rules? Onchain, string? WalletId);

/// <summary>What the merchant should know. A null problem means all is well.</summary>
public record StoreReport(string? Problem, string? LightningProblem, string? OnchainProblem, long LightningWaiting, long OnchainWaiting)
{
    public static readonly StoreReport Fine = new(null, null, null, 0, 0);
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
    /// <summary>Deposits asked about in one round, so a busy shop stays within Bringin's limits.</summary>
    private const int MaxFollowed = 20;

    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();

    private class Round(StoreConfig config)
    {
        public StoreConfig Config { get; } = config;
        public string? Problem;
        public readonly Dictionary<string, string> Stuck = new();
        public BringinApi.DepositOptions? Options;
    }

    public async Task<StoreReport> Run(StoreConfig config, CancellationToken ct = default)
    {
        var round = new Round(config);
        var report = StoreReport.Fine;
        try
        {
            var followed = 0;
            foreach (var forward in await store.GetOpen(config.StoreId))
            {
                if (forward.State == ForwardState.Sent && (!IsDue(forward) || followed++ >= MaxFollowed))
                    continue;
                // One forward in trouble does not hold up the others.
                await Try(round, () => Advance(round, forward, ct));
            }
            report = report with
            {
                LightningWaiting = config.Lightning is null ? 0 : await Waiting(config, Method.Lightning),
                OnchainWaiting = config.Onchain is null ? 0 : await Waiting(config, Method.Onchain)
            };
            if (report.LightningWaiting > 0)
                await Try(round, async () => report = report with { LightningProblem = await PlanNew(round, Method.Lightning, config.Lightning!, ct) });
            if (report.OnchainWaiting > 0)
                await Try(round, async () => report = report with { OnchainProblem = await PlanNew(round, Method.Onchain, config.Onchain!, ct) });
        }
        catch (BringinApiException e)
        {
            // The key is refused, or Bringin is away: every other request would end the same way.
            return report with { Problem = e.IsAboutKey ? e.Message : $"{e.Message} It is tried again automatically." };
        }
        return report with
        {
            Problem = round.Problem,
            LightningProblem = round.Stuck.GetValueOrDefault(Method.Lightning) ?? report.LightningProblem,
            OnchainProblem = round.Stuck.GetValueOrDefault(Method.Onchain) ?? report.OnchainProblem
        };
    }

    private async Task Try(Round round, Func<Task> step)
    {
        try
        {
            await step();
        }
        catch (BringinApiException e) when (!e.IsAboutKey && !e.IsAway)
        {
            round.Problem ??= $"{e.Message} It is tried again automatically.";
        }
        catch (Exception e) when (e is not (BringinApiException or OperationCanceledException))
        {
            log?.Invoke(e);
            round.Problem ??= "BTCPay Server could not complete a step. It is tried again automatically. The server log has the details.";
        }
    }

    /// <summary>
    /// Stops what has not been paid, when the store is disconnected. A payment that is under way arrives at
    /// Bringin as usual.
    /// </summary>
    public async Task Stop(StoreConfig config, CancellationToken ct = default)
    {
        const string reason = "The store was disconnected.";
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
                    await ReleaseUnlessArrived(round, forward, payout, reason, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Its payout is cancelled or on its way. The records stay as they are, so nothing is sent twice.
                log?.Invoke(e);
            }
        }
    }

    private async Task Advance(Round round, Forward forward, CancellationToken ct)
    {
        // Each state falls through to the next one as far as it goes now.
        var isOn = (forward.Method == Method.Lightning ? round.Config.Lightning : round.Config.Onchain) is not null;
        if (forward.State == ForwardState.Planned)
        {
            if (!isOn)
                await Release(forward, "Forwarding was switched off.");
            else
                await Order(round, forward, ct);
        }
        if (forward.State == ForwardState.Created)
            await CreatePayout(round, forward, isOn, ct);
        if (forward.State == ForwardState.Sending)
            await FollowPayout(round, forward, ct);
        else if (forward.State == ForwardState.Sent && IsDue(forward))
            await FollowDeposit(round, forward, ct);
    }

    private async Task Order(Round round, Forward forward, CancellationToken ct)
    {
        var config = round.Config;
        var reference = new string($"BTCPay {config.StoreName}".Where(c => !char.IsControl(c)).ToArray()).Trim();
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
            await Release(forward, "Bringin answered with another amount or without an address.");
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
                await Release(forward, "Forwarding was switched off.");
                return;
            }
            if (HasExpired(forward, ExpiryMargin))
            {
                await Release(forward, "The invoice expired before it could be paid.");
                return;
            }
            // It waited since: the wallet or the auto-swap may have changed.
            if (await payouts.WhyNot(forward.StoreId, forward.Method, ct) is not null ||
                (Age(forward) > ExpiryMargin && !(await GetOptions(round, ct)).AutoSwapActive))
                return;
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
                    round.Stuck[forward.Method] = "A transfer waits because BTCPay Server has another open payout to the same address. Check Payouts.";
                return;
            }
        }
        else
        {
            forward.PayoutId = existing.Id;
        }
        await Move(forward, ForwardState.Sending);
    }

    private async Task FollowPayout(Round round, Forward forward, CancellationToken ct)
    {
        var payout = await payouts.Find(forward, ct);
        // Gone from BTCPay: nobody knows whether it paid, so it is neither sent again nor called paid.
        if (payout is null)
        {
            if (forward.Error is null)
            {
                forward.Error = "The payout was not found in BTCPay Server. Check your wallet.";
                await Move(forward, ForwardState.Sending);
            }
            return;
        }
        if (payout.Txid is { } txid && txid != forward.Txid && forward.DepositId is not null)
        {
            // Also after a fee bump, which gives the payment another id.
            try
            {
                await round.Config.Api.SetTransaction(forward.DepositId, txid, ct);
            }
            catch (BringinApiException e) when (e.Status is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
            {
                // Bringin knows this transaction from another deposit, or the store has another key by now.
                // The payment is not affected, only the status shown here.
            }
            forward.Txid = txid;
            await Move(forward, ForwardState.Sending);
        }
        var isLightning = forward.Method == Method.Lightning;
        var isLate = isLightning ? HasExpired(forward, -LateLightning) : Age(forward) > LateOnchain;
        switch (payout.Progress)
        {
            case PayoutProgress.Paid:
                forward.Error = null;
                await Move(forward, ForwardState.Sent);
                break;
            case PayoutProgress.Cancelled:
                await ReleaseUnlessArrived(round, forward, payout, "The payout was cancelled.", ct);
                break;
            case PayoutProgress.Waiting when (HasExpired(forward, TimeSpan.Zero) || (!isLightning && Age(forward) > GiveUpOnchain)) &&
                                             await payouts.TryCancel(forward, ct):
                await ReleaseUnlessArrived(round, forward, payout, isLightning
                    ? "The invoice expired before the payment went through."
                    : "The payment was not sent within a day.", ct);
                break;
            case PayoutProgress.Waiting when isLate:
                round.Stuck[forward.Method] = isLightning
                    ? "A transfer could not be paid from your Lightning node. Check your node."
                    : "A transfer has not left your wallet yet. Check that the wallet has enough Bitcoin for the amount and the network fee.";
                break;
            case PayoutProgress.InProgress when isLate:
                // Your node may never say how it ended, for example after a crash. Bringin knows if it arrived.
                if (!await MovedBecauseArrived(round, forward, ct))
                    round.Stuck[forward.Method] = isLightning
                        ? "A Lightning payment to Bringin is still open on your node. It is not sent again until your node says how it ended."
                        : "A transfer is waiting for its confirmation on the Bitcoin network.";
                break;
        }
    }

    /// <summary>
    /// BTCPay has not paid it, but the merchant may have paid the same invoice by hand, or marked a payment that
    /// went out as unpaid. So Bringin is asked first; without an answer nothing is released.
    /// </summary>
    private async Task ReleaseUnlessArrived(Round round, Forward forward, Payout payout, string reason, CancellationToken ct)
    {
        if (await MovedBecauseArrived(round, forward, ct))
            return;
        if (payout.Txid is not null || forward.Txid is not null)
        {
            // A transaction went out. If it was replaced or dropped, only the merchant can tell.
            forward.Error = "The payout was cancelled after its transaction was sent. Check your wallet.";
            await Move(forward, ForwardState.Sent);
            return;
        }
        await Release(forward, reason);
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
        catch (BringinApiException e) when (e.Status == HttpStatusCode.NotFound)
        {
            // Another business is connected now, so nobody can tell: not sent again.
            forward.Error = OtherConnection;
        }
        await Move(forward, ForwardState.Sent);
        return true;
    }

    private const string OtherConnection = "This payment was made with another Bringin connection. Check it in the Bringin app.";

    /// <summary>Once a minute for an hour, then once an hour: a check at Bringin's partner can take days.</summary>
    private bool IsDue(Forward forward)
    {
        var sinceUpdate = Now.UtcDateTime - forward.UpdatedAt;
        return Age(forward) < TimeSpan.FromHours(1) ? sinceUpdate >= TimeSpan.FromSeconds(50)
            : Age(forward) < TimeSpan.FromDays(60) && sinceUpdate >= TimeSpan.FromHours(1);
    }

    private async Task FollowDeposit(Round round, Forward forward, CancellationToken ct)
    {
        BringinApi.Deposit deposit;
        try
        {
            deposit = await round.Config.Api.GetDeposit(forward.DepositId!, ct);
        }
        catch (BringinApiException e) when (e.Status == HttpStatusCode.NotFound)
        {
            forward.Error = OtherConnection;
            await Move(forward, ForwardState.Sent);
            return;
        }
        forward.DepositStatus = deposit.Status;
        forward.Euros = deposit.EurosCredited;
        forward.Error = deposit.Status switch
        {
            "on_hold" => "Bringin's partner is checking this payment. The euros arrive after the check.",
            "needs_attention" => "Bringin has not converted this payment yet. The Bitcoin may be on your Bringin account. Contact support@bringin.xyz.",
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

    private async Task<long> Waiting(StoreConfig config, string method) =>
        (await store.GetWaiting(config.StoreId, method)).Sum(c => c.AmountSats);

    private async Task<string?> PlanNew(Round round, string method, ForwardPlanner.Rules rules, CancellationToken ct)
    {
        var config = round.Config;
        if (await payouts.WhyNot(config.StoreId, method, ct) is { } reason)
            return reason;
        var options = await GetOptions(round, ct);
        if (!options.AutoSwapActive)
            return "Auto-swap is off in Bringin, so Bitcoin would not become euros. Switch it on in the Bringin app.";
        // After failures the next try waits longer each time: 5, 10, 20, 40, then 60 minutes.
        var (failures, last) = await store.GetFailures(config.StoreId, method);
        if (!rules.Now && failures > 0 && last is { } at &&
            Now.UtcDateTime - at < TimeSpan.FromMinutes(Math.Min(60, 5 * Math.Pow(2, Math.Min(failures, 10) - 1))))
            return failures < 3 ? null : $"The last {failures} payments to Bringin did not go through. The next try follows within an hour.";

        string? note = null;
        for (var i = 0; i < MaxOpenLightning; i++)
        {
            var open = (await store.GetOpen(config.StoreId))
                // One that hangs on the node for long does not take a place for ever.
                .Count(f => f.Method == method && f.State != ForwardState.Sent &&
                            !(method == Method.Lightning && HasExpired(f, -LateLightning)));
            // Onchain every deposit goes to the same address, which BTCPay pays one at a time.
            if (open >= (method == Method.Lightning ? MaxOpenLightning : 1))
                break;
            var outcome = ForwardPlanner.For(method, await store.GetWaiting(config.StoreId, method), rules, options);
            if (outcome.TooLarge.Count > 0)
                note = outcome.TooLarge.Count == 1
                    ? "One Lightning payment is above the limit of a single transfer and stays in your wallet."
                    : $"{outcome.TooLarge.Count} Lightning payments are above the limit of a single transfer and stay in your wallet.";
            if (outcome.Next is not { } plan)
                break;
            var forward = await store.Plan(config.StoreId, method, plan.Credits, plan.AmountSats);
            if (forward is null)
                break;
            await Advance(round, forward, ct);
            if (forward.State == ForwardState.Released)
                break;
        }
        return note;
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
