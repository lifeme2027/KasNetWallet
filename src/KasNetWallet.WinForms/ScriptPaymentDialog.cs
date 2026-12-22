using KasNetWallet.Core.Transfer;

namespace KasNetWallet.WinForms;

/// <summary>The existing Yes/No confirmation. The default button is No.</summary>
public static class ScriptPaymentDialog
{
    public static bool Confirm(IWin32Window? owner, ScriptPaymentSummary summary)
    {
        return MessageBox.Show(owner, summary.Text + "\n\nBroadcast this transaction? This cannot be undone.",
            "Confirm script payment", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }
}
