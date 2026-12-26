using KasNetWallet.Core.Rpc;
using KasNetWallet.Core;
using KasNetWallet.Core.Transfer;

namespace KasNetWallet.WinForms;

/// <summary>Main view: header, address + copy, balance, send form, status bar.</summary>
internal sealed class MainForm : Form
{
    private readonly WalletManager _mgr;
    private readonly TextBox _address = new() { ReadOnly = true, Width = 620, Font = Theme.Mono };
    private readonly Label _balance = Theme.Label("-- KAS", Theme.Title);
    private readonly Label _utxos = Theme.Label("");
    private readonly TextBox _to = new() { Width = 620, Font = Theme.Mono };
    private readonly TextBox _amount = new() { Width = 200 };
    private readonly ComboBox _fee = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly Button _send = new() { Text = "Review & send…" };
    private readonly Button _sendMax = new() { Text = "Send max…", AutoSize = true };
    private readonly Button _refresh = new() { Text = "Refresh" };
    private readonly Button _connect = new() { Text = "Connect" };
    private readonly Button _lock = new() { Text = "Lock" };
    private readonly Button _signExternal = new() { Text = "签外部交易…" };
    private readonly ToolStripStatusLabel _status = new() { Text = "Not connected", Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _net = new();

    public MainForm(WalletManager mgr)
    {
        _mgr = mgr;
        Text = $"KasNet Wallet — {mgr.Settings.Network}"; StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(820, 480);
        _address.Text = mgr.Address;
        // Fee-mode fix: Auto = MinimumRelay while the network is idle; when busy, a full-mass quote and an explicit choice (FeeDecision).
        _fee.Items.AddRange(new object[] { FeeChoice.Auto, FeeChoice.MinimumRelay }); _fee.SelectedIndex = 0;
        _net.Text = $"{mgr.Settings.Network} | {mgr.Settings.EffectiveWrpcUrl}";

        var g = Theme.Grid(2);
        g.Controls.Add(Theme.Label("Receive address")); var copy = new Button { Text = "Copy" };
        var addrRow = new FlowLayoutPanel { AutoSize = true }; addrRow.Controls.Add(_address); addrRow.Controls.Add(copy); g.Controls.Add(addrRow);
        g.Controls.Add(Theme.Label("Balance")); var balRow = new FlowLayoutPanel { AutoSize = true }; balRow.Controls.Add(_balance); balRow.Controls.Add(_utxos); g.Controls.Add(balRow);
        g.Controls.Add(Theme.Label("Send to")); g.Controls.Add(_to);
        g.Controls.Add(Theme.Label("Amount (KAS)")); g.Controls.Add(_amount);
        g.Controls.Add(Theme.Label("Fee")); g.Controls.Add(_fee);
        var actions = new FlowLayoutPanel { AutoSize = true }; actions.Controls.AddRange(new Control[] { _send, _sendMax, _refresh, _connect, _lock, _signExternal });
        g.Controls.Add(new Label()); g.Controls.Add(actions);
        var strip = new StatusStrip(); strip.Items.Add(_status); strip.Items.Add(_net);
        Controls.Add(g); Controls.Add(strip);
        Theme.Apply(this); strip.BackColor = Theme.Panel; strip.ForeColor = Theme.Fore;

        copy.Click += (_, _) => { SecureClipboard.Set(_address.Text, mgr.Settings.ClipboardClearSeconds); SetStatus($"Address copied (clears in {mgr.Settings.ClipboardClearSeconds}s)."); };
        g.Controls.Add(Theme.Label("History (local)")); g.Controls.Add(_history);
        _idle.Tick += (_, _) => { if (_mgr.IsUnlocked && DateTime.UtcNow - _lastInput > TimeSpan.FromMinutes(_mgr.Settings.AutoLockMinutes)) DoLock("Auto-locked after inactivity."); };
        _idle.Start();
        KeyPreview = true; KeyDown += (_, _) => _lastInput = DateTime.UtcNow; MouseMove += (_, _) => _lastInput = DateTime.UtcNow;
        Application.AddMessageFilter(new InputFilter(() => _lastInput = DateTime.UtcNow));
        _connect.Click += async (_, _) => await ConnectAsync();
        _refresh.Click += async (_, _) => await RefreshAsync();
        _send.Click += async (_, _) => await SendAsync(max: false);
        _sendMax.Click += async (_, _) => await SendAsync(max: true);
        _lock.Click += (_, _) => DoLock("Locked. Restart to unlock.");
        _signExternal.Click += (_, _) => KaswareTxDialog.SignExternal(this, _mgr);
        Shown += async (_, _) => await ConnectAsync();
        FormClosed += async (_, _) => await _mgr.DisposeAsync();
    }

    private readonly ListBox _history = new() { Width = 640, Height = 120, AccessibleName = "Transaction history" };
    private readonly System.Windows.Forms.Timer _idle = new() { Interval = 15_000 };
    private DateTime _lastInput = DateTime.UtcNow;

    private void DoLock(string msg) { _mgr.Lock(); _send.Enabled = false; _sendMax.Enabled = false; _signExternal.Enabled = false; SetStatus(msg); }

    private sealed class InputFilter(Action touch) : IMessageFilter
    {
        public bool PreFilterMessage(ref Message m) { if (m.Msg is 0x0100 or 0x0200 or 0x0201) touch(); return false; }
    }

    private async Task UpdateHistoryAsync(CancellationToken ct)
    {
        var items = await _mgr.RecheckHistoryAsync(ct);
        _history.Items.Clear();
        foreach (var t in items.Reverse())
            _history.Items.Add($"{t.SubmittedAt:yyyy-MM-dd HH:mm} OUT {Kas.Format(t.AmountSompi)} KAS fee {Kas.Format(t.FeeSompi)}  {t.State} ({t.Confirmations} DAA)  {t.TxId}");
    }

    private void SetStatus(string s) => _status.Text = $"{DateTime.Now:HH:mm:ss}  {s}";

    private async Task Busy(Func<Task> work)
    {
        UseWaitCursor = true; Enabled = false;
        try { await work(); }
        catch (Exception ex) { SetStatus(NodeErrorText.Describe(ex, _mgr.Settings.EffectiveWrpcUrl)); }
        finally { UseWaitCursor = false; Enabled = true; _send.Enabled = _sendMax.Enabled = _signExternal.Enabled = _mgr.IsUnlocked; }
    }

    private Task ConnectAsync() => Busy(async () =>
    {
        SetStatus("Connecting…");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var st = await _mgr.ConnectAsync(cts.Token);
        var expected = _mgr.Settings.Network.ExpectedNodeNetworkId();
        SetStatus($"Connected: {st.ServerVersion} {st.NetworkId} synced={st.IsSynced} utxoindex={st.HasUtxoIndex}" +
                  (string.Equals(st.NetworkId, expected, StringComparison.OrdinalIgnoreCase) ? "" : $"  ⚠ expected {expected}"));
        await RefreshCore(cts.Token);
    });

    private Task RefreshAsync() => Busy(async () =>
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await RefreshCore(cts.Token);
    });

    private async Task RefreshCore(CancellationToken ct)
    {
        var (bal, n) = await _mgr.RefreshAsync(ct);
        _balance.Text = $"{Kas.Format(bal)} KAS"; _utxos.Text = $"({n} UTXO)";
        SetStatus($"Balance updated ({n} UTXO).");
        await UpdateHistoryAsync(ct);
    }

    private Task SendAsync(bool max) => Busy(async () =>
    {
        // L6: one timeout per RPC phase; time spent in modal dialogs does not count against the next node call.
        static CancellationTokenSource Rpc() => new(TimeSpan.FromSeconds(30));
        using var cts = Rpc();
        var choice = (FeeChoice)_fee.SelectedItem!;
        FeeQuote quote;
        if (max) quote = await _mgr.QuoteSendMaxAsync(_to.Text, choice, cts.Token);
        else
        {
            ulong sompi;
            try { sompi = Kas.ParseKas(_amount.Text); } catch (FormatException ex) { SetStatus(ex.Message); return; }
            try { quote = await _mgr.QuoteTransferAsync(_to.Text, sompi, choice, cts.Token); }
            catch (ChangeBlockedException cb)
            {
                // G2: offer the verified lower amount (Yes) or adding the remainder to the payment (No).
                var text = cb.Message + "\n\n" +
                    (cb.SuggestedAmountSompi is ulong s ? $"Yes = send {Kas.Format(s)} KAS instead\n" : "") +
                    (cb.SuggestedAmountSompi is null ? "OK" : "No") + " = add the remainder to the payment (recipient gets it, no change)\nCancel = edit the amount yourself (or use Send max)";
                var r = MessageBox.Show(this, text, "Change cannot be sent", cb.SuggestedAmountSompi is null ? MessageBoxButtons.OKCancel : MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning,
                    ChangeBlockedDialog.DefaultButton(cb.SuggestedAmountSompi is not null));
                if (r == DialogResult.Yes && cb.SuggestedAmountSompi is ulong lower)
                { _amount.Text = Kas.Format(lower); using var c2 = Rpc(); quote = await _mgr.QuoteTransferAsync(_to.Text, lower, choice, c2.Token); }
                else if (r == DialogResult.No || (r == DialogResult.OK && cb.SuggestedAmountSompi is null))
                { using var c2 = Rpc(); quote = await _mgr.QuoteAbsorbChangeAsync(_to.Text, cb, choice, c2.Token); }
                else { SetStatus("Send cancelled: change the amount or use Send max."); return; }
            }
            catch (TransferException te) when (te.FriendlyNotice is string notice)
            {
                // ≤ 0.02 KAS with change (FeeDecision.SmallPaymentWithChangeNotice).
                MessageBox.Show(this, notice, "Amount too small to send with change", MessageBoxButtons.OK, MessageBoxIcon.Information);
                SetStatus("Send cancelled: amount too small to send with change.");
                return;
            }
        }
        if (quote.Note is string note) SetStatus(note);
        FeePick pick;
        if (quote.RequiresChoice)
        {
            // First confirmation on a busy network: the full-mass estimate (rate × FeeMass) and the options.
            var r = MessageBox.Show(this, quote.Prompt(), "Network busy — choose the fee",
                quote.Layout == QuoteLayout.YesNoCancel ? MessageBoxButtons.YesNoCancel : MessageBoxButtons.OKCancel, MessageBoxIcon.Warning,
                quote.Layout == QuoteLayout.YesNoCancel ? MessageBoxDefaultButton.Button3 : MessageBoxDefaultButton.Button2);
            pick = quote.Choose(r switch { DialogResult.Yes => QuoteAnswer.Yes, DialogResult.No => QuoteAnswer.No, DialogResult.OK => QuoteAnswer.Ok, _ => QuoteAnswer.Cancel });
        }
        else pick = quote.Choose(QuoteAnswer.Ok);
        if (pick.Plan is not TransferPlan plan) { SetStatus(pick.StatusText); return; }
        // L2: the fallback note (estimate unavailable → minimum relay fee) is also shown in the confirmation itself.
        var answer = MessageBox.Show(this, (quote.Note is string n2 ? "NOTE: " + n2 + "\n\n" : "") + plan.Summary() + "\n\nBroadcast this transaction? This cannot be undone.",
            max ? "Confirm send max" : "Confirm send", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) { SetStatus("Send cancelled."); return; }
        var ack = false;
        if (plan.Warnings.Count > 0)
        {
            if (MessageBox.Show(this, string.Join("\n\n", plan.Warnings) + "\n\nI understand the fee shown above. Send anyway?",
                    "Fee warning", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            { SetStatus("Send cancelled (fee warning)."); return; }
            ack = true;
        }
        // Second confirmation: actual built fee (inputs − outputs, folded change included) against the confirmed fee.
        // The same check is enforced again inside TransferService.BroadcastAsync (L1); this only asks the question.
        var check = FeeDecision.CheckBuilt(plan, pick.ConfirmedFeeSompi);
        if (check.Outcome == BuiltFeeOutcome.Abort) { SetStatus(check.Message); return; }
        var feeAck = false;
        if (check.Outcome == BuiltFeeOutcome.Reconfirm)
        {
            if (MessageBox.Show(this, check.Message, "Fee changed", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            { SetStatus("Send cancelled (fee higher than confirmed)."); return; }
            feeAck = true;
        }
        using var send = Rpc();
        var id = await _mgr.BroadcastAsync(plan, userConfirmed: true, send.Token, warningsAcknowledged: ack, feeIncreaseAcknowledged: feeAck);
        SetStatus($"Submitted tx {id}");
        _amount.Clear();
        await RefreshCore(send.Token);
    });
}
