using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using KasNetWallet.Core.Kasware;
using KasNetWallet.Core.Keystore;
using KasNetWallet.Core.Rpc;
using KasNetWallet.Core.Transfer;
using KasNetWallet.Core.Tracking;

namespace KasNetWallet.Core;

/// <summary>Application facade used by the UI: keystore file lifecycle, unlock/lock, node queries, transfer.</summary>
public sealed class WalletManager : IAsyncDisposable
{
    /// <summary>The only password source besides the caller argument. There is no built-in password.</summary>
    public const string PasswordEnvironmentVariable = "KASNET_WALLET_PASSWORD";
    private HdAccount? _account;
    private IWalletNode? _node;

    public WalletManager(string directory, WalletSettings settings, KdfParameters? kdf = null)
    {
        Directory = directory;
        Settings = settings;
        Kdf = kdf ?? KdfParameters.Default;
    }

    public string Directory { get; }
    public WalletSettings Settings { get; }
    public KdfParameters Kdf { get; }
    public string KeystorePath => Path.Combine(Directory, $"wallet.{Settings.Network.ToString().ToLowerInvariant()}.json");
    public bool KeystoreExists => File.Exists(KeystorePath);
    public bool IsUnlocked => _account != null;
    public string? Address => _account?.Address ?? (TryLoadKeystore(out var f, out _) ? f!.Address : null);

    /// <summary>Never throws: returns false with a user-safe error when the wallet file is missing/corrupt (KDW-05).</summary>
    public bool TryLoadKeystore(out KeystoreFile? file, out string? error)
    {
        file = null; error = null;
        if (!KeystoreExists) { error = "No wallet file."; return false; }
        try { file = WalletKeystore.Load(KeystorePath); return true; }
        catch (KeystoreCorruptException ex) { error = ex.Message; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = "Cannot read the wallet file (" + ex.GetType().Name + "). Check file permissions or restore it from backup."; }
        return false;
    }

    /// <summary>Loads the keystore or throws a single (non-nested) user-presentable exception (N5).</summary>
    private KeystoreFile LoadKeystoreOrThrow()
    {
        if (!KeystoreExists) throw new FileNotFoundException("No wallet file.");
        try { return WalletKeystore.Load(KeystorePath); }
        catch (KeystoreCorruptException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new IOException("Cannot read the wallet file (" + ex.GetType().Name + "). Check file permissions or restore it from backup.", ex); }
    }

    /// <summary>Non-null when the last Unlock() had to auto-recover the throttle state (N1). UI shows it once.</summary>
    public string? ThrottleNotice { get; private set; }

    /// <summary>Per-process copy of the throttle state, so a non-writable state file cannot disable throttling (R3-1).</summary>
    private static readonly Dictionary<string, UnlockThrottle> MemoryThrottle = new(StringComparer.Ordinal);

    /// <summary>
    /// NEW wallet: requires a passed <see cref="BackupChallenge"/> for this exact mnemonic before anything is written (KDW-04).
    /// </summary>
    public void CreateNew(string mnemonic, string password, BackupChallenge backup)
    {
        if (backup is null || !backup.IsVerified) throw new InvalidOperationException("Recovery phrase backup has not been verified.");
        if (!backup.Matches(mnemonic)) throw new InvalidOperationException("Backup verification belongs to a different recovery phrase.");
        CreateOrImport(mnemonic, password);
    }

    /// <summary>Import (user already owns the phrase), or internal use by <see cref="CreateNew"/>. Refuses to overwrite.</summary>
    public void CreateOrImport(string mnemonic, string password)
    {
        if (KeystoreExists) throw new InvalidOperationException("A wallet already exists for this network. Remove/back up the file first.");
        password = NormalizePassword(password);
        var file = WalletKeystore.Encrypt(mnemonic, password, Settings.Network, Kdf);
        WalletKeystore.Save(file, KeystorePath);
    }

    /// <summary>
    /// Throws only user-presentable exceptions: <see cref="ArgumentException"/> (empty password), <see cref="UnlockThrottledException"/>,
    /// <see cref="WrongPasswordException"/>, <see cref="KeystoreCorruptException"/>. Failed attempts persist across restarts (KDW-09).
    /// </summary>
    /// <summary>Unlocks with <see cref="PasswordEnvironmentVariable"/>. An unset variable does not fall back to another password.</summary>
    public void UnlockFromEnvironment()
    {
        var password = Environment.GetEnvironmentVariable(PasswordEnvironmentVariable);
        if (string.IsNullOrEmpty(password))
            throw new InvalidOperationException(PasswordEnvironmentVariable + " is not set.");
        Unlock(password);
    }

    public void Unlock(string password)
    {
        Lock();
        var state = UnlockThrottle.Load(ThrottlePath, DateTimeOffset.UtcNow, out var notice);
        // R3-1: an in-process record (kept when the file could not be written) wins if it is stricter.
        lock (MemoryThrottle)
            if (MemoryThrottle.TryGetValue(ThrottlePath, out var mem) && mem.Remaining(DateTimeOffset.UtcNow) >= state.Remaining(DateTimeOffset.UtcNow))
                state = new UnlockThrottle { Failures = mem.Failures, LastFailureUtc = mem.LastFailureUtc };
        ThrottleNotice = notice;
        var remaining = state.Remaining(DateTimeOffset.UtcNow);
        if (remaining > TimeSpan.Zero) throw new UnlockThrottledException(remaining);
        var pw = NormalizePassword(password, checkStrength: false);
        var file = LoadKeystoreOrThrow();
        try
        {
            _account = WalletKeystore.Unlock(file, pw);
            UnlockThrottle.Reset(ThrottlePath);
            lock (MemoryThrottle) MemoryThrottle.Remove(ThrottlePath);
        }
        catch (WrongPasswordException)
        {
            state.RecordFailure(DateTimeOffset.UtcNow);
            var saved = state.Save(ThrottlePath);
            if (saved) { lock (MemoryThrottle) MemoryThrottle.Remove(ThrottlePath); }
            else
            {
                // R3-1 fail closed: strictest delay, kept in memory for this process, and tell the user.
                state.Failures = UnlockThrottle.StrictFailures;
                ThrottleNotice = "The unlock-attempt counter could not be saved (wallet folder not writable?). The strictest delay (30 s) applies to every attempt until it can be saved.";
            }
            if (!saved) lock (MemoryThrottle) MemoryThrottle[ThrottlePath] = new UnlockThrottle { Failures = state.Failures, LastFailureUtc = state.LastFailureUtc };
            throw;
        }
    }

    public string ThrottlePath => Path.Combine(Directory, $"unlock-state.{Settings.Network.ToString().ToLowerInvariant()}.json");

    /// <summary>NFKC-normalizes; empty passwords are always forbidden; new passwords need ≥8 chars.</summary>
    public static string NormalizePassword(string password, bool checkStrength = true)
    {
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("Password must not be empty.");
        var n = password.Normalize(NormalizationForm.FormKC);
        if (checkStrength && n.Length < 8) throw new ArgumentException("Password must be at least 8 characters.");
        return n;
    }

    /// <summary>Re-encrypts the keystore under a new password (fresh salt/nonce). Old password stops working.</summary>
    public void ChangePassword(string oldPassword, string newPassword)
    {
        var file = LoadKeystoreOrThrow();
        var phrase = WalletKeystore.Decrypt(file, NormalizePassword(oldPassword, false));
        var updated = WalletKeystore.Encrypt(phrase, NormalizePassword(newPassword), Settings.Network, Kdf);
        WalletKeystore.Save(updated, KeystorePath);
    }

    public string HistoryPath => Path.Combine(Directory, $"history.{Settings.Network.ToString().ToLowerInvariant()}.json");
    public TxTracker Tracker { get; private set; } = new();

    /// <summary>Re-checks every tracked tx against the current UTXO set + virtual DAA score (reorg aware).</summary>
    public async Task<IReadOnlyList<TrackedTx>> RecheckHistoryAsync(CancellationToken ct = default)
    {
        var st = await Node.GetStatusAsync(ct);
        var coins = await Node.GetCoinsAsync(Address!, ct);
        Tracker.Recheck(coins, st.VirtualDaaScore);
        Tracker.Save(HistoryPath);
        return Tracker.Items;
    }

    public void Lock()
    {
        _account?.Dispose();
        _account = null;
    }

    public string SessionPath => Path.Combine(Directory, $"session.{Settings.Network.ToString().ToLowerInvariant()}.bin");

    /// <summary>True when a previous unlock is still inside <see cref="UnlockSession.Lifetime"/>.</summary>
    public bool SessionOpen => UnlockSession.IsOpen(SessionPath, DateTimeOffset.UtcNow);

    /// <summary>Stores the unlocked receive key for this Windows user. The keystore password is still required to create it.</summary>
    public DateTimeOffset SaveSession(TimeSpan lifetime)
    {
        if (lifetime <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(lifetime));
        return SaveSessionUntil(DateTimeOffset.UtcNow.Add(lifetime));
    }

    internal DateTimeOffset SaveSessionUntil(DateTimeOffset until)
    {
        var secret = Account.Key.ToBytes();
        try
        {
            UnlockSession.Write(SessionPath, Address ?? throw new InvalidOperationException("No wallet."), secret, until);
            return until;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary>Loads a live session. A missing, expired, or mismatched session stays locked.</summary>
    public bool TryResumeSession()
    {
        if (IsUnlocked) return true;
        if (!KeystoreExists) return false;
        byte[]? secret = null;
        try
        {
            if (!UnlockSession.TryRead(SessionPath, DateTimeOffset.UtcNow, out secret, out var address, out _))
                return false;
            var account = HdAccount.FromPrivateKey(secret, Settings.Network);
            var expected = Address;
            if (!string.Equals(account.Address, address, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(account.Address, expected, StringComparison.OrdinalIgnoreCase))
            {
                account.Dispose();
                UnlockSession.Delete(SessionPath);
                return false;
            }
            Lock();
            _account = account;
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException or IOException or ArgumentException)
        {
            UnlockSession.Delete(SessionPath);
            return false;
        }
        finally
        {
            if (secret is not null) CryptographicOperations.ZeroMemory(secret);
        }
    }

    public void ClearSession()
    {
        Lock();
        UnlockSession.Delete(SessionPath);
    }

    /// <summary>
    /// Signs <paramref name="message"/> with the unlocked receive key.
    /// The digest is NKaspa personal-message signing (Kasware).
    /// Returns the 64-byte Schnorr signature as lowercase hex. Does not broadcast.
    /// </summary>
    public string SignPersonalMessage(string message)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));
        return NKaspa.PersonalMessage.SignMessage(Account.Key, message).ToString();
    }

    /// <summary>
    /// Signs <paramref name="message"/> with <paramref name="options"/>.
    /// <see cref="PersonalSignOptions.NoAuxRand"/> selects the Kasware no-auxiliary signature.
    /// The parameterless method still draws fresh auxiliary bytes.
    /// </summary>
    public string SignPersonalMessage(string message, PersonalSignOptions options)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));
        var signature = options.NoAuxRand
            ? NKaspa.PersonalMessage.SignMessage(Account.Key, message, noAuxRand: true)
            : NKaspa.PersonalMessage.SignMessage(Account.Key, message);
        return signature.ToString();
    }

    /// <summary>Checks a personal-message signature against this wallet's address. Does not need the key to be unlocked.</summary>
    public bool VerifyPersonalMessage(string message, string signatureHex)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));
        if (signatureHex is null) throw new ArgumentNullException(nameof(signatureHex));
        var address = Address ?? throw new InvalidOperationException("No wallet.");
        return NKaspa.PersonalMessage.VerifyMessage(
            NKaspa.KaspaAddress.Parse(address, Settings.Network.ToNKaspa()),
            message,
            NKaspa.Crypto.SchnorrSignature.Parse(signatureHex));
    }

    /// <summary>The unlocked receive address. A locked wallet throws and does not return an empty array.</summary>
    public string[] RequestAccounts() => new[] { Account.Address };

    /// <summary>64 lowercase hex characters of the unlocked account's x-only public key.</summary>
    public string GetPublicKeyHex() => NKaspa.DataEncoders.Encoders.Hex.EncodeData(Account.Key.PubKey.ToBytes());

    /// <summary>Coins of the unlocked address from the current node. Amounts are decimal strings. The script hex starts with the version.</summary>
    public async Task<IReadOnlyList<KaswareUtxo>> GetUtxoEntriesAsync(CancellationToken ct = default)
    {
        var coins = await Node.GetCoinsAsync(Account.Address, ct).ConfigureAwait(false);
        var list = new List<KaswareUtxo>(coins.Count);
        foreach (var coin in coins)
            list.Add(KaswareUtxo.FromCoin(coin));
        return list;
    }

    /// <summary>
    /// Signs an external transaction JSON document. A null callback refuses before any signature is written.
    /// The returned document keeps the caller's shape and fills named <c>signatureScript</c> values plus the real id.
    /// </summary>
    public string SignPskt(string requestJson, TxConfirm? confirm)
    {
        if (requestJson is null) throw new ArgumentNullException(nameof(requestJson));
        return KaswareSigner.Sign(Account, requestJson, confirm, ReadOnlySpan<byte>.Empty);
    }

    /// <summary>Test hook. Thirty-two zero bytes lock a transaction signature. They are not personal-message <c>noAuxRand</c>.</summary>
    internal string SignPskt(string requestJson, TxConfirm? confirm, byte[] auxRand32)
    {
        if (requestJson is null) throw new ArgumentNullException(nameof(requestJson));
        if (auxRand32 is null) throw new ArgumentNullException(nameof(auxRand32));
        return KaswareSigner.Sign(Account, requestJson, confirm, auxRand32);
    }

    /// <summary>
    /// Sends <paramref name="sompi"/> through <see cref="PrepareTransferAsync"/> and <see cref="BroadcastAsync"/>.
    /// <paramref name="confirm"/> must return true before the broadcast. A null callback does not submit.
    /// </summary>
    public async Task<string> SendKaspaAsync(string to, ulong sompi, TxConfirm? confirm, CancellationToken ct = default)
    {
        if (to is null) throw new ArgumentNullException(nameof(to));
        var plan = await PrepareTransferAsync(to, sompi, FeeMode.MinimumRelay, ct).ConfigureAwait(false);
        var summary = TransferSummary(plan);
        if (!KaswareGate.Accepted(confirm, summary, "send"))
            KaswareGate.Refuse(summary, "send");
        var id = await BroadcastAsync(plan, userConfirmed: true, ct, warningsAcknowledged: true).ConfigureAwait(false);
        WalletLog.Info($"Kasware send tx {id} network {Settings.Network}");
        return id;
    }

    /// <summary>
    /// Submits a signed transaction JSON document, or an apply response that contains one.
    /// The node network must match the wallet, and the node must be synced. A null callback does not submit.
    /// </summary>
    public async Task<string> PushTxAsync(string payload, TxConfirm? confirm, CancellationToken ct = default)
    {
        if (payload is null) throw new ArgumentNullException(nameof(payload));
        var account = Account;
        var parsed = KaswareTx.ParseForSubmit(payload);
        var summary = KaswareTx.Summary(account.Address, Settings.Network, parsed, broadcast: true);
        if (!KaswareGate.Accepted(confirm, summary, "push"))
            KaswareGate.Refuse(summary, "push");
        var status = await Node.GetStatusAsync(ct).ConfigureAwait(false);
        var expected = Settings.Network.ExpectedNodeNetworkId();
        if (!string.Equals(status.NetworkId, expected, StringComparison.OrdinalIgnoreCase))
            throw new TransferException($"Node network '{status.NetworkId}' does not match wallet network '{expected}'.");
        if (!status.IsSynced)
            throw new TransferException("Node is not synced.");
        string id;
        try { id = await Node.SubmitAsync(parsed.Transaction, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or System.Net.WebSockets.WebSocketException)
        {
            throw new TransferStatusUnknownException(parsed.Transaction.GetId().ToString());
        }
        id = RequireTxId(id);
        WalletLog.Info("Kasware push inputs " + string.Join(",", summary.InputIndexes) + " tx " + id + " network " + Settings.Network);
        return id;
    }

    private static KaswareConfirmSummary TransferSummary(TransferPlan plan)
    {
        var extra = new StringBuilder();
        extra.Append("收款：").Append(plan.To).Append('\n');
        extra.Append("金额：").Append(plan.AmountSompi.ToString(CultureInfo.InvariantCulture)).Append(" sompi\n");
        extra.Append("手续费：").Append(plan.FeeSompi.ToString(CultureInfo.InvariantCulture)).Append(" sompi\n");
        foreach (var warning in plan.Warnings)
            extra.Append(warning).Append('\n');
        var indexes = new int[plan.Transaction.Inputs.Count];
        for (var i = 0; i < indexes.Length; i++) indexes[i] = i;
        var outputs = new List<KaswareOutputLine>(plan.Transaction.Outputs.Count);
        foreach (var output in plan.Transaction.Outputs)
        {
            var hex = KaswareTx.VersionPrefixedHex(output.ScriptPublicKey);
            outputs.Add(new KaswareOutputLine(output.Value.Sompi, hex.Length <= 16 ? hex : hex.Substring(0, 16)));
        }
        return new KaswareConfirmSummary(plan.From, plan.Network, indexes, outputs, broadcast: true, scriptHash: false, extra.ToString());
    }

    private static string RequireTxId(string id)
    {
        var text = (id ?? "").Trim().ToLowerInvariant();
        if (text.Length != 64 || text.Any(c => !Uri.IsHexDigit(c)) || text.All(c => c == '0'))
            throw new TransferException("The node did not return a transaction id.");
        return text;
    }

    public async Task<ScriptLockPlan> PrepareScriptPaymentAsync(byte[] redeemScript, ulong amountSompi, byte[]? payload = null, CancellationToken ct = default)
    {
        var coins = await Node.GetCoinsAsync(Account.Address, ct);
        return ScriptLock.BuildPayment(Account, coins, redeemScript, amountSompi, payload, massPolicy: await CurrentMassPolicyAsync(ct));
    }

    public async Task<ScriptLockPlan> PrepareScriptSpendAllAsync(NKaspa.Coin coin, byte[] redeemScript, string to, ulong lockTime, byte[]? schnorrAux = null, CancellationToken ct = default)
    {
        if (coin is null) throw new ArgumentNullException(nameof(coin));
        return ScriptLock.BuildSpendAll(Account, coin, redeemScript, to, lockTime, schnorrAux, massPolicy: await CurrentMassPolicyAsync(ct));
    }

    public Task<string> BroadcastScriptAsync(ScriptLockPlan plan, ScriptPaymentConfirm? confirm, CancellationToken ct = default) =>
        ScriptLock.BroadcastAsync(Node, plan, confirm, ct);

    public async Task<NodeStatus> ConnectAsync(CancellationToken ct = default)
    {
        if (_node != null) await _node.DisposeAsync();
        _node = null;
        _highestDaaSeen = 0; // G3: new node, new DAA history
        var node = ResilientWalletNode.ForUrl(Settings.EffectiveWrpcUrl, TimeSpan.FromSeconds(Settings.RpcTimeoutSeconds));
        NodeStatus st;
        try { st = await node.GetStatusAsync(ct); }
        catch { await node.DisposeAsync(); throw; }
        if (!string.Equals(st.NetworkId, Settings.Network.ExpectedNodeNetworkId(), StringComparison.OrdinalIgnoreCase))
        { await node.DisposeAsync(); throw new InvalidOperationException($"Node network '{st.NetworkId}' does not match '{Settings.Network.ExpectedNodeNetworkId()}'."); }
        Tracker.Load(HistoryPath);
        _node = node;
        return st;
    }

    public void UseNode(IWalletNode node) { _node = node; _highestDaaSeen = 0; }

    private IWalletNode Node => _node ?? throw new InvalidOperationException("Not connected to a node.");
    private HdAccount Account => _account ?? throw new InvalidOperationException("Wallet is locked.");

    public async Task<(ulong balance, int utxos)> RefreshAsync(CancellationToken ct = default)
    {
        var addr = Address ?? throw new InvalidOperationException("No wallet.");
        var coins = await Node.GetCoinsAsync(addr, ct);
        ulong sum = 0;
        foreach (var c in coins) sum += c.Amount.Sompi;
        return (sum, coins.Count);
    }

    /// <summary>Single-mode build. The desktop UI uses <see cref="QuoteTransferAsync"/>. The CLI can pass an explicit rate.
    /// BroadcastAsync still enforces the built-fee check for plans built here.</summary>
    public async Task<TransferPlan> PrepareTransferAsync(string to, ulong amountSompi, FeeMode mode, CancellationToken ct = default, double? feeRateSompiPerGram = null)
    {
        var coins = await Node.GetCoinsAsync(Account.Address, ct);
        double? rate = feeRateSompiPerGram ?? (mode == FeeMode.NodeEstimate ? await Node.GetNormalFeeRateAsync(ct) : null);
        return TransferService.Build(Account, coins, to, amountSompi, mode, rate, Settings.FeePolicy, await CurrentMassPolicyAsync(ct));
    }

    public async Task<TransferPlan> PreparePayloadAsync(string to, ulong amountSompi, byte[] payload, CancellationToken ct = default, double? feeRateSompiPerGram = null)
    {
        var coins = await Node.GetCoinsAsync(Account.Address, ct);
        double? rate = feeRateSompiPerGram ?? await Node.GetNormalFeeRateAsync(ct);
        return TransferService.BuildWithPayload(Account, coins, to, amountSompi, payload, FeeMode.NodeEstimate, rate, Settings.FeePolicy, await CurrentMassPolicyAsync(ct));
    }

    /// <summary>Fee-mode fix: node fee buckets for the idle/busy decision. A failed read is not fatal: the quote falls back to MinimumRelay (old default) and says so.</summary>
    private async Task<(FeeSnapshot? snapshot, string? error)> ReadFeeSnapshotAsync(FeeChoice choice, CancellationToken ct)
    {
        if (choice != FeeChoice.Auto) return (null, null);
        try { return (await Node.GetFeeSnapshotAsync(ct), null); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            WalletLog.Warn("Fee estimate unavailable: " + ex.GetType().Name);
            return (null, ex.GetType().Name);
        }
    }

    /// <summary>Idle → MinimumRelay plan; busy → full-mass and cheap-queue plans for the user to choose (FeeDecision.BuildQuote).</summary>
    public async Task<FeeQuote> QuoteTransferAsync(string to, ulong amountSompi, FeeChoice choice, CancellationToken ct = default)
    {
        var coins = await Node.GetCoinsAsync(Account.Address, ct);
        var (snap, err) = await ReadFeeSnapshotAsync(choice, ct);
        var mp = await CurrentMassPolicyAsync(ct);
        return FeeDecision.BuildQuote(choice, snap, (mode, rate) => TransferService.Build(Account, coins, to, amountSompi, mode, rate, Settings.FeePolicy, mp), snapshotError: err);
    }

    public async Task<FeeQuote> QuoteSendMaxAsync(string to, FeeChoice choice, CancellationToken ct = default)
    {
        var coins = await Node.GetCoinsAsync(Account.Address, ct);
        var (snap, err) = await ReadFeeSnapshotAsync(choice, ct);
        var mp = await CurrentMassPolicyAsync(ct);
        return FeeDecision.BuildQuote(choice, snap, (mode, rate) => TransferService.BuildSendMax(Account, coins, to, mode, rate, Settings.FeePolicy, mp), snapshotError: err);
    }

    public async Task<FeeQuote> QuoteAbsorbChangeAsync(string to, ChangeBlockedException blocked, FeeChoice choice, CancellationToken ct = default)
    {
        var coins = await Node.GetCoinsAsync(Account.Address, ct);
        var use = coins.Where(c => blocked.Inputs.Contains(c.Outpoint)).ToArray();
        if (use.Length != blocked.Inputs.Count) throw new TransferException("The coins of the blocked transfer changed; build the transfer again.");
        var (snap, err) = await ReadFeeSnapshotAsync(choice, ct);
        var mp = await CurrentMassPolicyAsync(ct);
        return FeeDecision.BuildQuote(choice, snap, (mode, rate) => TransferService.BuildSendMax(Account, use, to, mode, rate, Settings.FeePolicy, mp), snapshotError: err);
    }

    private ulong _highestDaaSeen;

    /// <summary>G3: a node may lag a little (load balancer, reconnect); only a regression larger than this blocks.</summary>
    public const ulong DaaRegressionTolerance = 600;

    /// <summary>G3: highest DAA score seen on the current node; reset whenever the node changes.</summary>
    internal ulong HighestDaaSeen => _highestDaaSeen;

    /// <summary>
    /// F4: the DAA score below which a node is certainly stale: both networks activated Toccata long ago
    /// (rusty-kaspa params: mainnet 474,165,565, testnet-10 467,579,632).
    /// </summary>
    internal static ulong StaleDaaFloor(WalletNetwork n) => n switch
    {
        WalletNetwork.Mainnet => 474_165_565,
        WalletNetwork.Testnet10 => 467_579_632,
        _ => 0,
    };

    /// <summary>F4: refuses to build against an unsynced node or one whose DAA score is stale (0, below the network floor,
    /// or lower than a score this session already saw).</summary>
    internal static void EnsureNodeFresh(NodeStatus st, WalletNetwork n, ulong highestSeen)
    {
        if (!st.IsSynced)
            throw new TransferException("The node is not synced yet, so fees and mass rules could be wrong. Wait until it is synced, or connect to another node.");
        if (st.VirtualDaaScore == 0 || st.VirtualDaaScore < StaleDaaFloor(n) || st.VirtualDaaScore + DaaRegressionTolerance < highestSeen)
            throw new TransferException($"The node's DAA score ({st.VirtualDaaScore}) is out of date" +
                (highestSeen > st.VirtualDaaScore ? $" (lower than {highestSeen} seen earlier)" : "") +
                ", so the transaction could be built with the wrong fee rules. Connect to an up-to-date node and try again.");
    }

    /// <summary>Settings mass policy plus the node's virtual DAA score (NKaspa Network.MassPolicyAt picks pre/post-Toccata rules).
    /// F4: the node must be synced with a fresh DAA score, otherwise building is blocked.</summary>
    private async Task<MassPolicy> CurrentMassPolicyAsync(CancellationToken ct)
    {
        NodeStatus st;
        try { st = await Node.GetStatusAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            WalletLog.Warn("Node status unavailable before build: " + ex.GetType().Name);
            throw new TransferException("Cannot read the node's sync status and DAA score, so the transaction was not built. Check the connection and try again.");
        }
        EnsureNodeFresh(st, Settings.Network, _highestDaaSeen);
        _highestDaaSeen = Math.Max(_highestDaaSeen, st.VirtualDaaScore);
        return Settings.MassPolicyFor(Settings.Network).WithDaaScore(st.VirtualDaaScore);
    }

    /// <summary>G2 "add the remainder to the payment": spends exactly the blocked plan's inputs with no change output,
    /// so the leftover goes to the recipient instead of being burned as fee.</summary>
    internal async Task<TransferPlan> PrepareAbsorbChangeAsync(string to, ChangeBlockedException blocked, FeeMode mode, CancellationToken ct = default)
    {
        var coins = await Node.GetCoinsAsync(Account.Address, ct);
        var use = coins.Where(c => blocked.Inputs.Contains(c.Outpoint)).ToArray();
        if (use.Length != blocked.Inputs.Count) throw new TransferException("The coins of the blocked transfer changed; build the transfer again.");
        double? rate = mode == FeeMode.NodeEstimate ? await Node.GetNormalFeeRateAsync(ct) : null;
        return TransferService.BuildSendMax(Account, use, to, mode, rate, Settings.FeePolicy, await CurrentMassPolicyAsync(ct));
    }

    /// <summary>N2: Send max — amount = spendable balance − fee, no change output. The CLI can pass an explicit rate.</summary>
    public async Task<TransferPlan> PrepareSendMaxAsync(string to, FeeMode mode, CancellationToken ct = default, double? feeRateSompiPerGram = null)
    {
        var coins = await Node.GetCoinsAsync(Account.Address, ct);
        double? rate = feeRateSompiPerGram ?? (mode == FeeMode.NodeEstimate ? await Node.GetNormalFeeRateAsync(ct) : null);
        return TransferService.BuildSendMax(Account, coins, to, mode, rate, Settings.FeePolicy, await CurrentMassPolicyAsync(ct));
    }

    public Task<NKaspa.RPC.RpcFeeEstimate> FeeEstimateAsync(CancellationToken ct = default) => Node.GetFeeEstimateAsync(ct);

    public Task<Rpc.NodeStatus> NodeStatusAsync(CancellationToken ct = default) => Node.GetStatusAsync(ct);

    public Task<NKaspa.Money> BalanceOfAsync(string address, CancellationToken ct = default) => Node.GetBalanceAsync(address, ct);

    public Task<WalletTxLookup> TransactionAsync(string txId, CancellationToken ct = default) => Node.GetTransactionAsync(txId, ct);

    /// <summary>Built-fee check (FeeDecision.CheckBuilt) is enforced by TransferService.BroadcastAsync before anything is submitted.</summary>
    public async Task<string> BroadcastAsync(TransferPlan plan, bool userConfirmed, CancellationToken ct = default, bool warningsAcknowledged = false,
        bool feeIncreaseAcknowledged = false)
    {
        var st = await Node.GetStatusAsync(ct);
        string id;
        try { id = await TransferService.BroadcastAsync(Node, plan, userConfirmed, ct, warningsAcknowledged, feeIncreaseAcknowledged); }
        catch (TransferStatusUnknownException ex)
        {
            // Track it anyway so Recheck can resolve Accepted/Dropped.
            Tracker.Add(ex.TransactionId, plan.To, plan.AmountSompi, plan.FeeSompi, plan.Transaction.Inputs.Select(i => i.PreviousOutpoint), plan.ChangeSompi > 0, st.VirtualDaaScore);
            try { Tracker.Save(HistoryPath); } catch (IOException e2) { WalletLog.Error("Could not save history", e2); }
            throw;
        }
        Tracker.Add(id, plan.To, plan.AmountSompi, plan.FeeSompi, plan.Transaction.Inputs.Select(i => i.PreviousOutpoint), plan.ChangeSompi > 0, st.VirtualDaaScore);
        try { Tracker.Save(HistoryPath); } catch (IOException ex) { WalletLog.Error("Could not save history", ex); }
        WalletLog.Info($"Broadcast tx {id}");
        return id;
    }

    public async ValueTask DisposeAsync()
    {
        Lock();
        if (_node != null) await _node.DisposeAsync();
    }
}
