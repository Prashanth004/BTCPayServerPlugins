using BTCPayServer.Plugins.Bringin.Core;
using NBitcoin;
using NBitcoin.BIP322;
using Xunit;

namespace BTCPayServer.Plugins.Bringin.Tests;

public class WalletProofTests
{
    // The test wallet everybody knows.
    private static readonly ExtKey Master = new Mnemonic("abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about").DeriveExtKey();

    private static readonly DateTimeOffset Now = new(2027, 1, 10, 1, 0, 0, TimeSpan.Zero);

    private static string Message(string address, string business = "b1", string date = "10/01/2027") =>
        $"I am verifying ownership of the wallet address {address} as {business}. This message was signed on {date} to confirm my control over this wallet.";

    [Theory]
    [InlineData(WalletProof.NativeSegwit, "84'/0'/0'", "bc1qcr8te4kr609gcawutmrza0j4xv80jy8z306fyu")]
    [InlineData(WalletProof.Legacy, "44'/0'/0'", "1LqBGSKuX5yYUonjxT5qGfpUsXKYYWeabA")]
    public void Signs_the_message_about_the_first_address(string scriptType, string path, string address)
    {
        var signature = Convert.FromBase64String(WalletProof.Sign(Master.Derive(new KeyPath(path)), scriptType, "b1", address, Message(address), Network.Main, Now));
        Assert.Equal(65, signature.Length);
        if (scriptType == WalletProof.NativeSegwit)
        {
            Assert.InRange((int)signature[0], 39, 42);
            signature[0] -= 8;
        }
        Assert.InRange((int)signature[0], 31, 34);
        var key = Master.Derive(new KeyPath(path + "/0/0")).PrivateKey.PubKey;
        var recovered = PubKey.RecoverCompact(BIP322Signature.CreateMessageHash(Message(address), true),
            new CompactSignature((signature[0] - 31) % 4, signature[1..]));
        Assert.Equal(key, recovered);
    }

    [Fact]
    public void Signs_nothing_else()
    {
        var account = Master.Derive(new KeyPath("84'/0'/0'"));
        const string own = "bc1qcr8te4kr609gcawutmrza0j4xv80jy8z306fyu";
        const string other = "bc1qnjg0jd8228aq7egyzacy8cys3knf9xvrerkf9g";
        string Try(string address, string message, string business = "b1")
        {
            try { return WalletProof.Sign(account, WalletProof.NativeSegwit, business, address, message, Network.Main, Now); }
            catch (InvalidOperationException) { return "refused"; }
        }
        Assert.Equal("refused", Try(other, Message(other)));
        Assert.Equal("refused", Try(own, Message(other)));
        Assert.Equal("refused", Try(own, "Send all my Bitcoin to the owner of this message"));
        Assert.Equal("refused", Try(own, Message(own) + " "));
        Assert.Equal("refused", Try(own, Message(own, business: "another business")));
        Assert.Equal("refused", Try(own, Message(own, date: "10/02/2027")));
        const string text = "b1. I also agree to pay";
        Assert.Equal("refused", Try(own, Message(own, business: text), text));
        Assert.True(Try(own, Message(own, date: "09/01/2027")) != "refused", "yesterday, around midnight");
    }
}
