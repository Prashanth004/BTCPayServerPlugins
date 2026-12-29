#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace BTCPayServer.Plugins.Bringin.Core;

/// <summary>What to send to Bringin now. Pure arithmetic: no clock, no network.</summary>
public static class ForwardPlanner
{
    /// <summary>
    /// The most one Lightning forward is worth. Above EUR 1,000 a Lightning payment is not accepted, and
    /// the euro price moves between our reading it and the payment.
    /// </summary>
    public const decimal LightningMaxEuros = 950m;

    public record Rules(
        /// <summary>Euros. 0: every payment at once.</summary>
        decimal ThresholdEuros,
        /// <summary>Kept in the wallet for network fees.</summary>
        decimal FeeReservePercent,
        /// <summary>The merchant asked for it now: the threshold does not count.</summary>
        bool Now = false,
        /// <summary>When it was switched on. Earlier payments stay in the wallet.</summary>
        DateTimeOffset? Since = null);

    public record Plan(IReadOnlyList<Credit> Credits, long AmountSats);

    public record Outcome(
        Plan? Next,
        long WaitingSats,
        /// <summary>Single payments too large for Lightning. They stay in the wallet.</summary>
        IReadOnlyList<Credit> TooLarge);

    public static Outcome For(string method, IEnumerable<Credit> credits, Rules rules, BringinApi.DepositOptions options)
    {
        var rate = options.EurosPerBitcoin;
        if (rate <= 0)
            throw new ArgumentException("The exchange rate must be positive", nameof(options));
        var isLightning = method == Method.Lightning;
        var limits = isLightning ? options.Lightning : options.Onchain;
        var maximum = isLightning
            ? Math.Min(limits.MaximumSats ?? long.MaxValue, Sats(LightningMaxEuros, rate))
            : limits.MaximumSats ?? long.MaxValue;

        var tooLarge = new List<Credit>();
        var fitting = new List<Credit>();
        foreach (var credit in credits.OrderBy(c => c.ReceivedAt).ThenBy(c => c.PaymentId, StringComparer.Ordinal))
            (AfterReserve(credit.AmountSats, rules) > maximum ? tooLarge : fitting).Add(credit);

        var waiting = fitting.Sum(c => c.AmountSats);
        if (!rules.Now && waiting < Sats(rules.ThresholdEuros, rate))
            return new Outcome(null, waiting, tooLarge);

        // Oldest first, whole payments only, as many as fit.
        var chosen = new List<Credit>();
        long total = 0;
        foreach (var credit in fitting)
        {
            if (AfterReserve(total + credit.AmountSats, rules) > maximum)
                continue;
            chosen.Add(credit);
            total += credit.AmountSats;
        }
        var amount = AfterReserve(total, rules);
        return amount < Math.Max(1, limits.MinimumSats)
            ? new Outcome(null, waiting, tooLarge)
            : new Outcome(new Plan(chosen, amount), waiting, tooLarge);
    }

    private static long Sats(decimal euros, decimal rate) => (long)Math.Floor(euros * 100_000_000m / rate);
    private static long AfterReserve(long sats, Rules rules) =>
        (long)Math.Floor(sats * (100m - Math.Clamp(rules.FeeReservePercent, 0m, 10m)) / 100m);
}
