#nullable enable
using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using NBitcoin;
using NBitcoin.BIP322;

namespace BTCPayServer.Plugins.Bringin.Core;

/// <summary>Proves that the store's hot wallet belongs to the business: one signed message, no payment.</summary>
public static class WalletProof
{
    public const string NativeSegwit = "BIP84";
    public const string Legacy = "BIP44";

    private static string Message(string address, string businessId, DateTime date) =>
        $"I am verifying ownership of the wallet address {address} as {businessId}. This message was signed on " +
        $"{date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)} to confirm my control over this wallet.";

    /// <summary>
    /// Signs with the key of the first receive address (0/0). Only a message about that very address is
    /// signed, so a wrong answer from outside cannot get a signature under anything else.
    /// </summary>
    public static string Sign(ExtKey accountKey, string scriptType, string businessId, string address, string message,
        Network network, DateTimeOffset? now = null)
    {
        var key = accountKey.Derive(new KeyPath("0/0")).PrivateKey;
        var type = scriptType == NativeSegwit ? ScriptPubKeyType.Segwit : ScriptPubKeyType.Legacy;
        if (key.PubKey.GetAddress(type, network).ToString() != address)
            throw new InvalidOperationException("Bringin asks for a signature of an address that is not the first one of this wallet.");
        // Bringin gives this id, and it becomes a part of the message.
        if (!Regex.IsMatch(businessId, "^[A-Za-z0-9-]{1,64}\\z"))
            throw new InvalidOperationException("Bringin gave an unexpected account id.");
        var today = (now ?? DateTimeOffset.UtcNow).UtcDateTime.Date;
        if (!new[] { -1, 0, 1 }.Any(day => message == Message(address, businessId, today.AddDays(day))))
            throw new InvalidOperationException("Bringin asks for a signature under an unexpected message.");
        // The common "Bitcoin Signed Message" format, which is defined on the legacy address of the key.
        var signature = key.SignBIP322(key.PubKey.GetAddress(ScriptPubKeyType.Legacy, network), message, SignatureType.Legacy).ToBytes();
        // BIP-137: the first byte also says which kind of address it is.
        if (type == ScriptPubKeyType.Segwit && signature[0] is >= 31 and <= 34)
            signature[0] += 8;
        return Convert.ToBase64String(signature);
    }
}
