using NKaspa;
using NKaspa.RPC;

namespace KasNetWallet.Core.Rpc;

public sealed record NodeStatus(string ServerVersion, string NetworkId, bool IsSynced, bool HasUtxoIndex, ulong VirtualDaaScore);

/// <summary>Thin wallet-facing wrapper over NKaspa's <see cref="IKaspaRpcClient"/>.</summary>
public interface IWalletNode : IAsyncDisposable
{
    Task<NodeStatus> GetStatusAsync(CancellationToken ct = default);
    Task<Money> GetBalanceAsync(string address, CancellationToken ct = default);
    Task<IReadOnlyList<Coin>> GetCoinsAsync(string address, CancellationToken ct = default);
    /// <summary>Normal-bucket fee rate in sompi/gram, or null if the node does not report one.</summary>
    Task<double?> GetNormalFeeRateAsync(CancellationToken ct = default);
    /// <summary>Raw node fee estimate. The default reports that this node cannot read one.</summary>
    Task<RpcFeeEstimate> GetFeeEstimateAsync(CancellationToken ct = default)
        => Task.FromException<RpcFeeEstimate>(new NotSupportedException());
    /// <summary>All fee buckets (priority, normal, low) for the idle/busy decision, or null if none are reported.
    /// Default: only the normal rate (implementations that can read all buckets override this).</summary>
    async Task<Transfer.FeeSnapshot?> GetFeeSnapshotAsync(CancellationToken ct = default)
    {
        var r = await GetNormalFeeRateAsync(ct).ConfigureAwait(false);
        return r is double d ? new Transfer.FeeSnapshot(null, new[] { d }, Array.Empty<double>()) : null;
    }
    Task<string> SubmitAsync(Transaction tx, CancellationToken ct = default);

    /// <summary>
    /// UTXO-change subscription. The default reports that this node cannot subscribe.
    /// <see cref="WrpcWalletNode"/> forwards to NKaspa <c>NotifyUtxosChangedAsync</c>.
    /// </summary>
    Task<KaspaSubscription> WatchUtxosAsync(IReadOnlyList<string> addresses, Action<RpcUtxosChanged> onChanged, CancellationToken ct = default)
        => Task.FromException<KaspaSubscription>(new NotSupportedException("This node does not support UTXO subscriptions."));

    /// <summary>Reads one transaction from the node. The default reports that this node cannot look one up.</summary>
    Task<WalletTxLookup> GetTransactionAsync(string txId, CancellationToken ct = default)
        => Task.FromException<WalletTxLookup>(new NotSupportedException());
}
