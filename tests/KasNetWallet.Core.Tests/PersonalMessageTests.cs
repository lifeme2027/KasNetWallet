using KasNetWallet.Core;
using KasNetWallet.Core.Keystore;
using NKaspa;
using NKaspa.Crypto;

namespace KasNetWallet.Core.Tests;

public class PersonalMessageTests
{
    const string Password = "correct horse battery";

    [Fact]
    public void UnlockedMainnetKeySignsTheMessageForItsAddress()
    {
        var dir = Directory.CreateTempSubdirectory("knw-sign").FullName;
        try
        {
            var wallet = new WalletManager(dir, new WalletSettings { Network = WalletNetwork.Mainnet }, KdfParameters.TestOnly);
            wallet.CreateOrImport(TestData.AbandonMnemonic, Password);
            wallet.Unlock(Password);
            const string message = "TuweIssue agent\nline-two";
            var signature = wallet.SignPersonalMessage(message);
            Assert.Equal(TestData.AbandonMainnet, wallet.Address);
            Assert.Matches("^[0-9a-f]{128}$", signature);
            Assert.True(PersonalMessage.VerifyMessage(
                KaspaAddress.Parse(wallet.Address!),
                message,
                SchnorrSignature.Parse(signature)));
            wallet.Lock();
            Assert.Throws<InvalidOperationException>(() => wallet.SignPersonalMessage(message));
            wallet.Unlock(Password);
            var steady = wallet.SignPersonalMessage(message, new PersonalSignOptions { NoAuxRand = true });
            var again = wallet.SignPersonalMessage(message, new PersonalSignOptions { NoAuxRand = true });
            Assert.Equal(steady, again);
            Assert.Matches("^[0-9a-f]{128}$", steady);
            Assert.True(PersonalMessage.VerifyMessage(
                KaspaAddress.Parse(wallet.Address!),
                message,
                SchnorrSignature.Parse(steady)));
            Assert.NotEqual(steady, wallet.SignPersonalMessage(message));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
