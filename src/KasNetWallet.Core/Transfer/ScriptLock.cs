using NKaspa;
using NKaspa.Crypto;
using NKaspa.Policy;
using KasNetWallet.Core.Rpc;

namespace KasNetWallet.Core.Transfer;

/// <summary>Caller confirmation for a script-hash payment. Return true to sign the broadcast.</summary>
public delegate bool ScriptPaymentConfirm(ScriptPaymentSummary summary);

/// <summary>
/// Confirmation text for a script lock or a script spend.
/// A missing callback is a refusal. The desktop dialog uses the same default.
/// </summary>
public sealed class ScriptPaymentSummary
{
    internal ScriptPaymentSummary(WalletNetwork network, string payer, string scriptAddress, string recipient, ulong amountSompi,
        ulong feeSompi, ulong changeSompi, string transactionId, int payloadLength, string redeemScriptHash, string? warning)
    {
        Network = network;
        Payer = payer;
        ScriptAddress = scriptAddress;
        Recipient = recipient;
        AmountSompi = amountSompi;
        FeeSompi = feeSompi;
        ChangeSompi = changeSompi;
        TransactionId = transactionId;
        PayloadLength = payloadLength;
        RedeemScriptHash = redeemScriptHash;
        Text = $"Network: {network}\nPayer: {payer}\nScript address: {scriptAddress}\nRecipient: {recipient}\n" +
               $"Amount: {Kas.Format(amountSompi)} KAS\nFee: {Kas.Format(feeSompi)} KAS\nChange: {Kas.Format(changeSompi)} KAS\n" +
               $"Tx id: {transactionId}\nPayload bytes: {payloadLength}" +
               (string.IsNullOrEmpty(warning) ? "" : "\n\nWARNING: " + warning);
    }

    public WalletNetwork Network { get; }
    public string Payer { get; }
    public string ScriptAddress { get; }
    public string Recipient { get; }
    public ulong AmountSompi { get; }
    public ulong FeeSompi { get; }
    public ulong ChangeSompi { get; }
    public string TransactionId { get; }
    public int PayloadLength { get; }
    /// <summary>Hex of the redeem script's unkeyed BLAKE2b-256. Safe to write to the log.</summary>
    public string RedeemScriptHash { get; }
    public string Text { get; }
}

/// <summary>A signed script transaction waiting for one confirmation. It holds no private key.</summary>
public sealed class ScriptLockPlan
{
    internal ScriptLockPlan(Transaction transaction, ScriptPaymentSummary summary)
    {
        Transaction = transaction;
        Summary = summary;
    }

    public Transaction Transaction { get; }
    public ScriptPaymentSummary Summary { get; }
    public bool Broadcast { get; internal set; }
    internal bool Refused { get; private set; }

    internal void Refuse() => Refused = true;
}

/// <summary>
/// Pays a caller redeem script and later spends that output.
/// The redeem script is stored unchanged. The library does not interpret it.
/// </summary>
public static class ScriptLock
{
    public const ulong BountySompi = 12_000_000;

    public static KaspaScriptHashAddress AddressFor(WalletNetwork network, ReadOnlySpan<byte> redeemScript)
    {
        var script = Redeem(redeemScript);
        return new KaspaScriptHashAddress(script.GetScriptHash(), network.ToNKaspa());
    }

    public static ScriptLockPlan BuildPayment(HdAccount account, IReadOnlyList<Coin> coins, byte[] redeemScript, ulong amountSompi,
        byte[]? payload = null, FeeMode mode = FeeMode.MinimumRelay, double? nodeFeeRate = null, FeePolicy? feePolicy = null, MassPolicy? massPolicy = null)
    {
        var redeem = Redeem(redeemScript);
        var address = new KaspaScriptHashAddress(redeem.GetScriptHash(), account.Network.ToNKaspa());
        var built = payload is { Length: > 0 }
            ? TransferService.BuildWithPayload(account, coins, address.ToString(), amountSompi, payload, mode, nodeFeeRate, feePolicy, massPolicy, requireAnchorPrefix: false)
            : TransferService.Build(account, coins, address.ToString(), amountSompi, mode, nodeFeeRate, feePolicy, massPolicy);
        if (built.AmountSompi != amountSompi)
            throw new TransferException("Built transaction does not pay the requested amount.");
        if (payload is { Length: > 0 } && !built.Transaction.Payload.AsSpan().SequenceEqual(payload))
            throw new TransferException("Built transaction payload does not match the request.");
        return new ScriptLockPlan(built.Transaction, SummaryOf(built.Network, built.From, address.ToString(), address.ToString(), built.AmountSompi,
            built.FeeSompi, built.ChangeSompi, built.TransactionId, built.Transaction.Payload.Length, redeem.GetScriptHash().ToString(), Warning(built)));
    }

    /// <summary>
    /// Spends a script coin with the caller's signature pushes. The script engine runs before this method returns.
    /// A hash mismatch or a failed script throws and does not produce a plan.
    /// </summary>
    public static ScriptLockPlan BuildSpend(HdAccount account, Coin coin, byte[] redeemScript, Script signaturePushes, string to,
        ulong amountSompi, ulong lockTime, ulong sequence = 0, byte sigOpCount = 1, byte[]? payload = null, MassPolicy? massPolicy = null)
    {
        if (signaturePushes is null) throw new ArgumentNullException(nameof(signaturePushes));
        if (amountSompi < TransferService.MinPaymentSompi)
            throw new TransferException($"Amount below minimum {Kas.Format(TransferService.MinPaymentSompi)} KAS.");
        var redeem = Redeem(redeemScript);
        var net = account.Network.ToNKaspa();
        var dest = ParseOrdinary(to, net, account.Network);
        var own = KaspaAddress.Parse(account.Address, net);
        var mass = massPolicy ?? MassPolicy.DefaultFor(account.Network);
        try
        {
            var builder = mass.CreateBuilder(net)
                .AddScriptSpend(coin, redeem, signaturePushes, sequence, sigOpCount)
                .SetLockTime(lockTime)
                .Send(dest, Money.FromSompi(amountSompi))
                .SetChange(own);
            if (payload is { Length: > 0 }) builder.SetPayload(payload);
            builder.SendMinimumRelayFee();
            var tx = builder.BuildTransaction(true);
            return FinishSpend(account, coin, redeem, dest, own, tx, amountSompi, payload);
        }
        catch (ArgumentException ex) when (ex.ParamName == "redeemScript")
        {
            throw new TransferException("Redeem script hash does not match the locking script.");
        }
        catch (KaspaTransactionBuilderException ex) when (ex.Reason == KaspaTransactionBuilderReason.ScriptRejected)
        {
            throw new TransferException("Script verification failed before broadcast.");
        }
        catch (KaspaTransactionBuilderException ex)
        {
            throw new TransferException(ex.Message);
        }
    }

    /// <summary>
    /// Spends the whole script coin back to <paramref name="to"/>. The account key signs the redeem script.
    /// <paramref name="schnorrAux"/> empty keeps Schnorr auxiliary randomness random. Thirty-two bytes make the signature repeatable.
    /// </summary>
    public static ScriptLockPlan BuildSpendAll(HdAccount account, Coin coin, byte[] redeemScript, string to, ulong lockTime,
        byte[]? schnorrAux = null, ulong sequence = 0, byte sigOpCount = 1, byte[]? payload = null, MassPolicy? massPolicy = null)
    {
        if (schnorrAux is { Length: not 32 })
            throw new ArgumentException("BIP-340 auxiliary randomness must be empty or 32 bytes.", nameof(schnorrAux));
        var redeem = Redeem(redeemScript);
        var net = account.Network.ToNKaspa();
        var dest = ParseOrdinary(to, net, account.Network);
        var own = KaspaAddress.Parse(account.Address, net);
        var mass = massPolicy ?? MassPolicy.DefaultFor(account.Network);
        var rate = mass.Resolve(net).MinimumRelayFeeRate;
        var placeholder = Script.SignatureScript(new SchnorrSignature(new byte[64]), SigHashType.All);
        ulong fee = checked(rate * 4_000);
        Transaction? signed = null;
        for (var round = 0; round < 8; round++)
        {
            if (fee >= coin.Amount.Sompi || coin.Amount.Sompi - fee < TransferService.MinPaymentSompi)
                throw new TransferException($"Balance ({Kas.Format(coin.Amount.Sompi)} KAS) is too small to cover the fee and the minimum payment.");
            var amount = coin.Amount.Sompi - fee;
            Transaction draft;
            try { draft = SpendOnce(mass, net, coin, redeem, placeholder, dest, amount, fee, lockTime, sequence, sigOpCount, payload, sign: false); }
            catch (KaspaTransactionBuilderException ex) when (ex.Reason == KaspaTransactionBuilderReason.FeeBelowMinimum && ex.MinimumFee is ulong floor)
            {
                fee = floor;
                continue;
            }
            catch (ArgumentException ex) when (ex.ParamName == "redeemScript")
            {
                throw new TransferException("Redeem script hash does not match the locking script.");
            }
            draft.Inputs[0].SignatureScript = Script.PayToScriptHashSignature(redeem, placeholder);
            var need = RequiredFee(draft, coin, mass, net, rate);
            if (fee == need && draft.Outputs.Count == 1)
            {
                var hash = draft.GetSignatureHash(0, coin.Utxo, SigHashType.All);
                var aux = schnorrAux is null ? ReadOnlySpan<byte>.Empty : schnorrAux;
                var pushes = Script.SignatureScript(account.Key.SignSchnorr(hash.ToBytes(), aux), SigHashType.All);
                try { signed = SpendOnce(mass, net, coin, redeem, pushes, dest, amount, fee, lockTime, sequence, sigOpCount, payload, sign: true); }
                catch (KaspaTransactionBuilderException ex) when (ex.Reason == KaspaTransactionBuilderReason.ScriptRejected)
                {
                    throw new TransferException("Script verification failed before broadcast.");
                }
                if (signed.GetId() != draft.GetId())
                    throw new TransferException("Script spend changed the transaction id while signing.");
                break;
            }
            fee = need;
        }
        if (signed is null) throw new TransferException("Could not compute a stable script-spend fee.");
        return FinishSpend(account, coin, redeem, dest, own, signed, signed.Outputs[0].Value.Sompi, payload);
    }

    /// <summary>
    /// Broadcasts only when <paramref name="confirm"/> returns true. A null callback refuses.
    /// A refused plan cannot be broadcast later. A broadcast plan cannot be broadcast again.
    /// </summary>
    public static async Task<string> BroadcastAsync(IWalletNode node, ScriptLockPlan plan, ScriptPaymentConfirm? confirm, CancellationToken ct = default)
    {
        if (plan is null) throw new ArgumentNullException(nameof(plan));
        if (plan.Broadcast) throw new TransferException("This transfer was already broadcast.");
        if (plan.Refused) throw new TransferException("This transfer was refused and cannot be broadcast.");
        var accepted = false;
        try
        {
            accepted = confirm?.Invoke(plan.Summary) ?? false;
        }
        catch
        {
            plan.Refuse();
            throw;
        }
        if (!accepted)
        {
            plan.Refuse();
            WalletLog.Info($"Script payment refused {plan.Summary.TransactionId} redeem {plan.Summary.RedeemScriptHash} payload {plan.Summary.PayloadLength}");
            throw new TransferException("Broadcast requires explicit user confirmation.");
        }
        var status = await node.GetStatusAsync(ct).ConfigureAwait(false);
        if (!string.Equals(status.NetworkId, plan.Summary.Network.ExpectedNodeNetworkId(), StringComparison.OrdinalIgnoreCase))
            throw new TransferException($"Node network '{status.NetworkId}' does not match wallet network '{plan.Summary.Network.ExpectedNodeNetworkId()}'.");
        if (!status.IsSynced) throw new TransferException("Node is not synced.");
        string id;
        try { id = await node.SubmitAsync(plan.Transaction, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or System.Net.WebSockets.WebSocketException)
        {
            throw new TransferStatusUnknownException(plan.Summary.TransactionId);
        }
        plan.Broadcast = true;
        WalletLog.Info($"Broadcast script tx {id} redeem {plan.Summary.RedeemScriptHash} payload {plan.Summary.PayloadLength}");
        return id;
    }

    private static ScriptLockPlan FinishSpend(HdAccount account, Coin coin, Script redeem, KaspaAddress dest, KaspaAddress own, Transaction tx, ulong amountSompi, byte[]? payload)
    {
        if (payload is { Length: > 0 } && !tx.Payload.AsSpan().SequenceEqual(payload))
            throw new TransferException("Built transaction payload does not match the request.");
        ulong paid = 0, change = 0, outSum = 0;
        foreach (var output in tx.Outputs)
        {
            outSum += output.Value.Sompi;
            if (output.ScriptPublicKey.Equals(dest.ScriptPubKey) && paid == 0) paid = output.Value.Sompi;
            else if (output.ScriptPublicKey.Equals(own.ScriptPubKey)) change += output.Value.Sompi;
            else throw new TransferException("Unexpected output in built transaction.");
        }
        if (paid != amountSompi || outSum > coin.Amount.Sompi) throw new TransferException("Built transaction does not pay the requested amount.");
        if (!tx.Verify(new[] { coin.Utxo })) throw new TransferException("Script verification failed before broadcast.");
        var scriptAddress = new KaspaScriptHashAddress(redeem.GetScriptHash(), account.Network.ToNKaspa()).ToString();
        var fee = coin.Amount.Sompi - outSum;
        return new ScriptLockPlan(tx, SummaryOf(account.Network, account.Address, scriptAddress, dest.ToString(), paid, fee, change, tx.GetId().ToString(), tx.Payload.Length, redeem.GetScriptHash().ToString(), null));
    }

    private static Transaction SpendOnce(MassPolicy mass, Network net, Coin coin, Script redeem, Script pushes, KaspaAddress dest,
        ulong amount, ulong fee, ulong lockTime, ulong sequence, byte sigOpCount, byte[]? payload, bool sign)
    {
        var builder = mass.CreateBuilder(net)
            .AddScriptSpend(coin, redeem, pushes, sequence, sigOpCount)
            .SetLockTime(lockTime)
            .Send(dest, Money.FromSompi(amount))
            .SendFees(Money.FromSompi(fee));
        if (payload is { Length: > 0 }) builder.SetPayload(payload);
        return builder.BuildTransaction(sign);
    }

    private static ulong RequiredFee(Transaction tx, Coin coin, MassPolicy mass, Network net, ulong rate)
    {
        var built = mass.CreateBuilder(net);
        var measured = MassCalculator.Calculate(tx, new[] { coin.Utxo }, built.MassLimits);
        return checked(MassCalculator.RelayMass(measured) * rate);
    }

    private static ScriptPaymentSummary SummaryOf(WalletNetwork network, string payer, string scriptAddress, string recipient, ulong amount, ulong fee, ulong change, string txId, int payloadLength, string redeemHash, string? warning) =>
        new(network, payer, scriptAddress, recipient, amount, fee, change, txId, payloadLength, redeemHash, warning);

    private static string? Warning(TransferPlan plan) => plan.Warnings.Count == 0 ? null : string.Join(" ", plan.Warnings);

    private static Script Redeem(ReadOnlySpan<byte> redeemScript)
    {
        if (redeemScript.Length == 0) throw new ArgumentException("Redeem script is empty.", nameof(redeemScript));
        return new Script(redeemScript.ToArray());
    }

    private static KaspaAddress ParseOrdinary(string to, Network net, WalletNetwork walletNetwork)
    {
        if (!KaspaAddress.TryParse(to?.Trim(), net, out var dest) || dest is null)
            throw new TransferException($"Recipient is not a valid {walletNetwork} address.");
        if (dest is KaspaScriptHashAddress)
            throw new TransferException("Script spend pays an ordinary address.");
        return dest;
    }
}
