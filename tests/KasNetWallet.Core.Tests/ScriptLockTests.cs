using System.Security.Cryptography;
using System.Text;
using KasNetWallet.Core.Keystore;
using KasNetWallet.Core.Rpc;
using KasNetWallet.Core.Transfer;
using NKaspa;
using NKaspa.Crypto;
using NKaspa.RPC;

namespace KasNetWallet.Core.Tests;

public class ScriptLockTests
{
    const string Password = "correct horse battery";
    const ulong LockTime = 1000;

    [Fact]
    public void Script_address_uses_the_pay_to_script_hash()
    {
        using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
        var redeem = Bounty(account.Key);
        var mainnet = ScriptLock.AddressFor(WalletNetwork.Mainnet, redeem.ToBytes());
        var testnet = ScriptLock.AddressFor(WalletNetwork.Testnet10, redeem.ToBytes());
        Assert.StartsWith("kaspa:p", mainnet.ToString(), StringComparison.Ordinal);
        Assert.StartsWith("kaspatest:p", testnet.ToString(), StringComparison.Ordinal);
        Assert.Equal(mainnet.Payload, testnet.Payload);
        Assert.Equal(redeem.GetScriptHash(), mainnet.Hash);
        Assert.Equal(Script.PayToScriptHash(redeem).ToBytes(), mainnet.ScriptPubKey.Script);
    }

    [Fact]
    public void Twelve_hundredths_kas_pays_the_script_with_payload()
    {
        using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
        var coin = TestData.FakeCoin(account.Address, 100_000_000, 4);
        var redeem = Bounty(account.Key);
        var payload = Encoding.ASCII.GetBytes("task-42");
        var plain = ScriptLock.BuildPayment(account, new[] { coin }, redeem.ToBytes(), ScriptLock.BountySompi);
        var withPayload = ScriptLock.BuildPayment(account, new[] { coin }, redeem.ToBytes(), ScriptLock.BountySompi, payload);

        Assert.Equal(ScriptLock.BountySompi, plain.Summary.AmountSompi);
        Assert.Equal(ScriptLock.BountySompi, withPayload.Summary.AmountSompi);
        Assert.Equal(plain.Summary.ScriptAddress, withPayload.Summary.Recipient);
        Assert.StartsWith("kaspa:p", withPayload.Summary.ScriptAddress, StringComparison.Ordinal);
        Assert.Equal(account.Address, withPayload.Summary.Payer);
        Assert.Equal(payload.Length, withPayload.Summary.PayloadLength);
        Assert.Equal(0, plain.Summary.PayloadLength);
        Assert.NotEqual(plain.Summary.TransactionId, withPayload.Summary.TransactionId);
        Assert.Contains("Network: Mainnet", withPayload.Summary.Text, StringComparison.Ordinal);
        Assert.Contains("Amount: 0.12000000 KAS", withPayload.Summary.Text, StringComparison.Ordinal);
        Assert.Contains("Payload bytes: 7", withPayload.Summary.Text, StringComparison.Ordinal);
        Assert.Contains(withPayload.Summary.TransactionId, withPayload.Summary.Text, StringComparison.Ordinal);
        Assert.True(withPayload.Transaction.Verify(new[] { coin.Utxo }));
        Assert.Equal(payload, withPayload.Transaction.Payload);

        var rejected = Assert.Throws<TransferException>(() =>
            ScriptLock.BuildPayment(account, new[] { coin }, redeem.ToBytes(), 1_000_000));
        Assert.False(string.IsNullOrEmpty(rejected.Message));
    }

    [Fact]
    public void Spend_all_keeps_the_timelock_and_repeats_with_aux()
    {
        using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
        var redeem = Bounty(account.Key);
        var coin = ScriptCoin(redeem, ScriptLock.BountySompi);
        var aux = Aux(9);
        var spent = ScriptLock.BuildSpendAll(account, coin, redeem.ToBytes(), account.Address, LockTime, aux, massPolicy: PostToccata());
        var again = ScriptLock.BuildSpendAll(account, coin, redeem.ToBytes(), account.Address, LockTime, aux, massPolicy: PostToccata());

        Assert.Equal(LockTime, spent.Transaction.LockTime);
        Assert.Equal(account.Address, spent.Summary.Recipient);
        Assert.StartsWith("kaspa:p", spent.Summary.ScriptAddress, StringComparison.Ordinal);
        Assert.True(spent.Summary.AmountSompi < ScriptLock.BountySompi);
        Assert.True(spent.Summary.FeeSompi > 0);
        var signature = spent.Transaction.Inputs[0].SignatureScript.ToBytes();
        var redeemBytes = redeem.ToBytes();
        Assert.True(signature.AsSpan(signature.Length - redeemBytes.Length).SequenceEqual(redeemBytes));
        Assert.Equal(signature, again.Transaction.Inputs[0].SignatureScript.ToBytes());
        Assert.Equal(spent.Summary.TransactionId, again.Summary.TransactionId);
        Assert.True(spent.Transaction.Verify(new[] { coin.Utxo }));
    }

    [Fact]
    public void Bad_redeem_and_early_lock_fail_before_broadcast()
    {
        using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
        var redeem = Bounty(account.Key);
        var coin = ScriptCoin(redeem, 100_000_000);
        var broken = redeem.ToBytes();
        broken[4] ^= 0x01;
        var mismatch = Assert.Throws<TransferException>(() =>
            ScriptLock.BuildSpendAll(account, coin, broken, account.Address, LockTime, Aux(1), massPolicy: PostToccata()));
        Assert.Contains("does not match", mismatch.Message, StringComparison.Ordinal);

        var pushes = Script.SignatureScript(new SchnorrSignature(new byte[64]), SigHashType.All);
        var rejected = Assert.Throws<TransferException>(() =>
            ScriptLock.BuildSpend(account, coin, redeem.ToBytes(), pushes, account.Address, 5_000_000, LockTime, massPolicy: PostToccata()));
        Assert.Equal("Script verification failed before broadcast.", rejected.Message);

        var early = Assert.Throws<TransferException>(() =>
            ScriptLock.BuildSpendAll(account, coin, redeem.ToBytes(), account.Address, LockTime - 1, Aux(1), massPolicy: PostToccata()));
        Assert.Equal("Script verification failed before broadcast.", early.Message);
    }

    [Fact]
    public async Task Refusal_is_the_default_and_the_plan_cannot_be_broadcast_later()
    {
        using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
        var coin = TestData.FakeCoin(account.Address, 100_000_000, 5);
        var plan = ScriptLock.BuildPayment(account, new[] { coin }, Bounty(account.Key).ToBytes(), ScriptLock.BountySompi);
        var node = new TransferTests.FakeNode("mainnet");
        await Assert.ThrowsAsync<TransferException>(() => ScriptLock.BroadcastAsync(node, plan, null));
        Assert.Equal(0, node.Submitted);
        await Assert.ThrowsAsync<TransferException>(() => ScriptLock.BroadcastAsync(node, plan, _ => true));
        Assert.Equal(0, node.Submitted);
        Assert.False(plan.Broadcast);
    }

    [Fact]
    public async Task Accepted_plan_is_broadcast_once()
    {
        using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
        var coin = TestData.FakeCoin(account.Address, 100_000_000, 6);
        var plan = ScriptLock.BuildPayment(account, new[] { coin }, Bounty(account.Key).ToBytes(), ScriptLock.BountySompi);
        var node = new TransferTests.FakeNode("mainnet");
        var id = await ScriptLock.BroadcastAsync(node, plan, summary => summary.Text.Contains("kaspa:p", StringComparison.Ordinal));
        Assert.Equal(plan.Summary.TransactionId, id);
        Assert.Equal(1, node.Submitted);
        await Assert.ThrowsAsync<TransferException>(() => ScriptLock.BroadcastAsync(node, plan, _ => true));
        Assert.Equal(1, node.Submitted);
    }

    [Fact]
    public async Task Log_records_the_redeem_hash_and_not_the_secrets()
    {
        using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
        var coin = TestData.FakeCoin(account.Address, 100_000_000, 8);
        var plan = ScriptLock.BuildPayment(account, new[] { coin }, Bounty(account.Key).ToBytes(), ScriptLock.BountySompi);
        var key = account.Key.ToBytes();
        var lines = new List<string>();
        var previous = WalletLog.Sink;
        WalletLog.Sink = lines.Add;
        try
        {
            var node = new TransferTests.FakeNode("mainnet");
            await Assert.ThrowsAsync<TransferException>(() => ScriptLock.BroadcastAsync(node, plan, null));
            var text = string.Join("\n", lines);
            Assert.Contains(plan.Summary.RedeemScriptHash, text, StringComparison.Ordinal);
            Assert.DoesNotContain(TestData.AbandonMnemonic, text, StringComparison.Ordinal);
            Assert.DoesNotContain(Password, text, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToHexString(key), text, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            WalletLog.Sink = previous;
            CryptographicOperations.ZeroMemory(key);
        }
    }

    [Fact]
    public async Task Manager_uses_the_caller_network_and_the_environment_password()
    {
        var dir = Directory.CreateTempSubdirectory("knw-script").FullName;
        var previous = Environment.GetEnvironmentVariable(WalletManager.PasswordEnvironmentVariable);
        Environment.SetEnvironmentVariable(WalletManager.PasswordEnvironmentVariable, Password);
        try
        {
            Assert.Equal(WalletNetwork.Mainnet, new WalletSettings().Network);
            var settings = new WalletSettings { Network = WalletNetwork.Testnet10, WrpcUrl = "ws://127.0.0.1:18210" };
            var wallet = new WalletManager(dir, settings, KdfParameters.TestOnly);
            Assert.Equal("ws://127.0.0.1:18210", wallet.Settings.EffectiveWrpcUrl);
            wallet.CreateOrImport(TestData.AbandonMnemonic, Password);
            Environment.SetEnvironmentVariable(WalletManager.PasswordEnvironmentVariable, null);
            Assert.Throws<InvalidOperationException>(() => wallet.UnlockFromEnvironment());
            Assert.False(wallet.IsUnlocked);
            Environment.SetEnvironmentVariable(WalletManager.PasswordEnvironmentVariable, Password);
            wallet.UnlockFromEnvironment();
            var signature = wallet.SignPersonalMessage("tuwe");
            wallet.Lock();
            Assert.True(wallet.VerifyPersonalMessage("tuwe", signature));
            Assert.False(wallet.VerifyPersonalMessage("tuwe!", signature));

            using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Testnet10);
            var redeem = Bounty(account.Key);
            var node = new CoinNode(TestData.FakeCoin(account.Address, 100_000_000, 9)) { Net = "testnet-10" };
            wallet.UseNode(node);
            wallet.UnlockFromEnvironment();
            var plan = await wallet.PrepareScriptPaymentAsync(redeem.ToBytes(), ScriptLock.BountySompi, Encoding.ASCII.GetBytes("tn10"));
            Assert.Equal(WalletNetwork.Testnet10, plan.Summary.Network);
            Assert.StartsWith("kaspatest:p", plan.Summary.ScriptAddress, StringComparison.Ordinal);
            Assert.Contains("Network: Testnet10", plan.Summary.Text, StringComparison.Ordinal);
            Assert.Equal(4, plan.Summary.PayloadLength);
            var id = await wallet.BroadcastScriptAsync(plan, _ => true);
            Assert.Equal(plan.Summary.TransactionId, id);
            Assert.Equal(1, node.Submitted);
            IWalletNode subscribed = node;
            await Assert.ThrowsAsync<NotSupportedException>(() => subscribed.WatchUtxosAsync(new[] { account.Address }, _ => { }));
        }
        finally
        {
            Environment.SetEnvironmentVariable(WalletManager.PasswordEnvironmentVariable, previous);
            Directory.Delete(dir, true);
        }
    }

    private static MassPolicy PostToccata() => new() { ToccataActive = true };

    private static Script Bounty(Key key) => new ScriptBuilder()
        .AddInt64((long)LockTime)
        .AddOp(OpcodeType.OP_CHECKLOCKTIMEVERIFY)
        .AddData(key.PubKey.ToBytes())
        .AddOp(OpcodeType.OP_CHECKSIG)
        .ToScript();

    private static Coin ScriptCoin(Script redeem, ulong sompi)
    {
        var address = new KaspaScriptHashAddress(redeem.GetScriptHash(), Network.Mainnet);
        var id = new byte[32];
        id[31] = 9;
        return new Coin(new OutPoint(new uint256(id), 1), new UtxoEntry(sompi, address.ScriptPubKey, 20, false));
    }

    private static byte[] Aux(byte mark)
    {
        var aux = new byte[32];
        aux[0] = mark;
        return aux;
    }

    private sealed class CoinNode : IWalletNode
    {
        public CoinNode(Coin coin) => Coins = new[] { coin };
        public Coin[] Coins { get; }
        public string Net { get; init; } = "mainnet";
        public int Submitted;
        public Task<NodeStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(new NodeStatus("fake", Net, true, true, 500_000_000));
        public Task<Money> GetBalanceAsync(string address, CancellationToken ct = default) => Task.FromResult(Money.Zero);
        public Task<IReadOnlyList<Coin>> GetCoinsAsync(string address, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Coin>>(Coins);
        public Task<double?> GetNormalFeeRateAsync(CancellationToken ct = default) => Task.FromResult<double?>(100d);
        public Task<RpcFeeEstimate> GetFeeEstimateAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> SubmitAsync(Transaction tx, CancellationToken ct = default) { Submitted++; return Task.FromResult(tx.GetId().ToString()); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
