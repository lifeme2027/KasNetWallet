using System.Globalization;
using KasNetWallet.Core.Transfer;
using NKaspa;
using NKaspa.Crypto;

namespace KasNetWallet.Core.Kasware;

/// <summary>
/// Signs named inputs of an external transaction.
/// Pay-to-pubkey uses <see cref="Transaction.SignInput"/>. Pay-to-script-hash writes only the 65-byte signature push.
/// An empty auxiliary span draws fresh bytes inside NKaspa. Thirty-two bytes, including zeros, are used as given.
/// </summary>
internal static class KaswareSigner
{
    public static string Sign(HdAccount account, string requestJson, TxConfirm? confirm, ReadOnlySpan<byte> auxRand32)
    {
        if (auxRand32.Length != 0 && auxRand32.Length != 32)
            throw new ArgumentException("BIP-340 auxiliary randomness must be empty or 32 bytes.", nameof(auxRand32));
        var parsed = KaswareTx.Parse(requestJson);
        EnsureSignable(account, parsed);
        var summary = KaswareTx.Summary(account.Address, account.Network, parsed, broadcast: false);
        if (!KaswareGate.Accepted(confirm, summary, "sign"))
            KaswareGate.Refuse(summary, "sign");
        var aux = auxRand32.ToArray();
        foreach (var target in parsed.Targets)
            SignOne(account, parsed, target, aux);
        foreach (var target in parsed.Targets)
            VerifyOne(account, parsed, target);
        var json = KaswareTx.WriteBack(parsed);
        WalletLog.Info("Kasware sign inputs " + Indexes(parsed.Targets) + " tx " + parsed.Transaction.GetId() + " network " + account.Network);
        return json;
    }

    /// <summary>Rejects inputs this account cannot sign. It does not produce a signature.</summary>
    private static void EnsureSignable(HdAccount account, ExternalTx parsed)
    {
        var mine = account.Key.PubKey.ToBytes();
        foreach (var target in parsed.Targets)
        {
            var utxo = parsed.Spent[target.Index] ?? throw new TransferException("The input is missing its utxo.");
            var script = utxo.ScriptPublicKey;
            if (script.IsPayToPubKeyEcdsa)
                throw new TransferException("This account signs with Schnorr. The input public key is ECDSA.");
            if (script.IsPayToPubKey)
            {
                if (!script.ToScript().TryGetPayToPubKey(out var xOnly) || !xOnly.AsSpan().SequenceEqual(mine))
                    throw new TransferException("The input public key does not match this account.");
                continue;
            }
            if (!script.IsPayToScriptHash)
                throw new TransferException("The input script is not a Schnorr pay-to-pubkey or a pay-to-script-hash.");
        }
    }

    private static void SignOne(HdAccount account, ExternalTx parsed, SignTarget target, byte[] aux)
    {
        var utxo = parsed.Spent[target.Index] ?? throw new TransferException("The input is missing its utxo.");
        var script = utxo.ScriptPublicKey;
        if (script.IsPayToPubKey)
        {
            parsed.Transaction.SignInput(target.Index, account.Key, utxo, target.HashType, aux);
            return;
        }
        // SignInput rejects a script-hash template. The host apply step appends the redeem script later.
        var hash = parsed.Transaction.GetSignatureHash(target.Index, utxo, target.HashType);
        var signature = account.Key.SignSchnorr(hash.ToBytes(), aux);
        parsed.Transaction.Inputs[target.Index].SignatureScript = Script.SignatureScript(signature, target.HashType);
    }

    private static void VerifyOne(HdAccount account, ExternalTx parsed, SignTarget target)
    {
        var utxo = parsed.Spent[target.Index] ?? throw new TransferException("The input is missing its utxo.");
        var script = parsed.Transaction.Inputs[target.Index].SignatureScript;
        if (!script.TryParseSignature(out var raw, out var hashType) || hashType != target.HashType)
            throw new TransferException("The signature does not verify.");
        var hash = SigHash.CalcSchnorrSignatureHash(parsed.Transaction, target.Index, utxo, hashType);
        if (!account.Key.PubKey.Verify(new SchnorrSignature(raw), hash.ToBytes()))
            throw new TransferException("The signature does not verify.");
    }

    private static string Indexes(IReadOnlyList<SignTarget> targets) =>
        string.Join(",", targets.Select(target => target.Index.ToString(CultureInfo.InvariantCulture)));
}
