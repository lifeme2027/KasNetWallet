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
    /// <summary>All fee buckets (priority, normal, low) for the idle/busy decision, or null if none are reported.
    /// Default: only the normal rate (implementations that can read all buckets override this).</summary>
    async Task<Transfer.FeeSnapshot?> GetFeeSnapshotAsync(CancellationToken ct = default)
    {
        var r = await GetNormalFeeRateAsync(ct).ConfigureAwait(false);
        return r is double d ? new Transfer.FeeSnapshot(null, new[] { d }, Array.Empty<double>()) : null;
    }
    Task<string> SubmitAsync(Transaction tx, CancellationToken ct = default);
}
