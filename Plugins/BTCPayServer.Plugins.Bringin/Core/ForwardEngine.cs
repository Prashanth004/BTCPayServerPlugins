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
public class ForwardEngine(IForwardStore store, IPayouts payouts, Func<DateTimeOffset>? clock = null)
{
    /// <summary>An invoice this close to its end is not paid any more.</summary>
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(2);
    /// <summary>More Lightning payments at once only fill the channel.</summary>
    private const int MaxOpenLightning = 5;

    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();

    public async Task<StoreReport> Run(StoreConfig config, CancellationToken ct = default)
    {
        // One forward in trouble never holds up the others.
        BringinApiException? trouble = null;
        try
        {
            foreach (var forward in await store.GetOpen(config.StoreId))
            {
                try
                {
                    await Advance(config, forward, ct);
                }
                catch (BringinApiException e) when (!e.IsAboutKey)
                {
                    trouble ??= e;
                }
            }
            var report = await PlanNew(config, ct);
            return trouble is null || report.Problem is not null ? report : report with { Problem = Later(trouble) };
        }
        catch (BringinApiException e) when (e.IsAboutKey)
        {
            return StoreReport.Fine with { Problem = e.Message };
        }
        catch (BringinApiException e)
        {
            // Bringin is away. What was paid is paid; the rest waits.
            return StoreReport.Fine with { Problem = Later(e) };
        }
    }

    /// <summary>
    /// Stops what has not been paid, when the store is disconnected. A payment that is under way arrives at
    /// Bringin as usual.
    /// </summary>
    public async Task Stop(string storeId, CancellationToken ct = default)
    {
        const string reason = "The store was disconnected.";
        foreach (var forward in await store.GetOpen(storeId))
        {
            if (forward.State is ForwardState.Sent)
                continue;
            if (await payouts.Find(forward, ct) is not { } payout)
            {
                // One that had a payout and lost it may have paid.
                if (forward.State != ForwardState.Sending)
                    await Release(forward, reason);
                continue;
            }
            forward.PayoutId = payout.Id;
            if (payout.Progress == PayoutProgress.Cancelled ||
                (payout.Progress == PayoutProgress.Waiting && await payouts.TryCancel(forward, ct)))
                await Release(forward, reason);
            else if (forward.State != ForwardState.Sending)
                await Move(forward, ForwardState.Sending);
        }
    }

    private static string Later(BringinApiException e) => $"{e.Message} It is tried again automatically.";

    private async Task Advance(StoreConfig config, Forward forward, CancellationToken ct)
    {
        // Each state falls through to the next one as far as it goes now.
        if (forward.State == ForwardState.Planned)
        {
            if ((forward.Method == Method.Lightning ? config.Lightning : config.Onchain) is null)
                await Release(forward, "Forwarding was switched off.");
            else
                await Order(config, forward, ct);
        }
        if (forward.State == ForwardState.Created)
            await CreatePayout(forward, ct);
        if (forward.State == ForwardState.Sending)
            await FollowPayout(config, forward, ct);
        if (forward.State == ForwardState.Sent)
            await FollowDeposit(config, forward, ct);
    }

    private async Task Order(StoreConfig config, Forward forward, CancellationToken ct)
    {
        var reference = $"BTCPay {config.StoreName}".Trim();
        reference = new string(reference.Where(c => !char.IsControl(c)).ToArray());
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
        forward.ExpiresAt = deposit.ExpiresAt?.UtcDateTime;
        await Move(forward, ForwardState.Created);
    }

    private async Task CreatePayout(Forward forward, CancellationToken ct)
    {
        // The server may have stopped between creating it and writing it down.
        var existing = await payouts.Find(forward, ct);
        if (existing is null)
        {
            if (HasExpired(forward, ExpiryMargin))
            {
                await Release(forward, "The invoice expired before it could be paid.");
                return;
            }
            // The wallet may have changed since it was planned.
            if (await payouts.WhyNot(forward.StoreId, forward.Method, ct) is not null)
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
                return;
        }
        else
        {
            forward.PayoutId = existing.Id;
        }
        await Move(forward, ForwardState.Sending);
    }

    private async Task FollowPayout(StoreConfig config, Forward forward, CancellationToken ct)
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
                await config.Api.SetTransaction(forward.DepositId, txid, ct);
            }
            catch (BringinApiException e) when (e.Status is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
            {
                // Bringin knows this transaction from another deposit, or the store has another key by now.
                // The payment is not affected, only the status shown here.
            }
            forward.Txid = txid;
            await Move(forward, ForwardState.Sending);
        }
        switch (payout.Progress)
        {
            case PayoutProgress.Paid:
                forward.Error = null;
                await Move(forward, ForwardState.Sent);
                break;
            case PayoutProgress.Cancelled:
                await Release(forward, "The payout was cancelled.");
                break;
            case PayoutProgress.Waiting when HasExpired(forward, TimeSpan.Zero) && await payouts.TryCancel(forward, ct):
                await Release(forward, "The invoice expired before the payment went through.");
                break;
        }
    }

    private async Task FollowDeposit(StoreConfig config, Forward forward, CancellationToken ct)
    {
        // Every round for an hour, then once an hour: a check at Bringin's partner can take days.
        var age = Now.UtcDateTime - forward.CreatedAt;
        if (age > TimeSpan.FromDays(60) ||
            (age > TimeSpan.FromHours(1) && Now.UtcDateTime - forward.UpdatedAt < TimeSpan.FromHours(1)))
            return;
        BringinApi.Deposit deposit;
        try
        {
            deposit = await config.Api.GetDeposit(forward.DepositId!, ct);
        }
        catch (BringinApiException e) when (e.Status == HttpStatusCode.NotFound)
        {
            forward.Error = "This payment was made with another Bringin connection. Check it in the Bringin app.";
            await Move(forward, ForwardState.Sent);
            return;
        }
        var done = deposit.Status == "converted";
        forward.DepositStatus = deposit.Status;
        forward.Euros = deposit.EurosCredited;
        forward.Error = deposit.Status switch
        {
            "on_hold" => "Bringin's partner is checking this payment. The euros arrive after the check.",
            "failed" => "Bringin could not convert this payment. Contact support@bringin.xyz.",
            _ => null
        };
        await Move(forward, done ? ForwardState.Converted : ForwardState.Sent);
    }

    private bool HasExpired(Forward forward, TimeSpan margin) =>
        forward.ExpiresAt is { } at && at < (Now + margin).UtcDateTime;

    private async Task<StoreReport> PlanNew(StoreConfig config, CancellationToken ct)
    {
        var report = StoreReport.Fine with
        {
            LightningWaiting = config.Lightning is null ? 0 : await Waiting(config, Method.Lightning),
            OnchainWaiting = config.Onchain is null ? 0 : await Waiting(config, Method.Onchain)
        };
        if (report.LightningWaiting == 0 && report.OnchainWaiting == 0)
            return report;
        var options = await config.Api.GetDepositOptions(ct);
        if (!options.AutoSwapActive)
            return report with { Problem = "Auto-swap is off in Bringin, so Bitcoin would not become euros. Switch it on in the Bringin app." };
        if (config.Lightning is { } lightning)
            report = report with { LightningProblem = await PlanMethod(config, Method.Lightning, lightning, options, ct) };
        if (config.Onchain is { } onchain)
            report = report with { OnchainProblem = await PlanMethod(config, Method.Onchain, onchain, options, ct) };
        return report;
    }

    private async Task<long> Waiting(StoreConfig config, string method) =>
        (await store.GetWaiting(config.StoreId, method)).Sum(c => c.AmountSats);

    private async Task<string?> PlanMethod(StoreConfig config, string method, ForwardPlanner.Rules rules,
        BringinApi.DepositOptions options, CancellationToken ct)
    {
        if (await payouts.WhyNot(config.StoreId, method, ct) is { } reason)
            return reason;
        // After failures the next try waits longer each time: 5, 10, 20, 40, then 60 minutes.
        var (failures, last) = await store.GetFailures(config.StoreId, method);
        if (!rules.Now && failures > 0 && last is { } at &&
            Now.UtcDateTime - at < TimeSpan.FromMinutes(Math.Min(60, 5 * Math.Pow(2, Math.Min(failures, 10) - 1))))
            return failures < 3 ? null : $"The last {failures} payments to Bringin did not go through. The next try follows within an hour.";

        string? note = null;
        for (var i = 0; i < MaxOpenLightning; i++)
        {
            var open = (await store.GetOpen(config.StoreId))
                .Count(f => f.Method == method && f.State != ForwardState.Sent);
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
            await Advance(config, forward, ct);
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
