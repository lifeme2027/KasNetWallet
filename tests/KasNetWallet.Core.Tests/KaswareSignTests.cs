using System.Text.Json;
using System.Text.Json.Nodes;
using KasNetWallet.Core;
using KasNetWallet.Core.Kasware;
using KasNetWallet.Core.Keystore;
using KasNetWallet.Core.Rpc;
using KasNetWallet.Core.Transfer;
using NKaspa;
using NKaspa.Crypto;
using NKaspa.RPC;

namespace KasNetWallet.Core.Tests;

/// <summary>
/// Section 8 checks A and B, and the section 11 vectors, against NKaspa 0.1.14-alpha.
/// Check A: bond JSON is adapted here. <c>KaspaRpcJson.ReadTransaction</c> is not changed.
/// Check B: <c>Transaction.SignInput</c> rejects a script-hash input. The adapter writes a 65-byte signature push.
/// Check C stays in <c>PersonalMessageTests</c>. Thirty-two zero bytes below lock a transaction signature only.
/// They are not personal-message <c>noAuxRand</c>.
/// </summary>
public class KaswareSignTests
{
    private const string Password = "correct horse battery";
    private static readonly byte[] ZeroAux = new byte[32];

    [Fact]
    public async Task Locked_wallet_rejects_every_call_and_leaves_the_keystore()
    {
        var dir = Directory.CreateTempSubdirectory("knw-kasware").FullName;
        try
        {
            var wallet = new WalletManager(dir, new WalletSettings(), KdfParameters.TestOnly);
            wallet.CreateOrImport(TestData.AbandonMnemonic, Password);
            var before = File.ReadAllBytes(wallet.KeystorePath);
            Assert.False(wallet.IsUnlocked);
            Assert.Throws<InvalidOperationException>(() => wallet.RequestAccounts());
            Assert.Throws<InvalidOperationException>(() => wallet.GetPublicKeyHex());
            await Assert.ThrowsAsync<InvalidOperationException>(() => wallet.GetUtxoEntriesAsync());
            Assert.Throws<InvalidOperationException>(() => wallet.SignPersonalMessage("tuwe"));
            Assert.Throws<InvalidOperationException>(() => wallet.SignPersonalMessage("tuwe", new PersonalSignOptions { NoAuxRand = true }));
            Assert.Throws<InvalidOperationException>(() => wallet.SignPskt("{}", _ => true));
            await Assert.ThrowsAsync<InvalidOperationException>(() => wallet.SendKaspaAsync(TestData.OtherMainnet, 12_000_000, _ => true));
            await Assert.ThrowsAsync<InvalidOperationException>(() => wallet.PushTxAsync("{}", _ => true));
            Assert.Equal(before, File.ReadAllBytes(wallet.KeystorePath));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Accounts_and_public_key_match_the_unlocked_receive_key()
    {
        var (wallet, dir) = Open();
        try
        {
            using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
            Assert.Equal(new[] { TestData.AbandonMainnet }, wallet.RequestAccounts());
            var hex = wallet.GetPublicKeyHex();
            Assert.Equal(64, hex.Length);
            Assert.Equal(hex.ToLowerInvariant(), hex);
            Assert.Equal(account.Key.PubKey.ToString(), hex);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Utxo_entries_use_version_prefixed_hex_and_decimal_strings()
    {
        var (wallet, dir) = Open();
        try
        {
            var coin = TestData.FakeCoin(wallet.Address!, 100_000_000, 7);
            wallet.UseNode(new RecordingNode(coin));
            var entries = await wallet.GetUtxoEntriesAsync();
            var entry = Assert.Single(entries);
            Assert.Equal(coin.Outpoint.TransactionId.ToString(), entry.Outpoint.TransactionId);
            Assert.Equal(coin.Outpoint.Index, entry.Outpoint.Index);
            Assert.Equal("100000000", entry.UtxoEntry.Amount);
            Assert.StartsWith("0000", entry.UtxoEntry.ScriptPublicKey, StringComparison.Ordinal);
            Assert.Equal("1000", entry.UtxoEntry.BlockDaaScore);
            Assert.False(entry.UtxoEntry.IsCoinbase);
            var json = JsonSerializer.Serialize(entries);
            Assert.Contains("\"amount\":\"100000000\"", json, StringComparison.Ordinal);
            Assert.Contains("\"scriptPublicKey\":\"0000", json, StringComparison.Ordinal);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Bond_json_signs_the_pubkey_input_and_keeps_the_caller_shape()
    {
        var (wallet, dir) = Open();
        try
        {
            using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
            var inner = TransactionJson(Input(TxId(1), P2pk(account), previous: false, top: true), P2sh(1));
            var signed = wallet.SignPskt(Page(inner), _ => true, ZeroAux);
            var before = JsonNode.Parse(inner)!;
            var after = JsonNode.Parse(signed)!;
            var parsed = KaswareTx.Parse(signed);
            Assert.True(parsed.Transaction.VerifyInput(0, account.Key.PubKey, parsed.Spent[0]!));
            var id = after["id"]!.GetValue<string>();
            Assert.Equal(parsed.Transaction.GetId().ToString(), id);
            Assert.Equal(64, id.Length);
            Assert.NotEqual(new string('0', 64), id);
            Assert.Matches("^[0-9a-f]{64}$", id);
            Assert.Equal(before["outputs"]!.ToJsonString(), after["outputs"]!.ToJsonString());
            Assert.Equal(before["inputs"]![0]!["utxo"]!.ToJsonString(), after["inputs"]![0]!["utxo"]!.ToJsonString());
            Assert.Equal("12000000", after["outputs"]![0]!["value"]!.GetValue<string>());
            Assert.Equal("0", after["inputs"]![0]!["sequence"]!.GetValue<string>());
            Assert.Equal("", after["payload"]!.GetValue<string>());
            Assert.Equal(0, after["version"]!.GetValue<int>());
            Assert.NotEqual("", after["inputs"]![0]!["signatureScript"]!.GetValue<string>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Bare_transaction_json_signs_every_input()
    {
        var (wallet, dir) = Open();
        try
        {
            using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
            var inner = TransactionJson(Input(TxId(2), P2pk(account), previous: true, top: false), P2sh(2));
            var signed = wallet.SignPskt(inner, _ => true, ZeroAux);
            var parsed = KaswareTx.Parse(signed);
            Assert.True(parsed.Transaction.VerifyInput(0, account.Key.PubKey, parsed.Spent[0]!));
            Assert.NotEqual(new string('0', 64), JsonNode.Parse(signed)!["id"]!.GetValue<string>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Object_script_public_key_is_read_and_written_back_as_an_object()
    {
        var (wallet, dir) = Open();
        try
        {
            using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
            var script = account.Key.PubKey.GetScriptPubKey().ToHex();
            var input = "{\"transactionId\":\"" + TxId(3) + "\",\"index\":0,\"sequence\":\"0\",\"sigOpCount\":1,\"signatureScript\":\"\","
                + "\"utxo\":{\"amount\":\"100000000\",\"scriptPublicKey\":{\"version\":0,\"script\":\"" + script + "\"},\"blockDaaScore\":\"1000\",\"isCoinbase\":false}}";
            var output = "{\"value\":\"12000000\",\"scriptPublicKey\":{\"version\":0,\"script\":\"" + script + "\"}}";
            var inner = "{\"version\":0,\"id\":\"" + new string('0', 64) + "\",\"inputs\":[" + input + "],\"outputs\":[" + output + "],\"payload\":\"\"}";
            var signed = wallet.SignPskt(Page(inner), _ => true, ZeroAux);
            var after = JsonNode.Parse(signed)!;
            Assert.IsType<JsonObject>(after["inputs"]![0]!["utxo"]!["scriptPublicKey"]);
            Assert.IsType<JsonObject>(after["outputs"]![0]!["scriptPublicKey"]);
            Assert.True(KaswareTx.Parse(signed).Transaction.VerifyInput(0, account.Key.PubKey, KaswareTx.Parse(signed).Spent[0]!));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Only_the_named_input_is_signed()
    {
        var (wallet, dir) = Open();
        try
        {
            using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
            var p2pk = P2pk(account);
            var inputs = Input(TxId(4), p2pk, previous: false, top: true) + "," + Input(TxId(5), p2pk, previous: false, top: true);
            var inner = TransactionJson(inputs, P2sh(4));
            var signed = wallet.SignPskt(Page(inner, "[{\"index\":0,\"sighashType\":1}]"), _ => true, ZeroAux);
            var after = JsonNode.Parse(signed)!;
            Assert.NotEqual("", after["inputs"]![0]!["signatureScript"]!.GetValue<string>());
            Assert.Equal("", after["inputs"]![1]!["signatureScript"]!.GetValue<string>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    public void Illegal_sighash_throws_and_returns_no_document(int sighash)
    {
        var (wallet, dir) = Open();
        try
        {
            using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
            var request = Page(TransactionJson(Input(TxId(6), P2pk(account), previous: false, top: true), P2sh(6)),
                "[{\"index\":0,\"sighashType\":" + sighash + "}]");
            var ex = Assert.Throws<TransferException>(() => wallet.SignPskt(request, _ => true));
            if (sighash == 3)
                Assert.Contains("0x04", ex.Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Mismatched_outpoint_fields_are_rejected()
    {
        var (wallet, dir) = Open();
        try
        {
            using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
            var input = "{\"previousOutpoint\":{\"transactionId\":\"" + TxId(7) + "\",\"index\":0},\"transactionId\":\"" + TxId(8)
                + "\",\"index\":0,\"sequence\":\"0\",\"sigOpCount\":1,\"signatureScript\":\"\",\"utxo\":{\"amount\":\"100000000\",\"scriptPublicKey\":\""
                + P2pk(account) + "\",\"blockDaaScore\":\"1000\",\"isCoinbase\":false}}";
            var request = Page(TransactionJson(input, P2sh(7)));
            var ex = Assert.Throws<TransferException>(() => wallet.SignPskt(request, _ => true));
            Assert.Contains("do not match", ex.Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Script_hash_input_keeps_SignInput_refusal_and_writes_a_65_byte_signature()
    {
        var (wallet, dir) = Open();
        try
        {
            using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
            var locking = P2sh(9);
            var inner = TransactionJson(Input(TxId(9), locking, previous: false, top: true), P2pk(account));
            var request = Page(inner);
            var parsed = KaswareTx.Parse(request);
            var refused = Assert.Throws<InvalidOperationException>(() => parsed.Transaction.SignInput(0, account.Key, parsed.Spent[0]!, SigHashType.All));
            Assert.Contains("pay-to-pubkey", refused.Message, StringComparison.Ordinal);

            KaswareConfirmSummary? shown = null;
            var signed = wallet.SignPskt(request, summary => { shown = summary; return true; }, ZeroAux);
            var after = JsonNode.Parse(signed)!;
            var hex = after["inputs"]![0]!["signatureScript"]!.GetValue<string>();
            var raw = Convert.FromHexString(hex);
            Assert.Equal(66, raw.Length);
            Assert.Equal(0x41, raw[0]);
            Assert.Null(after["inputs"]![0]!["redeemScript"]);
            Assert.Null(after["inputs"]![0]!["redeemScriptHex"]);
            var again = KaswareTx.Parse(signed);
            Assert.True(again.Transaction.Inputs[0].SignatureScript.TryParseSignature(out var signature, out var hashType));
            Assert.Equal(SigHashType.All, hashType);
            var hash = SigHash.CalcSchnorrSignatureHash(again.Transaction, 0, again.Spent[0]!, hashType);
            Assert.True(account.Key.PubKey.Verify(new SchnorrSignature(signature), hash.ToBytes()));
            Assert.NotNull(shown);
            Assert.Contains(KaswareConfirmSummary.ScriptHashNotice, shown!.Text, StringComparison.Ordinal);
            Assert.Contains("动作：签名", shown.Text, StringComparison.Ordinal);

            var second = wallet.SignPskt(request, _ => true, ZeroAux);
            Assert.Equal(hex, JsonNode.Parse(second)!["inputs"]![0]!["signatureScript"]!.GetValue<string>());
            Assert.Equal(after["id"]!.GetValue<string>(), JsonNode.Parse(second)!["id"]!.GetValue<string>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Ecdsa_and_other_pubkey_inputs_are_refused_before_a_signature()
    {
        var (wallet, dir) = Open();
        try
        {
            using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
            var compressed = new byte[33];
            compressed[0] = 2;
            var ecdsa = "0000" + ScriptPubKey.PayToPubKeyEcdsa(compressed).ToHex();
            var asked = false;
            var ecdsaError = Assert.Throws<TransferException>(() => wallet.SignPskt(Page(TransactionJson(Input(TxId(10), ecdsa, previous: false, top: true), P2sh(10))), _ => { asked = true; return true; }));
            Assert.Contains("Schnorr", ecdsaError.Message, StringComparison.Ordinal);
            Assert.False(asked);

            var other = new byte[32];
            other[0] = 9;
            var foreign = "0000" + ScriptPubKey.PayToPubKey(other).ToHex();
            var mismatch = Assert.Throws<TransferException>(() => wallet.SignPskt(Page(TransactionJson(Input(TxId(11), foreign, previous: false, top: true), P2sh(11))), _ => true));
            Assert.Contains("does not match", mismatch.Message, StringComparison.Ordinal);
            _ = account;
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Null_or_false_confirm_returns_no_signature_and_submits_nothing()
    {
        var (wallet, dir) = Open();
        try
        {
            using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
            var request = Page(TransactionJson(Input(TxId(12), P2pk(account), previous: false, top: true), P2sh(12)));
            Assert.Throws<TransferException>(() => wallet.SignPskt(request, null));
            Assert.Throws<TransferException>(() => wallet.SignPskt(request, _ => false));
            var signed = wallet.SignPskt(request, _ => true, ZeroAux);
            var node = new RecordingNode(TestData.FakeCoin(wallet.Address!, 100_000_000, 12));
            wallet.UseNode(node);
            await Assert.ThrowsAsync<TransferException>(() => wallet.PushTxAsync(signed, null));
            await Assert.ThrowsAsync<TransferException>(() => wallet.PushTxAsync(signed, _ => false));
            Assert.Equal(0, node.Submitted);
            Assert.Throws<InvalidOperationException>(() => wallet.SignPskt(request, _ => throw new InvalidOperationException("stop")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => wallet.PushTxAsync(signed, _ => throw new InvalidOperationException("stop")));
            Assert.Equal(0, node.Submitted);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Push_submits_the_signed_transaction_id()
    {
        var (wallet, dir) = Open();
        try
        {
            using var account = HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Mainnet);
            var signed = wallet.SignPskt(Page(TransactionJson(Input(TxId(13), P2pk(account), previous: false, top: true), P2sh(13))), _ => true, ZeroAux);
            var expected = JsonNode.Parse(signed)!["id"]!.GetValue<string>();
            var node = new RecordingNode(TestData.FakeCoin(wallet.Address!, 100_000_000, 13));
            wallet.UseNode(node);
            var id = await wallet.PushTxAsync(signed, summary =>
            {
                Assert.Contains("动作：广播", summary.Text, StringComparison.Ordinal);
                return true;
            });
            Assert.Equal(expected, id);
            Assert.Matches("^[0-9a-f]{64}$", id);
            Assert.Equal(1, node.Submitted);
            Assert.Equal(expected, node.Last!.GetId().ToString());
            var wrapped = await wallet.PushTxAsync("{\"signedTxJson\":" + JsonSerializer.Serialize(signed) + "}", _ => true);
            Assert.Equal(expected, wrapped);
            Assert.Equal(2, node.Submitted);

            node.Net = "testnet-10";
            await Assert.ThrowsAsync<TransferException>(() => wallet.PushTxAsync(signed, _ => true));
            Assert.Equal(2, node.Submitted);
            node.Net = "mainnet";
            node.Synced = false;
            await Assert.ThrowsAsync<TransferException>(() => wallet.PushTxAsync(signed, _ => true));
            Assert.Equal(2, node.Submitted);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task SendKaspa_submits_only_after_confirm()
    {
        var (wallet, dir) = Open();
        try
        {
            var node = new RecordingNode(TestData.FakeCoin(wallet.Address!, 100_000_000, 14)) { Daa = 500_000_000 };
            wallet.UseNode(node);
            await Assert.ThrowsAsync<TransferException>(() => wallet.SendKaspaAsync(TestData.OtherMainnet, 12_000_000, null));
            await Assert.ThrowsAsync<TransferException>(() => wallet.SendKaspaAsync("not-an-address", 12_000_000, _ => true));
            Assert.Equal(0, node.Submitted);
            var id = await wallet.SendKaspaAsync(TestData.OtherMainnet, 12_000_000, summary =>
            {
                Assert.Contains("动作：广播", summary.Text, StringComparison.Ordinal);
                Assert.Contains(TestData.AbandonMainnet, summary.Text, StringComparison.Ordinal);
                return true;
            });
            Assert.Equal(1, node.Submitted);
            Assert.Matches("^[0-9a-f]{64}$", id);
            Assert.Equal(id, node.Last!.GetId().ToString());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Pskt_prefix_is_rejected()
    {
        var (wallet, dir) = Open();
        try
        {
            var ex = Assert.Throws<TransferException>(() => wallet.SignPskt("PSKT\nnot a transaction", _ => true));
            Assert.Contains("transaction JSON", ex.Message, StringComparison.Ordinal);
            var wrapped = "{\"txJsonString\":\"PSKTAAAA\",\"options\":{\"signInputs\":[{\"index\":0}]}}";
            var inner = Assert.Throws<TransferException>(() => wallet.SignPskt(wrapped, _ => true));
            Assert.Contains("transaction JSON", inner.Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static (WalletManager Wallet, string Dir) Open()
    {
        var dir = Directory.CreateTempSubdirectory("knw-kasware").FullName;
        var wallet = new WalletManager(dir, new WalletSettings { Network = WalletNetwork.Mainnet }, KdfParameters.TestOnly);
        wallet.CreateOrImport(TestData.AbandonMnemonic, Password);
        wallet.Unlock(Password);
        return (wallet, dir);
    }

    private static string P2pk(HdAccount account) => "0000" + account.Key.PubKey.GetScriptPubKey().ToHex();

    private static string P2sh(byte mark)
    {
        var hash = new byte[32];
        hash[0] = mark;
        return "0000" + ScriptPubKey.PayToScriptHash(new uint256(hash)).ToHex();
    }

    private static string TxId(byte mark)
    {
        var bytes = new byte[32];
        bytes[0] = mark;
        bytes[31] = 0x11;
        return new uint256(bytes).ToString();
    }

    private static string Input(string txid, string script, bool previous, bool top)
    {
        var text = new System.Text.StringBuilder();
        text.Append('{');
        if (previous)
            text.Append("\"previousOutpoint\":{\"transactionId\":\"").Append(txid).Append("\",\"index\":0},");
        if (top)
            text.Append("\"transactionId\":\"").Append(txid).Append("\",\"index\":0,");
        text.Append("\"sequence\":\"0\",\"sigOpCount\":1,\"signatureScript\":\"\",\"utxo\":{\"address\":\"")
            .Append(TestData.AbandonMainnet)
            .Append("\",\"amount\":\"100000000\",\"scriptPublicKey\":\"")
            .Append(script)
            .Append("\",\"blockDaaScore\":\"1000\",\"isCoinbase\":false}}");
        return text.ToString();
    }

    private static string TransactionJson(string inputs, string outputScript) =>
        "{\"version\":0,\"id\":\"" + new string('0', 64) + "\",\"inputs\":[" + inputs + "],\"outputs\":[{\"value\":\"12000000\",\"scriptPublicKey\":\""
        + outputScript + "\"}],\"subnetworkId\":\"" + new string('0', 40) + "\",\"lockTime\":\"0\",\"gas\":\"0\",\"mass\":\"0\",\"payload\":\"\"}";

    private static string Page(string transactionJson, string signInputs = "[{\"index\":0,\"sighashType\":1}]") =>
        "{\"txJsonString\":" + JsonSerializer.Serialize(transactionJson) + ",\"options\":{\"signInputs\":" + signInputs + "}}";

    private sealed class RecordingNode : IWalletNode
    {
        public RecordingNode(params Coin[] coins) => Coins = coins;
        public Coin[] Coins { get; }
        public string Net { get; set; } = "mainnet";
        public bool Synced { get; set; } = true;
        public ulong Daa { get; set; } = 500_000_000;
        public int Submitted;
        public Transaction? Last;
        public Task<NodeStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(new NodeStatus("fake", Net, Synced, true, Daa));
        public Task<Money> GetBalanceAsync(string address, CancellationToken ct = default) => Task.FromResult(Money.Zero);
        public Task<IReadOnlyList<Coin>> GetCoinsAsync(string address, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Coin>>(Coins);
        public Task<double?> GetNormalFeeRateAsync(CancellationToken ct = default) => Task.FromResult<double?>(1d);
        public Task<RpcFeeEstimate> GetFeeEstimateAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> SubmitAsync(Transaction tx, CancellationToken ct = default)
        {
            Submitted++;
            Last = tx;
            return Task.FromResult(tx.GetId().ToString());
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
