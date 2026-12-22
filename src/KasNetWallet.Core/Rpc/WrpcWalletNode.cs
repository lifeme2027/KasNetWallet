using System.Globalization;
using NKaspa;
using NKaspa.RPC;

namespace KasNetWallet.Core.Rpc;

/// <summary>wRPC (JSON over WebSocket) node connection using NKaspa's KaspaWebSocketChannel + KaspaWrpcJsonClient.</summary>
public sealed class WrpcWalletNode : IWalletNode
{
    private readonly KaspaWebSocketChannel? _channel;
    private readonly IKaspaRpcClient _rpc;
    private long _lookupId = 1_000_000_000;

    private WrpcWalletNode(KaspaWebSocketChannel? channel, IKaspaRpcClient rpc)
    {
        _channel = channel;
        _rpc = rpc;
    }

    /// <summary>For tests: wrap any NKaspa RPC client (e.g. over a canned channel).</summary>
    public static WrpcWalletNode FromClient(IKaspaRpcClient rpc) => new(null, rpc);

    /// <summary>Wallet cap on one wRPC frame (NKaspa 5c49251 default is also 16 MiB; set explicitly as a guard).</summary>
    public const int MaxMessageBytes = 16 * 1024 * 1024;

    public static async Task<WrpcWalletNode> ConnectAsync(string url, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        // NKaspa 5c49251 options: frame size cap and timeouts. AutoReconnect stays off: ResilientWalletNode owns
        // reconnect/failover so that a reconnect is always followed by a network-id re-check.
        var options = new KaspaWebSocketOptions { MaxMessageBytes = MaxMessageBytes, AutoReconnect = false };
        if (timeout is TimeSpan t && t > TimeSpan.Zero) { options.ConnectTimeout = t; options.RequestTimeout = t; }
        var channel = new KaspaWebSocketChannel(new Uri(url), options);
        try
        {
            await channel.ConnectAsync(ct).ConfigureAwait(false);
            return new WrpcWalletNode(channel, new KaspaWrpcJsonClient(channel));
        }
        catch
        {
            await channel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<NodeStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var i = await _rpc.GetServerInfoAsync(ct).ConfigureAwait(false);
        return new NodeStatus(i.ServerVersion, i.NetworkId, i.IsSynced, i.HasUtxoIndex, i.VirtualDaaScore);
    }

    public Task<Money> GetBalanceAsync(string address, CancellationToken ct = default) => _rpc.GetBalanceByAddressAsync(address, ct);

    public async Task<IReadOnlyList<Coin>> GetCoinsAsync(string address, CancellationToken ct = default)
    {
        var list = await _rpc.GetUtxosByAddressesAsync(new[] { address }, ct).ConfigureAwait(false);
        return list.Select(u => new Coin(u.Outpoint, u.Entry)).ToList();
    }

    public async Task<double?> GetNormalFeeRateAsync(CancellationToken ct = default)
    {
        var est = await GetFeeEstimateAsync(ct).ConfigureAwait(false);
        if (est.NormalBuckets.Count > 0) return est.NormalBuckets[0].Feerate;
        return est.PriorityBucket?.Feerate;
    }

    public Task<RpcFeeEstimate> GetFeeEstimateAsync(CancellationToken ct = default) =>
        _rpc.GetFeeEstimateAsync(ct);

    /// <summary>Fee-mode fix: reads every bucket so "idle" means priority, normal and low are all at 100 (not only NormalBuckets[0]).</summary>
    public async Task<Transfer.FeeSnapshot?> GetFeeSnapshotAsync(CancellationToken ct = default)
    {
        var est = await GetFeeEstimateAsync(ct).ConfigureAwait(false);
        var s = new Transfer.FeeSnapshot(est.PriorityBucket?.Feerate, est.NormalBuckets.Select(b => b.Feerate).ToArray(), est.LowBuckets.Select(b => b.Feerate).ToArray());
        return s.IsEmpty ? null : s;
    }

    public async Task<string> SubmitAsync(Transaction tx, CancellationToken ct = default) =>
        (await _rpc.SubmitTransactionAsync(tx, false, ct).ConfigureAwait(false)).ToString();

    public Task<KaspaSubscription> WatchUtxosAsync(IReadOnlyList<string> addresses, Action<RpcUtxosChanged> onChanged, CancellationToken ct = default) =>
        _rpc.NotifyUtxosChangedAsync(addresses, onChanged, ct);

    public async Task<WalletTxLookup> GetTransactionAsync(string txId, CancellationToken ct = default)
    {
        if (_channel is null)
            throw new NotSupportedException();
        var id = (txId ?? "").Trim().ToLowerInvariant();
        if (id.Length != 64 || id.Any(c => !Uri.IsHexDigit(c)))
            throw new FormatException("Transaction id must be 64 hexadecimal characters.");
        var requestId = Interlocked.Increment(ref _lookupId);
        var request = "{\"id\":" + requestId.ToString(CultureInfo.InvariantCulture)
            + ",\"method\":\"getTransaction\",\"params\":{\"transactionId\":\"" + id
            + "\",\"includeTransactionVerboseData\":true}}";
        var response = await _channel.ExchangeAsync(request, ct).ConfigureAwait(false);
        return WalletTxLookup.Parse(id, response);
    }

    public ValueTask DisposeAsync() => _channel?.DisposeAsync() ?? ValueTask.CompletedTask;
}
