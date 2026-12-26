using System.Globalization;
using System.Text.Json.Serialization;
using NKaspa;

namespace KasNetWallet.Core.Kasware;

/// <summary>One coin in the shape <c>bondPay.readUtxo</c> accepts.</summary>
public sealed class KaswareUtxo
{
    [JsonPropertyName("outpoint")]
    public KaswareOutpoint Outpoint { get; init; } = new();

    [JsonPropertyName("utxoEntry")]
    public KaswareUtxoEntry UtxoEntry { get; init; } = new();

    internal static KaswareUtxo FromCoin(Coin coin)
    {
        return new KaswareUtxo
        {
            Outpoint = new KaswareOutpoint
            {
                TransactionId = coin.Outpoint.TransactionId.ToString(),
                Index = coin.Outpoint.Index,
            },
            UtxoEntry = new KaswareUtxoEntry
            {
                Amount = coin.Utxo.Amount.Sompi.ToString(CultureInfo.InvariantCulture),
                ScriptPublicKey = KaswareTx.VersionPrefixedHex(coin.Utxo.ScriptPublicKey),
                BlockDaaScore = coin.Utxo.BlockDaaScore.ToString(CultureInfo.InvariantCulture),
                IsCoinbase = coin.Utxo.IsCoinbase,
            },
        };
    }
}

/// <summary>Outpoint of a <see cref="KaswareUtxo"/>.</summary>
public sealed class KaswareOutpoint
{
    [JsonPropertyName("transactionId")]
    public string TransactionId { get; init; } = "";

    [JsonPropertyName("index")]
    public uint Index { get; init; }
}

/// <summary>Entry of a <see cref="KaswareUtxo"/>. Amounts and scores are decimal strings.</summary>
public sealed class KaswareUtxoEntry
{
    [JsonPropertyName("amount")]
    public string Amount { get; init; } = "";

    [JsonPropertyName("scriptPublicKey")]
    public string ScriptPublicKey { get; init; } = "";

    [JsonPropertyName("blockDaaScore")]
    public string BlockDaaScore { get; init; } = "";

    [JsonPropertyName("isCoinbase")]
    public bool IsCoinbase { get; init; }
}
