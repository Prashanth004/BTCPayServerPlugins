#nullable enable
using System;

namespace BTCPayServer.Plugins.Bringin.Core;

public static class Method
{
    public const string Lightning = "lightning";
    public const string Onchain = "onchain";
}

/// <summary>One payment of a customer that is to become euros. Never split. The method is the wallet it came into.</summary>
public record Credit(string PaymentId, string InvoiceId, string Method, long AmountSats, DateTimeOffset ReceivedAt);

public static class ForwardState
{
    /// <summary>Its credits are reserved. Bringin may or may not know about it.</summary>
    public const string Planned = "planned";
    /// <summary>Bringin gave an invoice or address. No payout is known.</summary>
    public const string Created = "created";
    /// <summary>A payout exists in BTCPay.</summary>
    public const string Sending = "sending";
    /// <summary>The wallet has paid.</summary>
    public const string Sent = "sent";
    /// <summary>The euros are on the account.</summary>
    public const string Converted = "converted";
    /// <summary>It paid nothing; its credits are free for another one.</summary>
    public const string Released = "released";
}

/// <summary>One payment to Bringin.</summary>
public class Forward
{
    /// <summary>Also the idempotency key at Bringin.</summary>
    public string Id { get; set; } = "";
    public string StoreId { get; set; } = "";
    public string Method { get; set; } = "";
    public string State { get; set; } = "";
    public long AmountSats { get; set; }
    public string? DepositId { get; set; }
    /// <summary>The invoice or address.</summary>
    public string? Destination { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public string? PayoutId { get; set; }
    public string? Txid { get; set; }
    /// <summary>Bringin knows the transaction.</summary>
    public bool IsTxidReported { get; set; }
    /// <summary>As Bringin last reported it.</summary>
    public string? DepositStatus { get; set; }
    public string? Euros { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
