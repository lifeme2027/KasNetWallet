using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using KasNetWallet.Core.Transfer;
using NKaspa;
using NKaspa.DataEncoders;

namespace KasNetWallet.Core.Kasware;

/// <summary>One named input. <see cref="ScriptHash"/> is true when that input's locking script is pay-to-script-hash.</summary>
internal readonly record struct SignTarget(int Index, SigHashType HashType, bool ScriptHash);

/// <summary>A page transaction kept as the caller's JSON object, plus the NKaspa value used to sign it.</summary>
internal sealed class ExternalTx
{
    public required JsonObject Document { get; init; }
    public required Transaction Transaction { get; init; }
    public required UtxoEntry?[] Spent { get; init; }
    public required IReadOnlyList<SignTarget> Targets { get; init; }
    public required IReadOnlyList<KaswareOutputLine> Outputs { get; init; }

    public bool SignsScriptHash => Targets.Any(target => target.ScriptHash);
}

/// <summary>
/// Reads page transaction JSON and writes back only <c>signatureScript</c> and <c>id</c>.
/// The page uses <c>transactionId</c> plus <c>index</c>, or <c>previousOutpoint</c>. NKaspa's reader requires the second shape.
/// </summary>
internal static class KaswareTx
{
    public static ExternalTx Parse(string json) => Read(json, forSign: true);

    public static ExternalTx ParseForSubmit(string json) => Read(json, forSign: false);

    /// <summary>Big-endian u16 version, then the script bytes, as one lowercase hex string.</summary>
    public static string VersionPrefixedHex(ScriptPubKey script)
    {
        return script.Version.ToString("x4", CultureInfo.InvariantCulture) + script.ToHex();
    }

    public static KaswareConfirmSummary Summary(string address, WalletNetwork network, ExternalTx tx, bool broadcast, string? extra = null)
    {
        var indexes = tx.Targets.Select(target => target.Index).ToArray();
        return new KaswareConfirmSummary(address, network, indexes, tx.Outputs, broadcast, tx.SignsScriptHash, extra);
    }

    /// <summary>Copies signature hex onto the named inputs and replaces the top-level id. Every other property stays.</summary>
    public static string WriteBack(ExternalTx parsed)
    {
        var id = parsed.Transaction.GetId().ToString();
        if (id.Length != 64 || id.All(c => c == '0'))
            throw new TransferException("The transaction id is missing.");
        if (parsed.Document["inputs"] is not JsonArray inputs)
            throw new TransferException("The transaction JSON could not be read.");
        foreach (var target in parsed.Targets)
        {
            if (inputs[target.Index] is not JsonObject input)
                throw new TransferException("The transaction JSON could not be read.");
            input["signatureScript"] = JsonValue.Create(parsed.Transaction.Inputs[target.Index].SignatureScript.ToHex());
        }
        parsed.Document["id"] = JsonValue.Create(id);
        return parsed.Document.ToJsonString();
    }

    private static ExternalTx Read(string json, bool forSign)
    {
        if (json is null) throw new ArgumentNullException(nameof(json));
        if (json.TrimStart().StartsWith("PSKT", StringComparison.Ordinal))
            throw new TransferException("This method signs transaction JSON. A string that starts with PSKT is not accepted.");
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(json); }
        catch (JsonException) { throw new TransferException("The transaction JSON could not be read."); }
        if (parsed is not JsonObject root)
            throw new TransferException("The transaction JSON could not be read.");
        JsonObject document;
        try { document = Unwrap(root); }
        catch (JsonException) { throw new TransferException("The transaction JSON could not be read."); }
        try { return Build(root, document, forSign); }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            throw new TransferException("The transaction JSON could not be read.");
        }
    }

    private static JsonObject Unwrap(JsonObject root)
    {
        if (root["txJsonString"] is JsonNode nested)
            return AsTransaction(nested);
        if (root["signedTxJson"] is JsonNode signed)
            return AsTransaction(signed);
        if (root["transaction"] is JsonNode transaction)
            return AsTransaction(transaction);
        if (root["tx"] is JsonNode tx)
            return AsTransaction(tx);
        if (root["inputs"] is JsonArray)
            return root;
        throw new TransferException("The transaction JSON could not be read.");
    }

    private static JsonObject AsTransaction(JsonNode node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            if (text.TrimStart().StartsWith("PSKT", StringComparison.Ordinal))
                throw new TransferException("This method signs transaction JSON. A string that starts with PSKT is not accepted.");
            var inner = JsonNode.Parse(text) ?? throw new TransferException("The transaction JSON could not be read.");
            return AsTransaction(inner);
        }
        if (node is JsonObject obj && obj["inputs"] is JsonArray)
            return obj;
        throw new TransferException("The transaction JSON could not be read.");
    }

    private static ExternalTx Build(JsonObject root, JsonObject document, bool forSign)
    {
        var versionValue = ReadU64(document, "version");
        if (versionValue > ushort.MaxValue)
            throw new TransferException("The transaction JSON could not be read.");
        var version = (ushort)versionValue;
        if (document["inputs"] is not JsonArray inputNodes)
            throw new TransferException("The transaction JSON could not be read.");
        var inputs = new List<TxIn>(inputNodes.Count);
        var spent = new UtxoEntry?[inputNodes.Count];
        for (var i = 0; i < inputNodes.Count; i++)
        {
            if (inputNodes[i] is not JsonObject input)
                throw new TransferException("The transaction JSON could not be read.");
            var signature = Script.Parse(OptionalString(input, "signatureScript"));
            var sequence = Missing(input["sequence"]) ? 0UL : ReadU64(input, "sequence");
            var sigOp = Missing(input["sigOpCount"]) ? (byte)0 : ReadByte(input, "sigOpCount");
            var txIn = new TxIn(ReadOutPoint(input), signature, sequence, sigOp);
            if (version >= 1 && !Missing(input["computeBudget"]))
            {
                var budget = ReadU64(input, "computeBudget");
                if (budget > ushort.MaxValue)
                    throw new TransferException("computeBudget does not fit in an unsigned 16-bit integer.");
                txIn.ComputeBudget = (ushort)budget;
            }
            inputs.Add(txIn);
            spent[i] = ReadUtxo(input);
        }

        if (document["outputs"] is not JsonArray outputNodes)
            throw new TransferException("The transaction JSON could not be read.");
        var outputs = new List<TxOut>(outputNodes.Count);
        var lines = new List<KaswareOutputLine>(outputNodes.Count);
        foreach (var item in outputNodes)
        {
            if (item is not JsonObject output)
                throw new TransferException("The transaction JSON could not be read.");
            var txOut = ReadOutput(output);
            outputs.Add(txOut);
            lines.Add(new KaswareOutputLine(txOut.Value.Sompi, ScriptPrefix(output["scriptPublicKey"])));
        }

        var lockTime = Missing(document["lockTime"]) ? 0UL : ReadU64(document, "lockTime");
        var gas = Missing(document["gas"]) ? 0UL : ReadU64(document, "gas");
        var payload = Missing(document["payload"]) ? Array.Empty<byte>() : DecodeHex(OptionalString(document, "payload"));
        var subnetwork = Missing(document["subnetworkId"])
            ? SubnetworkId.Native
            : new SubnetworkId(DecodeHex(OptionalString(document, "subnetworkId")));
        var transaction = new Transaction(version, inputs, outputs, lockTime, subnetwork, gas, payload);
        ApplyMass(document, transaction);
        var targets = ReadTargets(root, document, spent, forSign);
        return new ExternalTx
        {
            Document = document,
            Transaction = transaction,
            Spent = spent,
            Targets = targets,
            Outputs = lines,
        };
    }

    private static void ApplyMass(JsonObject document, Transaction transaction)
    {
        ulong? mass = Missing(document["mass"]) ? null : ReadU64(document, "mass");
        ulong? storage = Missing(document["storageMass"]) ? null : ReadU64(document, "storageMass");
        if (mass is ulong left && storage is ulong right && left != right)
            throw new TransferException("mass and storageMass do not match.");
        if (storage is ulong stored)
            transaction.StorageMass = stored;
        else if (mass is ulong committed)
            transaction.StorageMass = committed;
    }

    private static List<SignTarget> ReadTargets(JsonObject root, JsonObject document, UtxoEntry?[] spent, bool forSign)
    {
        JsonArray? named = null;
        if (root["options"] is JsonObject options && options["signInputs"] is JsonArray fromOptions)
            named = fromOptions;
        else if (!ReferenceEquals(root, document) && root["signInputs"] is JsonArray fromRoot)
            named = fromRoot;

        if (!forSign || named is null)
        {
            var all = new List<SignTarget>(spent.Length);
            for (var i = 0; i < spent.Length; i++)
                all.Add(new SignTarget(i, SigHashType.All, spent[i]?.ScriptPublicKey.IsPayToScriptHash == true));
            return all;
        }

        var targets = new List<SignTarget>(named.Count);
        var seen = new HashSet<int>();
        foreach (var item in named)
        {
            if (item is not JsonObject entry)
                throw new TransferException("The transaction JSON could not be read.");
            var indexValue = ReadU64(entry, "index");
            if (indexValue > int.MaxValue || indexValue >= (ulong)spent.Length)
                throw new TransferException("The sign input index is outside the transaction.");
            var index = (int)indexValue;
            if (!seen.Add(index))
                throw new TransferException("The same input is named more than once.");
            if (spent[index] is null)
                throw new TransferException("The input is missing its utxo.");
            var hashType = Missing(entry["sighashType"]) ? SigHashType.All : ReadSighash(entry["sighashType"]);
            targets.Add(new SignTarget(index, hashType, spent[index]!.ScriptPublicKey.IsPayToScriptHash));
        }
        return targets;
    }

    private static SigHashType ReadSighash(JsonNode? node)
    {
        var value = ReadU64Node(node, "sighashType");
        if (value > byte.MaxValue)
            throw new TransferException("Sighash type is not one of the six Kaspa values.");
        if (value == 0x03)
            throw new TransferException("Sighash type 0x03 is not a Kaspa sighash. Kaspa SINGLE is 0x04.");
        var hashType = (SigHashType)(byte)value;
        if (!hashType.IsDefined())
            throw new TransferException("Sighash type is not one of the six Kaspa values.");
        return hashType;
    }

    private static OutPoint ReadOutPoint(JsonObject input)
    {
        uint256? previousId = null;
        var previousIndex = 0u;
        var hasPrevious = input["previousOutpoint"] is JsonObject;
        if (input["previousOutpoint"] is JsonObject previous)
        {
            previousId = uint256.Parse(RequiredString(previous, "transactionId"));
            previousIndex = ReadU32(previous, "index");
        }
        uint256? topId = null;
        var topIndex = 0u;
        var hasTop = !Missing(input["transactionId"]);
        if (hasTop)
        {
            topId = uint256.Parse(RequiredString(input, "transactionId"));
            topIndex = ReadU32(input, "index");
        }
        if (!hasPrevious && !hasTop)
            throw new TransferException("The input is missing an outpoint.");
        if (hasPrevious && hasTop && (previousId!.ToString() != topId!.ToString() || previousIndex != topIndex))
            throw new TransferException("The input outpoint fields do not match.");
        return new OutPoint(hasPrevious ? previousId! : topId!, hasPrevious ? previousIndex : topIndex);
    }

    private static UtxoEntry? ReadUtxo(JsonObject input)
    {
        if (input["utxo"] is not JsonObject utxo)
            return null;
        if (utxo["utxoEntry"] is JsonObject nested)
            utxo = nested;
        if (Missing(utxo["amount"]) && Missing(utxo["value"]))
            throw new TransferException("The input utxo is missing an amount.");
        var amount = Missing(utxo["amount"]) ? ReadU64(utxo, "value") : ReadU64(utxo, "amount");
        if (Missing(utxo["scriptPublicKey"]))
            throw new TransferException("The input utxo is missing a script public key.");
        var script = ReadScript(utxo["scriptPublicKey"]);
        var daa = Missing(utxo["blockDaaScore"]) ? 0UL : ReadU64(utxo, "blockDaaScore");
        var coinbase = !Missing(utxo["isCoinbase"]) && ReadBool(utxo["isCoinbase"]);
        uint256? covenant = null;
        if (!Missing(utxo["covenantId"]))
            covenant = uint256.Parse(RequiredString(utxo, "covenantId"));
        return new UtxoEntry(amount, script, daa, coinbase, covenant);
    }

    private static TxOut ReadOutput(JsonObject output)
    {
        if (Missing(output["value"]) && Missing(output["amount"]))
            throw new TransferException("The transaction output is missing a value.");
        var value = Missing(output["value"]) ? ReadU64(output, "amount") : ReadU64(output, "value");
        if (Missing(output["scriptPublicKey"]))
            throw new TransferException("The transaction output is missing a script public key.");
        var txOut = new TxOut(new Money(value), ReadScript(output["scriptPublicKey"]));
        if (output["covenant"] is JsonObject covenant)
        {
            var authorizing = ReadU64(covenant, "authorizingInput");
            if (authorizing > ushort.MaxValue)
                throw new TransferException("authorizingInput does not fit in an unsigned 16-bit integer.");
            txOut.Covenant = new CovenantBinding((ushort)authorizing, uint256.Parse(RequiredString(covenant, "covenantId")));
        }
        return txOut;
    }

    private static ScriptPubKey ReadScript(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
            return ReadVersionPrefixed(text);
        if (node is JsonObject obj)
        {
            var versionValue = Missing(obj["version"]) ? 0UL : ReadU64(obj, "version");
            if (versionValue > ushort.MaxValue)
                throw new TransferException("The script public key could not be read.");
            var scriptNode = obj["script"] ?? obj["scriptPublicKey"];
            if (Missing(scriptNode))
                throw new TransferException("The script public key is missing script bytes.");
            return new ScriptPubKey((ushort)versionValue, DecodeHex(NodeText(scriptNode)));
        }
        throw new TransferException("The script public key is not an object or a hex string.");
    }

    private static ScriptPubKey ReadVersionPrefixed(string text)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            text = text.Substring(2);
        if (text.Length < 4 || (text.Length & 1) != 0)
            throw new TransferException("Script public key hex must start with a 2-byte version.");
        var bytes = Encoders.Hex.DecodeData(text);
        var version = (ushort)((bytes[0] << 8) | bytes[1]);
        var script = new byte[bytes.Length - 2];
        Buffer.BlockCopy(bytes, 2, script, 0, script.Length);
        return new ScriptPubKey(version, script);
    }

    private static string ScriptPrefix(JsonNode? node)
    {
        string hex;
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text.Substring(2) : text;
        }
        else
        {
            hex = VersionPrefixedHex(ReadScript(node));
        }
        hex = hex.ToLowerInvariant();
        return hex.Length <= 16 ? hex : hex.Substring(0, 16);
    }

    private static byte[] DecodeHex(string text)
    {
        if (text.Length == 0) return Array.Empty<byte>();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            text = text.Substring(2);
        return Encoders.Hex.DecodeData(text);
    }

    private static string OptionalString(JsonObject obj, string name)
    {
        if (Missing(obj[name])) return "";
        return NodeText(obj[name]);
    }

    private static string RequiredString(JsonObject obj, string name)
    {
        if (Missing(obj[name]))
            throw new TransferException("The transaction JSON is missing " + name + ".");
        var text = NodeText(obj[name]);
        if (text.Length == 0)
            throw new TransferException("The transaction JSON is missing " + name + ".");
        return text;
    }

    private static string NodeText(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
            return text;
        throw new TransferException("The transaction JSON could not be read.");
    }

    private static bool Missing(JsonNode? node)
    {
        if (node is null) return true;
        return node is JsonValue value && value.TryGetValue<JsonElement>(out var element) && element.ValueKind == JsonValueKind.Null;
    }

    private static ulong ReadU64(JsonObject obj, string name) => ReadU64Node(obj[name], name);

    private static uint ReadU32(JsonObject obj, string name)
    {
        var value = ReadU64(obj, name);
        if (value > uint.MaxValue)
            throw new TransferException(name + " does not fit in an unsigned 32-bit integer.");
        return (uint)value;
    }

    private static byte ReadByte(JsonObject obj, string name)
    {
        var value = ReadU64(obj, name);
        if (value > byte.MaxValue)
            throw new TransferException(name + " does not fit in a byte.");
        return (byte)value;
    }

    private static ulong ReadU64Node(JsonNode? node, string name)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<ulong>(out var number)) return number;
            if (value.TryGetValue<long>(out var signed) && signed >= 0) return (ulong)signed;
            if (value.TryGetValue<string>(out var text) && ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
            if (value.TryGetValue<JsonElement>(out var element))
            {
                if (element.ValueKind == JsonValueKind.Number && element.TryGetUInt64(out var fromElement))
                    return fromElement;
                if (element.ValueKind == JsonValueKind.String
                    && ulong.TryParse(element.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var fromText))
                    return fromText;
            }
        }
        throw new TransferException(name + " is not an unsigned integer.");
    }

    private static bool ReadBool(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var flag)) return flag;
            if (value.TryGetValue<string>(out var text))
            {
                if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(text, "false", StringComparison.OrdinalIgnoreCase)) return false;
            }
        }
        throw new TransferException("Expected a boolean.");
    }
}
