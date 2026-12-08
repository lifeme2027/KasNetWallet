using System.Text;
using KasNetWallet.Core;
using KasNetWallet.Core.Keystore;
using KasNetWallet.Core.Rpc;
using KasNetWallet.Core.Transfer;
using NKaspa;
using NKaspa.Crypto;
using NKaspa.Policy;

namespace KasNetWallet.Core.Tests;

public class ProIssueTests
{
    const string Password = "correct horse battery";
    const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void AnchorPayload_IsTuwePrefixPlusHash()
    {
        Assert.Equal("TUWE1:" + Hash, AnchorPayload.Text(Hash.ToUpperInvariant()));
        var amount = AnchorPayload.PaySompiFor(MassPolicy.DefaultFor(WalletNetwork.Mainnet), WalletNetwork.Mainnet);
        Assert.True(amount >= 20_000_000UL);
        Assert.Throws<FormatException>(() => AnchorPayload.Text("abc"));
    }

    [Fact]
    public void BuildWithPayload_SignsTheContentHash()
    {
        using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
        var amount = AnchorPayload.PaySompiFor(MassPolicy.DefaultFor(WalletNetwork.Mainnet), WalletNetwork.Mainnet);
        var coin = TestData.FakeCoin(account.Address, 5 * Kas.SompiPerKas, 7);
        var payload = AnchorPayload.Bytes(Hash);
        var plan = TransferService.BuildWithPayload(account, new[] { coin }, account.Address, amount, payload);
        Assert.Equal(amount, plan.AmountSompi);
        Assert.Equal(account.Address, plan.To);
        Assert.Equal("TUWE1:" + Hash, Encoding.UTF8.GetString(plan.Transaction.Payload));
        Assert.True(plan.Transaction.Verify(new[] { coin.Utxo }));
        var mass = MassCalculator.Calculate(plan.Transaction, new[] { coin.Utxo });
        Assert.True(plan.FeeSompi >= MassCalculator.MinimumRelayFee(mass));
    }

    [Fact]
    public void Session_SignsWithoutThePasswordUntilItExpires()
    {
        var dir = Directory.CreateTempSubdirectory("knw-session").FullName;
        try
        {
            var settings = new WalletSettings { Network = WalletNetwork.Mainnet };
            var wallet = new WalletManager(dir, settings, KdfParameters.TestOnly);
            wallet.CreateOrImport(TestData.AbandonMnemonic, Password);
            wallet.Unlock(Password);
            wallet.SaveSession(UnlockSession.Lifetime);
            const string message = "TuweIssue 会员登录\nkaspa:qq\nabc";
            var first = wallet.SignPersonalMessage(message);
            Assert.True(PersonalMessage.VerifyMessage(
                KaspaAddress.Parse(wallet.Address!),
                message,
                SchnorrSignature.Parse(first)));
            wallet.Lock();
            Assert.True(wallet.SessionOpen);
            Assert.True(wallet.TryResumeSession());
            var second = wallet.SignPersonalMessage(message);
            Assert.Equal(128, second.Length);
            Assert.True(PersonalMessage.VerifyMessage(
                KaspaAddress.Parse(wallet.Address!),
                message,
                SchnorrSignature.Parse(second)));
            wallet.Lock();

            var expired = new WalletManager(dir, settings, KdfParameters.TestOnly);
            expired.Unlock(Password);
            expired.SaveSessionUntil(DateTimeOffset.UtcNow.AddMinutes(-1));
            expired.Lock();
            Assert.False(expired.SessionOpen);
            Assert.False(expired.TryResumeSession());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TxLookup_ReadsConfirmedPayload()
    {
        var json = """
        {"id":1,"result":{"transaction":{"payload":"54555745313a30313233343536373839616263646566303132333435363738396162636465663031323334353637383961626364656630313233343536373839616263646566","inputs":[{"verboseData":{"scriptPublicKeyAddress":"kaspa:from"}}],"outputs":[{"verboseData":{"scriptPublicKeyAddress":"kaspa:to"}}],"verboseData":{"blockHash":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}}}
        """;
        var seen = WalletTxLookup.Parse(Hash, json);
        Assert.True(seen.Found);
        Assert.True(seen.Confirmed);
        Assert.Equal(1, seen.Confirmations);
        Assert.Equal("TUWE1:" + Hash, seen.Payload);
        Assert.Equal("kaspa:from", seen.From);
        Assert.Equal("kaspa:to", Assert.Single(seen.Outputs));

        var missing = WalletTxLookup.Parse(Hash, """{"id":2,"error":{"code":-1,"message":"transaction not found"}}""");
        Assert.False(missing.Found);
        Assert.False(missing.Confirmed);
    }
}
