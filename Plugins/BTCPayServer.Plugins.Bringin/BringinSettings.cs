#nullable enable
using System;

namespace BTCPayServer.Plugins.Bringin;

/// <summary>What one store has set, kept with the store.</summary>
public class BringinSettings
{
    /// <summary>Another name than up to 1.x, whose key and API do not work any more.</summary>
    public const string Name = "BringinForwarding";
    public const string OldName = "BringinSettings";

    /// <summary>The API key, encrypted with the keys of this server.</summary>
    public string ProtectedKey { get; set; } = "";
    /// <summary>Bringin's id of the business. Names can be the same.</summary>
    public string? BusinessId { get; set; }
    public string? Business { get; set; }
    public string? KeyName { get; set; }
    public DateTimeOffset? KeyExpiresAt { get; set; }

    /// <summary>On since then; payments from before stay in the wallet. Null: off.</summary>
    public DateTimeOffset? LightningSince { get; set; }
    public decimal LightningThreshold { get; set; }
    public DateTimeOffset? OnchainSince { get; set; }
    public decimal OnchainThreshold { get; set; } = 950m;
    /// <summary>Percent kept in the wallet for network fees.</summary>
    public decimal FeeReserve { get; set; } = 1m;

    /// <summary>The onchain wallet Bringin knows as the merchant's own.</summary>
    public string? WalletId { get; set; }
    /// <summary>Its derivation scheme: another wallet has to be verified again.</summary>
    public string? WalletDerivation { get; set; }
    public bool WalletVerified { get; set; }

    /// <summary>
    /// The Lightning node that was confirmed to belong to the business. Payments are declared to Bringin as coming
    /// from the merchant's own wallet, which a shared node or a custodial service is not. Another node has to be
    /// confirmed again; the node of the server only a server admin can confirm.
    /// </summary>
    public string? OwnNode { get; set; }

    /// <summary>The problem the merchant was last told about, so they are told once.</summary>
    public string? NotifiedProblem { get; set; }
}
