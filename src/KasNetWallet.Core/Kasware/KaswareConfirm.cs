using System.Globalization;
using System.Text;
using KasNetWallet.Core.Transfer;

namespace KasNetWallet.Core.Kasware;

/// <summary>Caller confirmation for an external signature or broadcast. Null refuses.</summary>
public delegate bool TxConfirm(KaswareConfirmSummary summary);

/// <summary>One output line in a confirmation: sompi, and the first hex characters of the script public key.</summary>
public readonly record struct KaswareOutputLine(ulong Sompi, string ScriptPrefix);

/// <summary>Text shown before an external signature or a broadcast. A missing callback is a refusal.</summary>
public sealed class KaswareConfirmSummary
{
    /// <summary>Shown when a named input is a script hash. The redeem script is not in the wallet request.</summary>
    public const string ScriptHashNotice = "这一输入是脚本哈希，请求里没有赎回脚本，将用当前地址签名。";

    public KaswareConfirmSummary(string address, WalletNetwork network, IReadOnlyList<int> inputIndexes,
        IReadOnlyList<KaswareOutputLine> outputs, bool broadcast, bool scriptHash, string? extra)
    {
        Address = address;
        Network = network;
        InputIndexes = inputIndexes;
        Outputs = outputs;
        Broadcast = broadcast;
        var action = broadcast ? "广播" : "签名";
        var indexes = inputIndexes.Count == 0 ? "（无）" : string.Join(", ", inputIndexes.Select(i => i.ToString(CultureInfo.InvariantCulture)));
        var indexLabel = broadcast ? "交易输入" : "将签名的输入";
        var text = new StringBuilder();
        text.Append("地址：").Append(address).Append('\n');
        text.Append("网络：").Append(network).Append('\n');
        text.Append("动作：").Append(action).Append('\n');
        text.Append(indexLabel).Append('：').Append(indexes).Append('\n');
        text.Append("输出：\n");
        if (outputs.Count == 0)
            text.Append("  （无）\n");
        foreach (var output in outputs)
        {
            text.Append("  ").Append(output.Sompi.ToString(CultureInfo.InvariantCulture));
            text.Append(" sompi  脚本 ").Append(output.ScriptPrefix).Append('\n');
        }
        if (scriptHash && !broadcast)
            text.Append(ScriptHashNotice).Append('\n');
        if (!string.IsNullOrEmpty(extra))
            text.Append(extra);
        Text = text.ToString();
    }

    public string Address { get; }
    public WalletNetwork Network { get; }
    public IReadOnlyList<int> InputIndexes { get; }
    public IReadOnlyList<KaswareOutputLine> Outputs { get; }
    public bool Broadcast { get; }
    public string Text { get; }
}

internal static class KaswareGate
{
    /// <summary>Null and false refuse. A thrown callback is logged as a refusal and then rethrown.</summary>
    public static bool Accepted(TxConfirm? confirm, KaswareConfirmSummary summary, string action)
    {
        try
        {
            return confirm?.Invoke(summary) ?? false;
        }
        catch
        {
            WalletLog.Info($"Kasware refused {action} network {summary.Network}");
            throw;
        }
    }

    public static void Refuse(KaswareConfirmSummary summary, string action)
    {
        WalletLog.Info($"Kasware refused {action} network {summary.Network}");
        var message = summary.Broadcast
            ? "Broadcast requires explicit user confirmation."
            : "Signature requires explicit user confirmation.";
        throw new TransferException(message);
    }
}
