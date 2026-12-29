#nullable enable
using System;
using NBitcoin;
using NBitcoin.BIP322;

namespace BTCPayServer.Plugins.Bringin.Core;

/// <summary>Proves that the store's hot wallet belongs to the business: one signed message, no payment.</summary>
public static class WalletProof
{
    public const string NativeSegwit = "BIP84";
    public const string Legacy = "BIP44";

    /// <summary>
    /// Signs with the key of the first receive address (0/0). Only a message about that very address is
    /// signed, so a wrong answer from outside cannot get a signature under anything else.
    /// </summary>
    public static string Sign(ExtKey accountKey, string scriptType, string address, string message, Network network)
    {
        var key = accountKey.Derive(new KeyPath("0/0")).PrivateKey;
        var type = scriptType == NativeSegwit ? ScriptPubKeyType.Segwit : ScriptPubKeyType.Legacy;
        if (key.PubKey.GetAddress(type, network).ToString() != address)
            throw new InvalidOperationException("Bringin asks for a signature of an address that is not the first one of this wallet.");
        if (!message.StartsWith($"I am verifying ownership of the wallet address {address} as ", StringComparison.Ordinal) ||
            message.Length > 400)
            throw new InvalidOperationException("Bringin asks for a signature under an unexpected message.");
        // The common "Bitcoin Signed Message" format, which is defined on the legacy address of the key.
        var signature = key.SignBIP322(key.PubKey.GetAddress(ScriptPubKeyType.Legacy, network), message, SignatureType.Legacy).ToBytes();
        // BIP-137: the first byte also says which kind of address it is.
        if (type == ScriptPubKeyType.Segwit && signature[0] is >= 31 and <= 34)
            signature[0] += 8;
        return Convert.ToBase64String(signature);
    }
}
