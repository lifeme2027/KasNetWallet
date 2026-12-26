using KasNetWallet.Core;
using KasNetWallet.Core.Kasware;

namespace KasNetWallet.WinForms;

/// <summary>Yes/No confirmation for an external signature or broadcast. The default button is No.</summary>
public static class KaswareTxDialog
{
    public static bool Confirm(IWin32Window? owner, KaswareConfirmSummary summary)
    {
        var title = summary.Broadcast ? "确认广播" : "确认签名";
        var text = summary.Text + "\n选「是」才继续。直接回车是拒绝。";
        return MessageBox.Show(owner, text, title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    /// <summary>Pastes an external transaction and signs it. The message box still defaults to 拒绝. This action does not broadcast.</summary>
    public static void SignExternal(IWin32Window owner, WalletManager wallet)
    {
        if (!wallet.IsUnlocked)
        {
            MessageBox.Show(owner, "钱包已锁定。", "签外部交易", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var form = new Form
        {
            Text = "签外部交易",
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            Width = 720,
            Height = 480,
        };
        var box = new TextBox { Multiline = true, ScrollBars = ScrollBars.Both, Dock = DockStyle.Fill, Font = Theme.Mono, AcceptsReturn = true };
        var sign = new Button { Text = "签名" };
        var close = new Button { Text = "关闭", DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        buttons.Controls.Add(close);
        buttons.Controls.Add(sign);
        form.Controls.Add(box);
        form.Controls.Add(buttons);
        form.CancelButton = close;
        form.AcceptButton = null;
        Theme.Apply(form);
        sign.Click += (_, _) =>
        {
            try
            {
                var json = wallet.SignPskt(box.Text, summary => Confirm(form, summary));
                using var document = System.Text.Json.JsonDocument.Parse(json);
                var id = document.RootElement.TryGetProperty("id", out var property) ? property.GetString() : "";
                MessageBox.Show(form, "已签名，未广播。\n交易号 " + id, "签外部交易", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(form, ex.Message, "签外部交易", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        form.ShowDialog(owner);
    }
}
