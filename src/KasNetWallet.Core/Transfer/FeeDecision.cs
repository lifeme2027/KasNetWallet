namespace KasNetWallet.Core.Transfer;

/// <summary>Node fee-rate buckets in sompi/gram (NKaspa RpcFeeEstimate: PriorityBucket, NormalBuckets, LowBuckets).</summary>
public sealed record FeeSnapshot(double? Priority, IReadOnlyList<double> Normal, IReadOnlyList<double> Low)
{
    public bool IsEmpty => Priority is null && Normal.Count == 0 && Low.Count == 0;
}

public enum NetworkFeeState
{
    /// <summary>Every reported bucket is at the 100 sompi/gram floor: MinimumRelay is accepted and mined.</summary>
    Idle,
    /// <summary>At least one bucket is above the floor: show the full-mass fee and let the user choose.</summary>
    Busy,
    /// <summary>No usable estimate (forced MinimumRelay, node reported nothing or a non-finite rate, or the read failed): current behaviour, MinimumRelay.</summary>
    Unknown,
}

/// <summary>What the user picked in the fee drop-down.</summary>
public enum FeeChoice
{
    /// <summary>Default. Idle → MinimumRelay; busy → full-mass quote and an explicit choice.</summary>
    Auto,
    /// <summary>Always pay the admission floor (cheapest; can be slow or evicted when the network is busy).</summary>
    MinimumRelay,
}

/// <summary>Buttons for the busy-network dialog (mapped to MessageBoxButtons by the UI).</summary>
public enum QuoteLayout { None, YesNoCancel, OkCancel }

public enum QuoteAnswer { Yes, No, Ok, Cancel }

public enum FeeOption
{
    /// <summary>Idle/unknown network: the single MinimumRelay plan.</summary>
    MinimumRelay,
    /// <summary>Busy: pay rate × full mass (option C).</summary>
    PayFullMass,
    /// <summary>Busy: RelayMass × rate, labelled hard to get into a block (option B).</summary>
    CheapQueue,
    /// <summary>Busy: do not send now (wait for an idle network or send a larger amount).</summary>
    Wait,
}

public sealed record FeePick(FeeOption Option, TransferPlan? Plan, ulong ConfirmedFeeSompi, string StatusText);

/// <summary>
/// Fee quote for one send (fee-mode-options.md §统一口径 / §3). Idle: one MinimumRelay plan, no extra dialog.
/// Busy: the full-mass plan (estimated fee = FeeMass × rate) and the cheap-queue plan; the user must pick one or wait.
/// </summary>
public sealed class FeeQuote
{
    internal FeeQuote(NetworkFeeState state, ulong busyRate, TransferPlan? minimumRelay, TransferPlan? fullMass, string? fullMassError,
        TransferPlan? cheapQueue, string? cheapQueueError, string? note, FeeSnapshot? snapshot = null)
    {
        Snapshot = snapshot; State = state; BusyRate = busyRate; MinimumRelayPlan = minimumRelay; FullMassPlan = fullMass; FullMassError = fullMassError;
        CheapQueuePlan = cheapQueue; CheapQueueError = cheapQueueError; Note = note;
    }

    public NetworkFeeState State { get; }
    /// <summary>Node buckets the decision was based on (null when not read).</summary>
    public FeeSnapshot? Snapshot { get; }
    /// <summary>Rate used for the busy options (sompi/gram, ≥ floor); 0 when not busy.</summary>
    public ulong BusyRate { get; }
    public TransferPlan? MinimumRelayPlan { get; }
    public TransferPlan? FullMassPlan { get; }
    public string? FullMassError { get; }
    public TransferPlan? CheapQueuePlan { get; }
    public string? CheapQueueError { get; }
    /// <summary>Optional status note (e.g. "fee estimate unavailable").</summary>
    public string? Note { get; }

    /// <summary>Estimated fee shown before the user confirms: rate × FeeMass of the full-mass build (storage mass included).</summary>
    public ulong? EstimatedFullMassFeeSompi => FullMassPlan?.ExpectedFeeSompi;

    public bool RequiresChoice => State == NetworkFeeState.Busy;

    public QuoteLayout Layout => !RequiresChoice ? QuoteLayout.None
        : FullMassPlan is not null && CheapQueuePlan is not null ? QuoteLayout.YesNoCancel : QuoteLayout.OkCancel;

    public string Prompt()
    {
        if (!RequiresChoice) return "";
        // L3: name the tiers, so "priority busy, normal still 100" does not read as "estimate 100 = busy".
        var s = "The network is busy: node fee estimates " + FeeDecision.DescribeTiers(Snapshot) + " sompi/gram (idle = all 100). " +
                $"The options below use {BusyRate} sompi/gram (normal tier). Nodes rank transactions by fee ÷ full mass (storage mass included).\n\n";
        if (FullMassPlan is { } f)
            s += $"Estimated fee to queue at {BusyRate} sompi/gram: {Kas.Format(f.ExpectedFeeSompi)} KAS (full mass {f.FeeMass} grams × {BusyRate}) " +
                 $"for {Kas.Format(f.AmountSompi)} KAS.\n" +
                 (f.FeeSompi > f.ExpectedFeeSompi + FeeDecision.Tolerance(f.ExpectedFeeSompi)
                     ? $"Note: the built transaction pays {Kas.Format(f.FeeSompi)} KAS" + (f.FoldedChangeSompi > 0 ? $" ({Kas.Format(f.FoldedChangeSompi)} KAS of change added to the fee)" : "") +
                       " — you will be asked again before it is sent.\n"
                     : "");
        else
            s += "A full-mass fee cannot be built for this payment: " + FullMassError + "\n";
        if (CheapQueuePlan is { } c)
            s += $"Cheap queue: {Kas.Format(c.ExpectedFeeSompi)} KAS (relay mass only). When the network is busy this is very HARD TO GET INTO A BLOCK and may be dropped.\n";
        s += "\nOptions: pay the fee, wait until the network is idle, or send a larger amount (small payments carry a large storage-mass fee).\n\n";
        s += Layout switch
        {
            QuoteLayout.YesNoCancel => "Yes = pay the full-mass fee\nNo = cheap queue (hard to get into a block)\nCancel = wait / change the amount",
            _ when FullMassPlan is not null => "OK = pay the full-mass fee\nCancel = wait / change the amount",
            _ => "OK = cheap queue (hard to get into a block)\nCancel = wait / change the amount",
        };
        return s;
    }

    /// <summary>Maps the dialog answer to the plan to send and the fee the user confirmed. Anything unexpected means Wait.</summary>
    public FeePick Choose(QuoteAnswer answer)
    {
        if (!RequiresChoice)
            return MinimumRelayPlan is { } p ? new FeePick(FeeOption.MinimumRelay, p, p.QuotedFeeSompi, "") : Wait();
        return (Layout, answer) switch
        {
            (QuoteLayout.YesNoCancel, QuoteAnswer.Yes) => Pick(FeeOption.PayFullMass, FullMassPlan!),
            (QuoteLayout.YesNoCancel, QuoteAnswer.No) => Pick(FeeOption.CheapQueue, CheapQueuePlan!),
            (QuoteLayout.OkCancel, QuoteAnswer.Ok) when FullMassPlan is not null => Pick(FeeOption.PayFullMass, FullMassPlan),
            (QuoteLayout.OkCancel, QuoteAnswer.Ok) when CheapQueuePlan is not null => Pick(FeeOption.CheapQueue, CheapQueuePlan),
            _ => Wait(),
        };
    }

    private static FeePick Pick(FeeOption o, TransferPlan p) => new(o, p, p.QuotedFeeSompi, "");
    private static FeePick Wait() => new(FeeOption.Wait, null, 0, "Send cancelled: waiting for a less busy network, or change the amount.");
}

public enum BuiltFeeOutcome { Ok, Reconfirm, Abort }

public sealed record BuiltFeeCheck(BuiltFeeOutcome Outcome, ulong ActualFeeSompi, ulong ConfirmedFeeSompi, string Message);

/// <summary>Fee-mode decisions, kept out of the UI so they are unit-tested. MainForm only wires dialogs to these.</summary>
public static class FeeDecision
{
    /// <summary>NKaspa minimum relay rate after Toccata (sompi/gram); "idle" means every bucket is at this floor.</summary>
    public const ulong FloorRate = 100;

    /// <summary>0.02 KAS: with change, payments at or below this never build (tiny output storage mass ≈ 10^12 / 2·10^6 = 500,000 = block limit).</summary>
    public const ulong SmallPaymentWithChangeLimitSompi = 2_000_000;

    /// <summary>Smallest amount measured to build with change at MinimumRelay (1 KAS input, NKaspa 0.1.12-alpha): 0.0201 KAS.</summary>
    public const ulong SmallestMeasuredWithChangeSompi = 2_010_000;

    /// <summary>Above this the actual fee differs "materially" from the confirmed one: max(1,000 sompi, 1 %).</summary>
    public static ulong Tolerance(ulong confirmedFeeSompi) => Math.Max(TransferService.FoldToleranceSompi, confirmedFeeSompi / 100);

    /// <summary>"priority X, normal [a, b], low [c]" for dialogs.</summary>
    public static string DescribeTiers(FeeSnapshot? s)
    {
        if (s is null) return "(none)";
        static string F(double r) => r.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        return "priority " + (s.Priority is double p ? F(p) : "–") + ", normal [" + string.Join(", ", s.Normal.Select(F)) + "], low [" + string.Join(", ", s.Low.Select(F)) + "]";
    }

    /// <summary>True when any reported rate is NaN or ±Infinity (L4: such a snapshot is Unknown, never Idle).</summary>
    public static bool HasNonFinite(FeeSnapshot s) =>
        (s.Priority is double p && !double.IsFinite(p)) || s.Normal.Any(r => !double.IsFinite(r)) || s.Low.Any(r => !double.IsFinite(r));

    /// <summary>Idle only when every reported bucket (priority, normal, low) is at or below the floor (ceil(rate) ≤ 100).
    /// Empty or containing a non-finite rate → Unknown.</summary>
    public static NetworkFeeState Classify(FeeSnapshot? s, ulong floor = FloorRate)
    {
        if (s is null || s.IsEmpty || HasNonFinite(s)) return NetworkFeeState.Unknown;
        static bool Above(double r, ulong f) => Math.Ceiling(r) > f;
        if (s.Priority is double p && Above(p, floor)) return NetworkFeeState.Busy;
        if (s.Normal.Any(r => Above(r, floor)) || s.Low.Any(r => Above(r, floor))) return NetworkFeeState.Busy;
        return NetworkFeeState.Idle;
    }

    /// <summary>Rate for the busy options: normal bucket [0] (as before, WrpcWalletNode), else priority, else the highest low bucket; never below the floor.</summary>
    public static ulong BusyRate(FeeSnapshot s, ulong floor = FloorRate)
    {
        double? r = s.Normal.Count > 0 ? s.Normal[0] : s.Priority ?? (s.Low.Count > 0 ? s.Low.Max() : null);
        if (r is not double d || !double.IsFinite(d) || d <= 0) return floor;
        return Math.Max(floor, (ulong)Math.Min(1e12, Math.Ceiling(d)));
    }

    /// <summary>Friendly text for a payment ≤ 0.02 KAS that leaves change, else null.</summary>
    public static string? SmallPaymentWithChangeNotice(ulong amountSompi, bool hasChange)
    {
        if (amountSompi > SmallPaymentWithChangeLimitSompi || !hasChange) return null;
        // M1: no promise that 0.0201 builds — it depends on the input size (e.g. 0.15 KAS input still fails) and the fee mode.
        return $"{Kas.Format(amountSompi)} KAS is too small to send with change. Kaspa's storage-mass rule (KIP-9) makes a payment of 0.02 KAS or less " +
               "plus a change output too heavy for a block, so it can never be built — whatever the fee. " +
               "Send a larger amount or combine several small payments into one. How much larger depends on your coins: " +
               $"from a single UTXO of about 1 KAS or more, {Kas.Format(SmallestMeasuredWithChangeSompi)} KAS can build with the minimum fee on an idle network; " +
               "with smaller UTXOs, or with a full-mass fee on a busy network, more is needed. To pay without change, use Send max.";
    }

    /// <summary>
    /// Builds the quote. <paramref name="build"/> builds one plan for (mode, node rate). MinimumRelay choice or unknown/idle network:
    /// one MinimumRelay build (exceptions propagate, as before). Busy: full-mass and cheap-queue builds; a failed option is reported in
    /// the quote; when both fail the cheap-queue exception is rethrown (it carries ChangeBlocked alternatives, like the old NodeEstimate path).
    /// </summary>
    public static FeeQuote BuildQuote(FeeChoice choice, FeeSnapshot? snapshot, Func<FeeMode, double?, TransferPlan> build, ulong floor = FloorRate, string? snapshotError = null)
    {
        var state = choice == FeeChoice.MinimumRelay ? NetworkFeeState.Unknown : Classify(snapshot, floor);
        if (state != NetworkFeeState.Busy)
        {
            var reason = snapshotError ?? (snapshot is not null && !snapshot.IsEmpty && HasNonFinite(snapshot) ? "invalid rate " + DescribeTiers(snapshot) : null);
            var note = choice == FeeChoice.Auto && state == NetworkFeeState.Unknown
                ? "Node fee estimate unavailable" + (reason is null ? "" : $" ({reason})") + "; using the minimum relay fee — it may be slow if the network is busy."
                : null;
            return new FeeQuote(state, 0, build(FeeMode.MinimumRelay, null), null, null, null, null, note);
        }
        var rate = BusyRate(snapshot!, floor);
        TransferPlan? full = null, cheap = null;
        string? fullErr = null;
        TransferException? cheapEx = null;
        try { full = build(FeeMode.FullMass, rate); } catch (TransferException ex) { fullErr = ex.Message; }
        try { cheap = build(FeeMode.NodeEstimate, rate); } catch (TransferException ex) { cheapEx = ex; }
        if (full is null && cheap is null) throw cheapEx!;
        return new FeeQuote(state, rate, null, full, fullErr, cheap, cheapEx?.Message, null, snapshot);
    }

    /// <summary>
    /// Second confirmation, right before broadcast: re-derive the actual fee from the built transaction (inputs − outputs, so any change
    /// folded into the fee is included) and compare it with what the user confirmed. The folded amount shown is the wallet's own
    /// measure (actual − expected, D22/G2); NKaspa's ChangeFoldedIntoFee is not used (D27).
    /// Higher by more than <see cref="Tolerance"/> → Reconfirm; inconsistent or already broadcast → Abort.
    /// </summary>
    public static BuiltFeeCheck CheckBuilt(TransferPlan plan, ulong confirmedFeeSompi)
    {
        ulong outSum = 0;
        foreach (var o in plan.Transaction.Outputs) outSum = checked(outSum + o.Value.Sompi);
        if (plan.Broadcast)
            return new BuiltFeeCheck(BuiltFeeOutcome.Abort, plan.FeeSompi, confirmedFeeSompi, "Not sent: this transaction was already broadcast.");
        if (outSum > plan.InputSompi || plan.InputSompi - outSum != plan.FeeSompi)
            return new BuiltFeeCheck(BuiltFeeOutcome.Abort, plan.FeeSompi, confirmedFeeSompi,
                "Not sent: the built transaction's fee does not match its inputs and outputs. Build the transfer again.");
        var actual = plan.InputSompi - outSum;
        if (actual > confirmedFeeSompi + Tolerance(confirmedFeeSompi))
            return new BuiltFeeCheck(BuiltFeeOutcome.Reconfirm, actual, confirmedFeeSompi,
                $"The built transaction pays {Kas.Format(actual)} KAS in fee, more than the {Kas.Format(confirmedFeeSompi)} KAS you confirmed" +
                (plan.FoldedChangeSompi > 0 ? $" — it includes {Kas.Format(plan.FoldedChangeSompi)} KAS of change added to the fee (paid to miners, not returned)" : "") +
                ".\n\nSend with this fee?");
        return new BuiltFeeCheck(BuiltFeeOutcome.Ok, actual, confirmedFeeSompi, "");
    }
}
