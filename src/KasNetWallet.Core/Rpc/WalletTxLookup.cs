using System.Text;
using System.Text.Json;

namespace KasNetWallet.Core.Rpc;

/// <summary>A transaction read from the node. Payload is UTF-8 when the bytes decode.</summary>
public sealed record WalletTxLookup(
    string TxId,
    bool Found,
    bool Confirmed,
    int Confirmations,
    string? Payload,
    string? From,
    IReadOnlyList<string> Outputs)
{
    public static WalletTxLookup Missing(string txId) =>
        new(txId, false, false, 0, null, null, Array.Empty<string>());

    public static WalletTxLookup Parse(string txId, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.Object)
        {
            var message = error.TryGetProperty("message", out var messageElement) ? messageElement.GetString() ?? "" : "";
            if (message.Contains("not found", StringComparison.OrdinalIgnoreCase))
                return Missing(txId);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? "Node rejected the transaction lookup." : message);
        }

        var body = root;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("result", out var result))
            body = result;
        if (body.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return Missing(txId);

        JsonElement tx;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("transaction", out var wrapped))
        {
            if (wrapped.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return Missing(txId);
            tx = wrapped;
            if (tx.ValueKind == JsonValueKind.Object
                && tx.TryGetProperty("transaction", out var inner)
                && inner.ValueKind == JsonValueKind.Object)
                tx = inner;
        }
        else if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("outputs", out _))
        {
            tx = body;
        }
        else
        {
            return Missing(txId);
        }

        var outputs = new List<string>();
        if (tx.TryGetProperty("outputs", out var outputList) && outputList.ValueKind == JsonValueKind.Array)
        {
            foreach (var output in outputList.EnumerateArray())
            {
                var address = AddressOf(output);
                if (!string.IsNullOrWhiteSpace(address))
                    outputs.Add(address);
            }
        }

        string? from = null;
        if (tx.TryGetProperty("inputs", out var inputs) && inputs.ValueKind == JsonValueKind.Array)
        {
            foreach (var input in inputs.EnumerateArray())
            {
                from = AddressOf(input);
                if (!string.IsNullOrWhiteSpace(from))
                    break;
            }
        }

        var confirmed = IsConfirmed(tx);
        return new WalletTxLookup(
            txId,
            true,
            confirmed,
            confirmed ? 1 : 0,
            PayloadText(Text(tx, "payload")),
            from,
            outputs);
    }

    static bool IsConfirmed(JsonElement tx)
    {
        if (!tx.TryGetProperty("verboseData", out var verbose) || verbose.ValueKind != JsonValueKind.Object)
            return false;
        if (verbose.TryGetProperty("isAccepted", out var accepted) && accepted.ValueKind == JsonValueKind.True)
            return true;
        return HashPresent(verbose, "acceptingBlockHash") || HashPresent(verbose, "blockHash");
    }

    static bool HashPresent(JsonElement verbose, string name)
    {
        var text = Text(verbose, name);
        return !string.IsNullOrWhiteSpace(text) && text.Trim('0').Length > 0;
    }

    static string? AddressOf(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return null;
        if (item.TryGetProperty("verboseData", out var verbose))
        {
            var address = Text(verbose, "scriptPublicKeyAddress");
            if (!string.IsNullOrWhiteSpace(address))
                return address;
        }
        return Text(item, "scriptPublicKeyAddress") ?? Text(item, "previousOutpointAddress");
    }

    static string? Text(JsonElement item, string name)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    static string? PayloadText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var text = raw.Trim();
        if (text.StartsWith("TUWE1:", StringComparison.Ordinal))
            return text;
        try
        {
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                text = text[2..];
            if (text.Length % 2 != 0 || text.Any(c => !Uri.IsHexDigit(c)))
                return text;
            return Encoding.UTF8.GetString(Convert.FromHexString(text));
        }
        catch (FormatException)
        {
            return raw.Trim();
        }
    }
}
