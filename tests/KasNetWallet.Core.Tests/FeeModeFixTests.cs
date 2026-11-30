using System.Reflection;
using KasNetWallet.Core;
using KasNetWallet.Core.Rpc;
using KasNetWallet.Core.Transfer;
using NKaspa;
using NKaspa.Policy;
using NKaspa.RPC;

namespace KasNetWallet.Core.Tests;

/// <summary>
/// Fee-mode fix (fee-mode-options.md 74db3b2c): idle → MinimumRelay; busy → full-mass quote + user choice (cheap queue labelled hard to
/// get into a block); second confirmation re-checks the built fee incl. folded change; ≤ 0.02 KAS with change → friendly notice. Offline only.
/// </summary>
public class FeeModeFixTests
{
    private const ulong Kas1 = Kas.SompiPerKas;
    private static HdAccount Tn() => HdAccount.FromMnemonic(TestData.AbandonMnemonic, WalletNetwork.Testnet10);
    private static MassPolicy Post => new() { ToccataActive = true };
    private static FeeSnapshot Snap(double? p, double[] n, double[]? l = null) => new(p, n, l ?? Array.Empty<double>());
    private static FeeSnapshot Idle => Snap(100, new[] { 100.0, 100.0 }, new[] { 100.0 });

    private static Func<FeeMode, double?, TransferPlan> Builder(HdAccount acc, Coin[] coins, ulong amount, List<(FeeMode, double?)>? calls = null) =>
        (m, r) => { calls?.Add((m, r)); return TransferService.Build(acc, coins, TestData.AbandonTestnet, amount, m, r, massPolicy: Post); };

    private static UtxoEntry[] Entries(TransferPlan p, Coin[] coins) =>
        p.Transaction.Inputs.Select(i => coins.Single(c => c.Outpoint.Equals(i.PreviousOutpoint)).Utxo).ToArray();

    // ---------- 1. idle → MinimumRelay ----------
    [Fact]
    public void Classify_AllBucketsAt100_IsIdle()
    {
        Assert.Equal(NetworkFeeState.Idle, FeeDecision.Classify(Idle));
        Assert.Equal(NetworkFeeState.Idle, FeeDecision.Classify(Snap(null, new[] { 100.0 })));
        Assert.Equal(NetworkFeeState.Idle, FeeDecision.Classify(Snap(99.2, new[] { 1.0 })));
    }

    [Theory]
    [InlineData(150.0, 100.0, 100.0, 100.0)] // priority up, normal/low still at the floor (PayableFeerate would still say 100)
    [InlineData(100.0, 100.0, 120.0, 100.0)] // a later normal bucket (WrpcWalletNode used to read only [0])
    [InlineData(100.0, 100.0, 100.0, 101.0)] // low bucket
    [InlineData(100.0, 100.4, 100.0, 100.0)] // just above the floor
    public void Classify_AnyBucketAbove100_IsBusy(double p, double n0, double n1, double l0) =>
        Assert.Equal(NetworkFeeState.Busy, FeeDecision.Classify(Snap(p, new[] { n0, n1 }, new[] { l0 })));

    [Fact]
    public void Classify_NoEstimate_IsUnknown()
    {
        Assert.Equal(NetworkFeeState.Unknown, FeeDecision.Classify(null));
        Assert.Equal(NetworkFeeState.Unknown, FeeDecision.Classify(Snap(null, Array.Empty<double>())));
    }

    [Fact]
    public void Quote_Idle_UsesMinimumRelayOnly_NoChoice()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var calls = new List<(FeeMode, double?)>();
        var q = FeeDecision.BuildQuote(FeeChoice.Auto, Idle, Builder(acc, coins, 20_000_000, calls));
        Assert.Equal(NetworkFeeState.Idle, q.State);
        Assert.False(q.RequiresChoice);
        Assert.Equal(QuoteLayout.None, q.Layout);
        Assert.Equal(new[] { (FeeMode.MinimumRelay, (double?)null) }, calls);
        var pick = q.Choose(QuoteAnswer.Ok);
        Assert.Equal(FeeOption.MinimumRelay, pick.Option);
        var p = Assert.IsType<TransferPlan>(pick.Plan);
        Assert.Equal(FeeMode.MinimumRelay, p.FeeMode);
        Assert.Equal(203_600UL, p.FeeSompi); // SendMinimumRelayFee: RelayMass 2036 × 100, storage not included
        Assert.Equal(MassCalculator.MinimumRelayFee(MassCalculator.Calculate(p.Transaction, Entries(p, coins))), p.FeeSompi);
        Assert.Equal(p.FeeSompi, pick.ConfirmedFeeSompi);
        Assert.Null(q.Note);
    }

    [Fact]
    public void Quote_ForcedMinimumRelay_IgnoresBusySnapshot()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var calls = new List<(FeeMode, double?)>();
        var q = FeeDecision.BuildQuote(FeeChoice.MinimumRelay, Snap(500, new[] { 500.0 }), Builder(acc, coins, 20_000_000, calls));
        Assert.False(q.RequiresChoice);
        Assert.Single(calls);
        Assert.Equal(FeeMode.MinimumRelay, calls[0].Item1);
    }

    [Fact]
    public void Quote_UnknownEstimate_FallsBackToMinimumRelay_WithNote()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var q = FeeDecision.BuildQuote(FeeChoice.Auto, null, Builder(acc, coins, 20_000_000), snapshotError: "TimeoutException");
        Assert.Equal(NetworkFeeState.Unknown, q.State);
        Assert.Equal(FeeMode.MinimumRelay, q.MinimumRelayPlan!.FeeMode);
        Assert.Contains("unavailable", q.Note);
        Assert.Contains("TimeoutException", q.Note);
    }

    // ---------- 2. busy → full-mass estimate + choice ----------
    [Fact]
    public void BusyRate_NormalFirst_Ceiling_ClampedToFloor()
    {
        Assert.Equal(151UL, FeeDecision.BusyRate(Snap(300, new[] { 150.2, 120 })));
        Assert.Equal(300UL, FeeDecision.BusyRate(Snap(300, Array.Empty<double>())));
        Assert.Equal(100UL, FeeDecision.BusyRate(Snap(null, new[] { 3.0 })));
        Assert.Equal(100UL, FeeDecision.BusyRate(Snap(null, new[] { double.NaN })));
    }

    [Fact]
    public void FullMass_FeeIsRateTimesFullMass_IncludingStorage()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var p = TransferService.Build(acc, coins, TestData.AbandonTestnet, 20_000_000, FeeMode.FullMass, 150, massPolicy: Post);
        var mass = MassCalculator.Calculate(p.Transaction, Entries(p, coins));
        Assert.Equal(FeeMode.FullMass, p.FeeMode);
        Assert.Equal(150UL, p.FeeRate);
        Assert.Equal(mass.FeeMass, p.FeeMass);
        Assert.True(mass.FeeMass > MassCalculator.RelayMass(mass)); // storage-driven
        Assert.Equal(checked(mass.FeeMass * 150UL), p.FeeSompi);
        Assert.Equal(p.FeeSompi, p.ExpectedFeeSompi);
        Assert.Equal(8_085_750UL, p.FeeSompi); // r3 Q2: 0.2 KAS @150 → 0.0808575
        Assert.Equal(p.InputSompi, p.AmountSompi + p.FeeSompi + p.ChangeSompi);
    }

    [Fact]
    public void Quote_Busy_ShowsFullMassEstimate_AndCheapQueueLabelled_RequiresChoice()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var q = FeeDecision.BuildQuote(FeeChoice.Auto, Snap(200, new[] { 150.0 }, new[] { 100.0 }), Builder(acc, coins, 20_000_000));
        Assert.Equal(NetworkFeeState.Busy, q.State);
        Assert.True(q.RequiresChoice);
        Assert.Equal(150UL, q.BusyRate);
        Assert.Equal(QuoteLayout.YesNoCancel, q.Layout);
        Assert.Equal(8_085_750UL, q.EstimatedFullMassFeeSompi);
        Assert.Equal(FeeMode.FullMass, q.FullMassPlan!.FeeMode);
        Assert.Equal(FeeMode.NodeEstimate, q.CheapQueuePlan!.FeeMode);
        Assert.Equal(2_036UL * 150, q.CheapQueuePlan.FeeSompi); // RelayMass × rate
        var text = q.Prompt();
        Assert.Contains("0.08085750 KAS", text);
        Assert.Contains("HARD TO GET INTO A BLOCK", text);
        Assert.Contains("wait", text);
        Assert.Contains("larger amount", text);
        Assert.Contains("Yes = pay the full-mass fee", text);
        Assert.Contains("No = cheap queue", text);
    }

    [Fact]
    public void Quote_Busy_Choose_MapsAnswers_CancelMeansWait()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var q = FeeDecision.BuildQuote(FeeChoice.Auto, Snap(150, new[] { 150.0 }), Builder(acc, coins, 20_000_000));
        var yes = q.Choose(QuoteAnswer.Yes);
        Assert.Equal(FeeOption.PayFullMass, yes.Option);
        Assert.Same(q.FullMassPlan, yes.Plan);
        Assert.Equal(q.EstimatedFullMassFeeSompi, yes.ConfirmedFeeSompi);
        var no = q.Choose(QuoteAnswer.No);
        Assert.Equal(FeeOption.CheapQueue, no.Option);
        Assert.Same(q.CheapQueuePlan, no.Plan);
        foreach (var a in new[] { QuoteAnswer.Cancel, QuoteAnswer.Ok })
        {
            var w = q.Choose(a);
            Assert.Equal(FeeOption.Wait, w.Option);
            Assert.Null(w.Plan);
        }
    }

    [Fact]
    public void Quote_Busy_0_0201_FullMassUnbuildable_OffersCheapQueueOrWait()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var q = FeeDecision.BuildQuote(FeeChoice.Auto, Snap(150, new[] { 150.0 }), Builder(acc, coins, 2_010_000));
        Assert.Null(q.FullMassPlan);
        Assert.NotNull(q.FullMassError);
        Assert.NotNull(q.CheapQueuePlan);
        Assert.Equal(QuoteLayout.OkCancel, q.Layout);
        Assert.Contains("cannot be built", q.Prompt());
        Assert.Contains("OK = cheap queue (hard to get into a block)", q.Prompt());
        Assert.Equal(FeeOption.CheapQueue, q.Choose(QuoteAnswer.Ok).Option);
        Assert.Equal(FeeOption.Wait, q.Choose(QuoteAnswer.Cancel).Option);
    }

    [Fact]
    public void Quote_Busy_BothFail_Throws()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var ex = Assert.Throws<TransferException>(() => FeeDecision.BuildQuote(FeeChoice.Auto, Snap(150, new[] { 150.0 }), Builder(acc, coins, 2_000_000)));
        Assert.NotNull(ex.FriendlyNotice);
    }

    // ---------- 3. second confirmation: actual built fee incl. folded change ----------
    [Fact]
    public void CheckBuilt_FoldedChange_AboveConfirmedEstimate_Reconfirms()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        // 1 KAS → 0.965 KAS at 1000 sompi/gram (full mass): the change is folded into the fee.
        var q = FeeDecision.BuildQuote(FeeChoice.Auto, Snap(1000, new[] { 1000.0 }), Builder(acc, coins, 96_500_000));
        var pick = q.Choose(QuoteAnswer.Yes);
        var plan = pick.Plan!;
        Assert.Equal(0UL, plan.ChangeSompi);
        Assert.True(plan.FoldedChangeSompi > 0);
        Assert.True(plan.FeeSompi > pick.ConfirmedFeeSompi);
        Assert.Equal(plan.ExpectedFeeSompi + plan.FoldedChangeSompi, plan.FeeSompi);
        Assert.Contains("you will be asked again", q.Prompt());
        var check = FeeDecision.CheckBuilt(plan, pick.ConfirmedFeeSompi);
        Assert.Equal(BuiltFeeOutcome.Reconfirm, check.Outcome);
        Assert.Equal(plan.InputSompi - plan.AmountSompi, check.ActualFeeSompi); // inputs − outputs, folded change included
        Assert.Contains(Kas.Format(plan.FoldedChangeSompi), check.Message);
        Assert.Contains("change added to the fee", check.Message);
        Assert.DoesNotContain("NKaspa", check.Message); // D27: one folded figure only (the wallet's own)
    }

    [Fact]
    public void CheckBuilt_SameOrLowerFee_Ok_WithinTolerance()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var p = TransferService.Build(acc, coins, TestData.AbandonTestnet, 20_000_000, FeeMode.FullMass, 150, massPolicy: Post);
        Assert.Equal(BuiltFeeOutcome.Ok, FeeDecision.CheckBuilt(p, p.FeeSompi).Outcome);
        Assert.Equal(BuiltFeeOutcome.Ok, FeeDecision.CheckBuilt(p, p.FeeSompi * 2).Outcome);
        var tol = FeeDecision.Tolerance(p.FeeSompi - 80_000); // 1 % of the confirmed fee
        Assert.Equal(BuiltFeeOutcome.Ok, FeeDecision.CheckBuilt(p, p.FeeSompi - 80_000).Outcome);
        Assert.True(tol >= 80_000);
        Assert.Equal(BuiltFeeOutcome.Reconfirm, FeeDecision.CheckBuilt(p, p.FeeSompi / 2).Outcome);
        Assert.Equal(1_000UL, FeeDecision.Tolerance(50_000));
    }

    [Fact]
    public void CheckBuilt_AlreadyBroadcast_Aborts()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var p = TransferService.Build(acc, coins, TestData.AbandonTestnet, 20_000_000, massPolicy: Post);
        p.Broadcast = true;
        Assert.Equal(BuiltFeeOutcome.Abort, FeeDecision.CheckBuilt(p, p.FeeSompi).Outcome);
    }

    [Fact]
    public void CheckBuilt_FeeNotMatchingInputsMinusOutputs_Aborts()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var p = TransferService.Build(acc, coins, TestData.AbandonTestnet, 20_000_000, massPolicy: Post);
        var forged = new TransferPlan(p.Transaction, p.Network, p.From, p.To, p.AmountSompi, p.FeeSompi - 1, p.ChangeSompi, p.InputSompi, p.InputCount,
            p.Mass, 0, p.Warnings, false, 0, 1, p.ExpectedFeeSompi);
        Assert.Equal(BuiltFeeOutcome.Abort, FeeDecision.CheckBuilt(forged, forged.FeeSompi).Outcome);
    }

    // ---------- 4. ≤ 0.02 KAS with change ----------
    [Theory]
    [InlineData(2_000_000UL, true, true)]
    [InlineData(1_000_000UL, true, true)]
    [InlineData(2_010_000UL, true, false)]
    [InlineData(2_000_000UL, false, false)]
    public void SmallPaymentNotice_OnlyAtOrBelow0_02WithChange(ulong amount, bool hasChange, bool expected) =>
        Assert.Equal(expected, FeeDecision.SmallPaymentWithChangeNotice(amount, hasChange) is not null);

    [Theory]
    [InlineData(2_000_000UL, FeeMode.MinimumRelay, null)]
    [InlineData(2_000_000UL, FeeMode.FullMass, 100.0)]
    [InlineData(2_000_000UL, FeeMode.NodeEstimate, 150.0)]
    public void Build_AtOrBelow0_02_WithChange_FriendlyNotice(ulong amount, FeeMode mode, double? rate)
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var ex = Assert.Throws<TransferException>(() => TransferService.Build(acc, coins, TestData.AbandonTestnet, amount, mode, rate, massPolicy: Post));
        Assert.NotNull(ex.FriendlyNotice);
        Assert.StartsWith(ex.FriendlyNotice, ex.Message);
        Assert.Contains("about 1 KAS or more", ex.FriendlyNotice); // conditional wording, no unconditional "0.0201 builds"
        Assert.Contains("Send max", ex.FriendlyNotice);
        Assert.Contains("Details: Amount too small", ex.Message);
    }

    [Fact]
    public void Build_0_0201_MinimumRelay_Builds_FullMass_DoesNot()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var p = TransferService.Build(acc, coins, TestData.AbandonTestnet, 2_010_000, FeeMode.MinimumRelay, massPolicy: Post);
        Assert.Equal(203_600UL, p.FeeSompi);
        Assert.True(p.ChangeSompi > 0);
        Assert.Equal(497_738UL, p.FeeMass); // storage mass, measured by 测试1 (boundary.log)
        var ex = Assert.Throws<TransferException>(() => TransferService.Build(acc, coins, TestData.AbandonTestnet, 2_010_000, FeeMode.FullMass, 100, massPolicy: Post));
        Assert.Null(ex.FriendlyNotice); // above 0.02: the normal storage-mass message
        var f = TransferService.Build(acc, coins, TestData.AbandonTestnet, 2_050_000, FeeMode.FullMass, 100, massPolicy: Post);
        Assert.True(f.FeeSompi > 49_000_000 && f.FeeSompi <= 50_000_000); // ≈ 0.5 KAS at 100 sompi/gram (500,000 gram limit)
    }

    [Fact]
    public void Build_0_02_WithoutRemainder_NoFriendlyNotice()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, 2_000_000, 7) };
        var ex = Assert.Throws<TransferException>(() => TransferService.Build(acc, coins, TestData.AbandonTestnet, 2_000_000, massPolicy: Post));
        Assert.Null(ex.FriendlyNotice);
        Assert.Contains("balance", ex.Message);
    }

    // ---------- M1 (review r1): only the payment-storage failure is rephrased ----------
    [Fact]
    public void M1_0_05Input_Pay0_02_KeepsChangeBlockedOptions()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, 5_000_000, 7) };
        var ex = Assert.Throws<ChangeBlockedException>(() => TransferService.Build(acc, coins, TestData.AbandonTestnet, 2_000_000, massPolicy: Post));
        Assert.Null(ex.FriendlyNotice);
        Assert.StartsWith("Blocked:", ex.Message);
        Assert.Contains("add the remainder to the payment", ex.Message);
        Assert.Equal(coins.Select(c => c.Outpoint), ex.Inputs); // "add remainder" spends exactly these
    }

    [Fact]
    public void M1_0_05Input_Pay0_0201_ChangeBlocked()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, 5_000_000, 7) };
        var ex = Assert.Throws<ChangeBlockedException>(() => TransferService.Build(acc, coins, TestData.AbandonTestnet, 2_010_000, massPolicy: Post));
        Assert.Null(ex.FriendlyNotice);
    }

    [Theory]
    [InlineData(FeeMode.MinimumRelay, null)]
    [InlineData(FeeMode.FullMass, 100.0)]
    [InlineData(FeeMode.NodeEstimate, 150.0)]
    public void M1_0_15Input_Pay0_0201_PlainStorageMessage_NoNotice(FeeMode mode, double? rate)
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, 15_000_000, 7) };
        var ex = Assert.Throws<TransferException>(() => TransferService.Build(acc, coins, TestData.AbandonTestnet, 2_010_000, mode, rate, massPolicy: Post));
        Assert.IsNotType<ChangeBlockedException>(ex);
        Assert.Null(ex.FriendlyNotice);
        Assert.Contains("Amount too small", ex.Message);
        Assert.Contains("storage mass", ex.Message);
        Assert.Contains("Send at least about", ex.Message);
        // This path is the unwrapped storage-mass error (amount 0.0201 > 0.02, no FriendlyNotice).
        // The wrapped "Details: Amount too small" form is asserted in Build_AtOrBelow0_02_WithChange_FriendlyNotice.
        Assert.DoesNotContain("Details:", ex.Message);
    }

    [Fact]
    public void M1_0_03Input_Pay0_02_FullMass_InsufficientBalanceStays()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, 3_000_000, 7) };
        var ex = Assert.Throws<TransferException>(() => TransferService.Build(acc, coins, TestData.AbandonTestnet, 2_000_000, FeeMode.FullMass, 100, massPolicy: Post));
        Assert.Null(ex.FriendlyNotice);
        Assert.Contains("exceeds your balance", ex.Message);
        // Busy quote: the full-mass reason is the balance, not "too small to send with change".
        var q = FeeDecision.BuildQuote(FeeChoice.Auto, Snap(150, new[] { 150.0 }), Builder(acc, coins, 2_000_000));
        Assert.Contains("exceeds your balance", q.FullMassError);
        Assert.DoesNotContain("too small to send with change", q.Prompt());
    }

    [Fact]
    public void M1_BelowDustMinimum_MessageUnchanged()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var ex = Assert.Throws<TransferException>(() => TransferService.Build(acc, coins, TestData.AbandonTestnet, 1_500_000, massPolicy: Post));
        Assert.Null(ex.FriendlyNotice);
        Assert.StartsWith("Amount below minimum", ex.Message);
    }

    // ---------- L3 / L4 / L7 ----------
    [Fact]
    public void Classify_Exact100Idle_101Busy_NullPriorityBusy()
    {
        Assert.Equal(NetworkFeeState.Idle, FeeDecision.Classify(Snap(100, new[] { 100.0 }, new[] { 100.0 })));
        Assert.Equal(NetworkFeeState.Busy, FeeDecision.Classify(Snap(100, new[] { 101.0 }, new[] { 100.0 })));
        Assert.Equal(NetworkFeeState.Busy, FeeDecision.Classify(Snap(null, new[] { 101.0 })));
        Assert.Equal(101UL, FeeDecision.BusyRate(Snap(null, new[] { 101.0 })));
    }

    [Theory]
    [InlineData(double.NaN, 100.0)]
    [InlineData(double.PositiveInfinity, 100.0)]
    [InlineData(100.0, double.NegativeInfinity)]
    public void Classify_NonFiniteRate_IsUnknown_AndQuoteSaysSo(double p, double n)
    {
        var s = Snap(p, new[] { n });
        Assert.Equal(NetworkFeeState.Unknown, FeeDecision.Classify(s));
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var q = FeeDecision.BuildQuote(FeeChoice.Auto, s, Builder(acc, coins, 20_000_000));
        Assert.Equal(FeeMode.MinimumRelay, q.MinimumRelayPlan!.FeeMode);
        Assert.Contains("invalid rate", q.Note);
    }

    [Fact]
    public void Prompt_OnlyPriorityBusy_NamesTheTiers()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var q = FeeDecision.BuildQuote(FeeChoice.Auto, Snap(150, new[] { 100.0 }, new[] { 100.0 }), Builder(acc, coins, 20_000_000));
        Assert.True(q.RequiresChoice);
        Assert.Equal(100UL, q.BusyRate);
        var text = q.Prompt();
        Assert.Contains("priority 150, normal [100], low [100]", text);
        Assert.Contains("use 100 sompi/gram (normal tier)", text);
    }

    [Fact]
    public void CheckBuilt_ToleranceExactBoundary()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var p = TransferService.Build(acc, coins, TestData.AbandonTestnet, 20_000_000, massPolicy: Post);
        Assert.Equal(203_600UL, p.FeeSompi);
        const ulong exactConfirmed = 201_585;          // confirmed + Tolerance(confirmed) == actual (exact threshold)
        const ulong thresholdPlusOneConfirmed = 201_584; // confirmed + Tolerance(confirmed) + 1 == actual
        Assert.Equal(2_015UL, FeeDecision.Tolerance(exactConfirmed));
        Assert.Equal(2_015UL, FeeDecision.Tolerance(thresholdPlusOneConfirmed));
        Assert.Equal(p.FeeSompi, exactConfirmed + FeeDecision.Tolerance(exactConfirmed));
        Assert.Equal(p.FeeSompi, thresholdPlusOneConfirmed + FeeDecision.Tolerance(thresholdPlusOneConfirmed) + 1);
        Assert.Equal(BuiltFeeOutcome.Ok, FeeDecision.CheckBuilt(p, exactConfirmed).Outcome);
        Assert.Equal(BuiltFeeOutcome.Reconfirm, FeeDecision.CheckBuilt(p, thresholdPlusOneConfirmed).Outcome);
    }

    [Fact]
    public void QuotedFee_MinimumRelayIsBuiltFee_BusyModesAreEstimate()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var q = FeeDecision.BuildQuote(FeeChoice.Auto, Snap(1000, new[] { 1000.0 }), Builder(acc, coins, 96_500_000));
        Assert.Equal(q.FullMassPlan!.ExpectedFeeSompi, q.FullMassPlan.QuotedFeeSompi);
        var idle = TransferService.Build(acc, coins, TestData.AbandonTestnet, 99_000_000, massPolicy: Post);
        Assert.True(idle.FoldedChangeSompi > 0); // idle folding is covered by the G2 warning, confirmed in the summary
        Assert.Equal(idle.FeeSompi, idle.QuotedFeeSompi);
        Assert.Equal(BuiltFeeOutcome.Ok, FeeDecision.CheckBuilt(idle, idle.QuotedFeeSompi).Outcome);
    }

    // Idle MinimumRelay: folded change is already in the summary fee, so CheckBuilt stays Ok
    // (no FeeReconfirmRequiredException). The existing G2 fold warning still blocks broadcast
    // until warningsAcknowledged is set (D35).
    [Fact]
    public async Task Broadcast_IdleFoldedChange_UsesExistingFoldWarning_NotFeeReconfirm()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var plan = TransferService.Build(acc, coins, TestData.AbandonTestnet, 99_000_000, massPolicy: Post);
        Assert.Equal(FeeMode.MinimumRelay, plan.FeeMode);
        Assert.True(plan.FoldedChangeSompi > TransferService.FoldToleranceSompi);
        Assert.Equal(plan.FeeSompi, plan.QuotedFeeSompi);
        Assert.Equal(BuiltFeeOutcome.Ok, FeeDecision.CheckBuilt(plan, plan.QuotedFeeSompi).Outcome);
        Assert.Contains(plan.Warnings, w => w.Contains("ADDED TO THE FEE", StringComparison.Ordinal));

        var node = new TransferTests.FakeNode("testnet-10");
        var denied = await Assert.ThrowsAsync<TransferException>(
            () => TransferService.BroadcastAsync(node, plan, true, warningsAcknowledged: false, feeIncreaseAcknowledged: true));
        Assert.IsNotType<FeeReconfirmRequiredException>(denied);
        Assert.Contains("fee warnings that must be acknowledged", denied.Message);
        Assert.Equal(0, node.Submitted);
        Assert.False(plan.Broadcast);

        await TransferService.BroadcastAsync(node, plan, true, warningsAcknowledged: true, feeIncreaseAcknowledged: false);
        Assert.Equal(1, node.Submitted);
        Assert.True(plan.Broadcast);
    }

    // ---------- L1: broadcast enforces the built-fee check (not only the UI) ----------
    [Fact]
    public async Task Broadcast_FeeAboveQuote_RequiresFeeAck_EvenWithoutUi()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var plan = TransferService.Build(acc, coins, TestData.AbandonTestnet, 96_500_000, FeeMode.FullMass, 1000, massPolicy: Post);
        var node = new TransferTests.FakeNode("testnet-10");
        var ex = await Assert.ThrowsAsync<FeeReconfirmRequiredException>(() => TransferService.BroadcastAsync(node, plan, true, warningsAcknowledged: true));
        Assert.Equal(BuiltFeeOutcome.Reconfirm, ex.Check.Outcome);
        Assert.Equal(0, node.Submitted);
        Assert.False(plan.Broadcast);
        await TransferService.BroadcastAsync(node, plan, true, warningsAcknowledged: true, feeIncreaseAcknowledged: true);
        Assert.Equal(1, node.Submitted);
    }

    [Fact]
    public async Task Broadcast_InconsistentFee_Refused_ViaWalletManagerToo()
    {
        using var acc = Tn();
        var coins = new[] { TestData.FakeCoin(acc.Address, Kas1, 7) };
        var p = TransferService.Build(acc, coins, TestData.AbandonTestnet, 20_000_000, massPolicy: Post);
        var forged = new TransferPlan(p.Transaction, p.Network, p.From, p.To, p.AmountSompi, p.FeeSompi - 1, p.ChangeSompi, p.InputSompi, p.InputCount,
            p.Mass, 0, Array.Empty<string>(), false, 0, 1, p.ExpectedFeeSompi);
        var node = new TransferTests.FakeNode("testnet-10");
        var e1 = await Assert.ThrowsAsync<TransferException>(() => TransferService.BroadcastAsync(node, forged, true, feeIncreaseAcknowledged: true));
        Assert.Contains("does not match", e1.Message);
        var dir = Directory.CreateTempSubdirectory("kw-feefix").FullName;
        try
        {
            await using var mgr = new WalletManager(dir, new WalletSettings { Network = WalletNetwork.Testnet10 }, KasNetWallet.Core.Keystore.KdfParameters.TestOnly);
            mgr.UseNode(node);
            var e2 = await Assert.ThrowsAsync<TransferException>(() => mgr.BroadcastAsync(forged, true, feeIncreaseAcknowledged: true));
            Assert.Contains("does not match", e2.Message);
        }
        finally { Directory.Delete(dir, true); }
        Assert.Equal(0, node.Submitted);
    }

    [Fact]
    public async Task WalletManager_Quote_EstimateThrows_FallsBackToMinimumRelay_WithNote()
    {
        var dir = Directory.CreateTempSubdirectory("kw-feefix").FullName;
        try
        {
            await using var mgr = new WalletManager(dir, new WalletSettings { Network = WalletNetwork.Testnet10 }, KasNetWallet.Core.Keystore.KdfParameters.TestOnly);
            mgr.CreateOrImport(TestData.AbandonMnemonic, "correct horse battery");
            mgr.Unlock("correct horse battery");
            var coin = TestData.FakeCoin(TestData.AbandonTestnet, Kas1, 7);
            mgr.UseNode(new QuoteNode(coin, null, throwEstimate: true));
            var q = await mgr.QuoteTransferAsync(TestData.AbandonTestnet, 20_000_000, FeeChoice.Auto);
            Assert.Equal(NetworkFeeState.Unknown, q.State);
            Assert.Equal(FeeMode.MinimumRelay, q.MinimumRelayPlan!.FeeMode);
            Assert.Contains("IOException", q.Note);
            mgr.UseNode(new QuoteNode(coin, Snap(null, new[] { 150.0 }), throwEstimate: false));
            var busy = await mgr.QuoteTransferAsync(TestData.AbandonTestnet, 20_000_000, FeeChoice.Auto);
            Assert.True(busy.RequiresChoice);
            Assert.Equal(8_085_750UL, busy.EstimatedFullMassFeeSompi);
            var forced = await mgr.QuoteTransferAsync(TestData.AbandonTestnet, 20_000_000, FeeChoice.MinimumRelay);
            Assert.False(forced.RequiresChoice);
        }
        finally { Directory.Delete(dir, true); }
    }

    private sealed class QuoteNode(Coin coin, FeeSnapshot? snap, bool throwEstimate) : IWalletNode
    {
        public Task<NodeStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(new NodeStatus("fake", "testnet-10", true, true, 500_000_000));
        public Task<Money> GetBalanceAsync(string address, CancellationToken ct = default) => Task.FromResult(coin.Amount);
        public Task<IReadOnlyList<Coin>> GetCoinsAsync(string address, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Coin>>(new[] { coin });
        public Task<double?> GetNormalFeeRateAsync(CancellationToken ct = default) => Task.FromResult<double?>(snap?.Normal.FirstOrDefault());
        public Task<FeeSnapshot?> GetFeeSnapshotAsync(CancellationToken ct = default) => throwEstimate ? throw new IOException("estimate down") : Task.FromResult(snap);
        public Task<string> SubmitAsync(Transaction tx, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // ---------- node: all buckets ----------
    [Fact]
    public async Task WrpcWalletNode_Snapshot_ReadsAllBuckets()
    {
        var est = new RpcFeeEstimate(new RpcFeeBucket(180, 1), new[] { new RpcFeeBucket(100, 10), new RpcFeeBucket(100, 20) }, new[] { new RpcFeeBucket(100, 60) });
        await using var node = WrpcWalletNode.FromClient(FeeRpc.Create(est));
        var s = await ((IWalletNode)node).GetFeeSnapshotAsync();
        Assert.NotNull(s);
        Assert.Equal(180, s!.Priority);
        Assert.Equal(new[] { 100.0, 100.0 }, s.Normal);
        Assert.Equal(new[] { 100.0 }, s.Low);
        Assert.Equal(NetworkFeeState.Busy, FeeDecision.Classify(s)); // NormalBuckets[0] alone would have said idle
        Assert.Equal(100.0, await node.GetNormalFeeRateAsync());
        await using var empty = WrpcWalletNode.FromClient(FeeRpc.Create(new RpcFeeEstimate(null, Array.Empty<RpcFeeBucket>(), Array.Empty<RpcFeeBucket>())));
        Assert.Null(await empty.GetFeeSnapshotAsync());
    }

    [Fact]
    public async Task IWalletNode_DefaultSnapshot_UsesNormalRate()
    {
        IWalletNode n = new NormalOnlyNode(130);
        var s = await n.GetFeeSnapshotAsync();
        Assert.Equal(new[] { 130.0 }, s!.Normal);
        Assert.Equal(NetworkFeeState.Busy, FeeDecision.Classify(s));
        Assert.Null(await ((IWalletNode)new NormalOnlyNode(null)).GetFeeSnapshotAsync());
    }

    [Fact]
    public async Task ResilientWalletNode_ForwardsSnapshot()
    {
        var est = new RpcFeeEstimate(null, new[] { new RpcFeeBucket(100, 10) }, new[] { new RpcFeeBucket(100, 60) });
        await using var r = new ResilientWalletNode(_ => Task.FromResult<IWalletNode>(WrpcWalletNode.FromClient(FeeRpc.Create(est))));
        var s = await r.GetFeeSnapshotAsync();
        Assert.Equal(NetworkFeeState.Idle, FeeDecision.Classify(s));
    }

    private sealed class NormalOnlyNode(double? rate) : IWalletNode
    {
        public Task<NodeStatus> GetStatusAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Money> GetBalanceAsync(string address, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Coin>> GetCoinsAsync(string address, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<double?> GetNormalFeeRateAsync(CancellationToken ct = default) => Task.FromResult(rate);
        public Task<string> SubmitAsync(Transaction tx, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>IKaspaRpcClient that only answers GetFeeEstimateAsync (DispatchProxy; no network).</summary>
    public class FeeRpc : DispatchProxy
    {
        private RpcFeeEstimate? _est;
        public static IKaspaRpcClient Create(RpcFeeEstimate est)
        {
            var p = Create<IKaspaRpcClient, FeeRpc>();
            ((FeeRpc)(object)p)._est = est;
            return p;
        }
        protected override object? Invoke(MethodInfo? m, object?[]? args) =>
            m?.Name == nameof(IKaspaRpcClient.GetFeeEstimateAsync) ? Task.FromResult(_est!)
            : m?.Name == "DisposeAsync" ? ValueTask.CompletedTask
            : m?.Name == "Dispose" ? null
            : throw new NotSupportedException(m?.Name);
    }
}
