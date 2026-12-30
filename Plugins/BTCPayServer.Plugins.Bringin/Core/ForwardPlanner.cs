#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace BTCPayServer.Plugins.Bringin.Core;

/// <summary>What to send to Bringin now. Pure arithmetic: no clock, no network.</summary>
public static class ForwardPlanner
{
    /// <summary>With some room below what Lightning takes, because the euro price moves between our reading it and the payment.</summary>
    public const decimal LightningMaxEuros = 950m;
    /// <summary>The rest stays in the wallet for network fees, as in version 1.</summary>
    private const decimal SentPercent = 99m;

    /// <param name="ThresholdEuros">Nothing is sent before this much has come into a wallet.</param>
    /// <param name="Now">The merchant asked for it now: the threshold does not count.</param>
    /// <param name="Since">When it was switched on. Earlier payments stay in the wallet.</param>
    public record Rules(decimal ThresholdEuros, bool Now = false, DateTimeOffset? Since = null);

    /// <param name="SpendableSats">What the wallet holds and no other transfer needs.</param>
    /// <param name="FeeSats">What has to be left of it for the network fee, at most.</param>
    public record Wallet(string Method, long SpendableSats, long FeeSats = 0);

    public record Plan(string Method, IReadOnlyList<Credit> Credits, long AmountSats);

    /// <summary>Why nothing goes although the threshold is reached.</summary>
    public enum Lack { None, Payments, Balance }

    /// <param name="TooLarge">Payments that this wallet cannot send. They stay where they are.</param>
    public record Outcome(Plan? Next, int TooLarge, Lack Lack = Lack.None);

    /// <summary>A wallet sends only what came into it.</summary>
    public static Outcome For(IEnumerable<Credit> credits, Rules rules, BringinApi.DepositOptions options, Wallet wallet)
    {
        var rate = options.EurosPerBitcoin;
        if (rate <= 0)
            throw new ArgumentException("The exchange rate must be positive", nameof(options));
        long Sats(decimal euros) => (long)Math.Floor(euros * 100_000_000m / rate);
        var limits = wallet.Method == Method.Lightning ? options.Lightning : options.Onchain;
        var limit = Math.Min(limits.MaximumSats ?? long.MaxValue, wallet.Method == Method.Lightning ? Sats(LightningMaxEuros) : long.MaxValue);

        var ordered = credits.Where(c => c.Method == wallet.Method).OrderBy(c => c.ReceivedAt).ThenBy(c => c.PaymentId, StringComparer.Ordinal).ToList();
        // Not counted, or the threshold would always be reached.
        var fitting = ordered.Where(c => ToSend(c.AmountSats) <= limit).ToList();
        var tooLarge = ordered.Count - fitting.Count;
        var total = fitting.Sum(c => c.AmountSats);
        if (total == 0 || (!rules.Now && total < Sats(rules.ThresholdEuros)))
            return new Outcome(null, tooLarge);
        var minimum = Math.Max(1, limits.MinimumSats);
        if (ToSend(total) < minimum)
            return new Outcome(null, tooLarge, Lack.Payments);

        // Oldest first, whole payments only, as many as fit.
        var chosen = new List<Credit>();
        long sum = 0;
        foreach (var credit in fitting.Where(c => sum + c.AmountSats <= wallet.SpendableSats && ToSend(sum + c.AmountSats) <= limit))
        {
            chosen.Add(credit);
            sum += credit.AmountSats;
        }
        // A wallet that holds little else than these payments pays its network fee from them.
        var amount = Math.Min(ToSend(sum), wallet.SpendableSats - wallet.FeeSats);
        return amount >= minimum
            ? new Outcome(new Plan(wallet.Method, chosen, amount), tooLarge)
            : new Outcome(null, tooLarge, sum == total ? Lack.Payments : Lack.Balance);
    }

    private static long ToSend(long sats) => (long)Math.Floor(sats * SentPercent / 100m);
}
