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
    public DateTimeOffset? EnabledSince { get; set; }
    /// <summary>Euros. 0: every payment.</summary>
    public decimal Threshold { get; set; }
    public bool UseLightning { get; set; } = true;

    /// <summary>The onchain wallet Bringin knows as the merchant's own.</summary>
    public string? WalletId { get; set; }
    /// <summary>Its derivation scheme: another wallet has to be verified again.</summary>
    public string? WalletDerivation { get; set; }
    public bool WalletVerified { get; set; }

    public BringinSettings Copy() => (BringinSettings)MemberwiseClone();
}
