#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace BTCPayServer.Plugins.Bringin.Core;

/// <summary>What to send to Bringin now. Pure arithmetic: no clock, no network.</summary>
public static class ForwardPlanner
{
    /// <summary>
    /// Up to here a transfer goes over Lightning, above it onchain. Above EUR 1,000 Bringin takes no Lightning
    /// payment, and the euro price moves between our reading it and the payment.
    /// </summary>
    public const decimal LightningMaxEuros = 950m;
    /// <summary>The rest stays in the wallet for network fees, as in version 1.</summary>
    private const decimal SentPercent = 99m;

    /// <param name="ThresholdEuros">0: every payment at once.</param>
    /// <param name="Now">The merchant asked for it now: the threshold does not count.</param>
    /// <param name="Since">When it was switched on. Earlier payments stay in the wallet.</param>
    public record Rules(decimal ThresholdEuros, bool Now = false, DateTimeOffset? Since = null);

    /// <param name="SpendableSats">What the wallet holds and no other transfer needs.</param>
    /// <param name="IsBusy">It has as many open transfers as it can take.</param>
    /// <param name="IsShared">Other stores use it too: it pays only for what this store received in it.</param>
    public record Wallet(string Method, long SpendableSats, bool IsBusy = false, bool IsShared = false);

    public record Plan(string Method, IReadOnlyList<Credit> Credits, long AmountSats);

    /// <param name="TooLarge">Payments that no wallet can send. They stay where they are.</param>
    public record Outcome(Plan? Next, int TooLarge);

    /// <param name="wallets">Those that can pay now.</param>
    public static Outcome For(IEnumerable<Credit> credits, Rules rules, BringinApi.DepositOptions options, IReadOnlyCollection<Wallet> wallets)
    {
        var rate = options.EurosPerBitcoin;
        if (rate <= 0)
            throw new ArgumentException("The exchange rate must be positive", nameof(options));
        long Sats(decimal euros) => (long)Math.Floor(euros * 100_000_000m / rate);
        var lightningMax = Math.Min(options.Lightning.MaximumSats ?? long.MaxValue, Sats(LightningMaxEuros));
        long Limit(Wallet wallet) => wallet.Method == Method.Lightning ? lightningMax : options.Onchain.MaximumSats ?? long.MaxValue;
        long Most(Wallet wallet) => Math.Min(Limit(wallet), ToSend(wallet.SpendableSats));

        var ordered = credits.OrderBy(c => c.ReceivedAt).ThenBy(c => c.PaymentId, StringComparer.Ordinal).ToList();
        // Not counted, or the threshold would always be reached.
        var tooLarge = ordered.Where(c => ToSend(c.AmountSats) > lightningMax && wallets.All(w => ToSend(c.AmountSats) > Most(w))).ToList();
        var fitting = ordered.Except(tooLarge).ToList();
        var total = fitting.Sum(c => c.AmountSats);
        if (fitting.Count == 0 || (!rules.Now && total < Sats(rules.ThresholdEuros)))
            return new Outcome(null, tooLarge.Count);

        // By the amount; the other wallet only when this one does not hold enough.
        var first = ToSend(total) <= lightningMax ? Method.Lightning : Method.Onchain;
        foreach (var wallet in wallets.OrderBy(w => w.Method == first ? 0 : 1))
        {
            // Oldest first, whole payments only, as many as fit.
            var chosen = new List<Credit>();
            long sum = 0;
            foreach (var credit in fitting.Where(c => !wallet.IsShared || c.Method == wallet.Method))
            {
                if (ToSend(sum + credit.AmountSats) > Most(wallet))
                    continue;
                chosen.Add(credit);
                sum += credit.AmountSats;
            }
            var minimum = (wallet.Method == Method.Lightning ? options.Lightning : options.Onchain).MinimumSats;
            if (ToSend(sum) < Math.Max(1, minimum))
                continue;
            return new Outcome(wallet.IsBusy ? null : new Plan(wallet.Method, chosen, ToSend(sum)), tooLarge.Count);
        }
        return new Outcome(null, tooLarge.Count);
    }

    private static long ToSend(long sats) => (long)Math.Floor(sats * SentPercent / 100m);
}
