using System.Text;

namespace KasNetWallet.Core;

/// <summary>
/// A self-payment whose payload is the TuweIssue content hash.
/// TuweIssue accepts a confirmed transaction from this address when the payload contains that hash.
/// The text matches TuweFile <c>TUWE1:</c>.
/// </summary>
public static class AnchorPayload
{
    public const string Prefix = "TUWE1:";

    /// <summary>
    /// Self-payment large enough for this wallet's mass cap.
    /// TuweIssue only checks that the payload contains the hash and the address is involved.
    /// </summary>
    public static ulong PaySompiFor(MassPolicy policy, WalletNetwork network)
    {
        var floor = 2 * (1_000_000_000_000UL / Math.Max(1UL, policy.EffectiveCap(network.ToNKaspa())));
        var padded = floor + Math.Max(1UL, floor / 20);
        return Math.Max(padded, 2_100_000UL);
    }

    public static string Text(string contentHash)
    {
        var hash = (contentHash ?? "").Trim().ToLowerInvariant();
        if (hash.Length != 64 || hash.Any(c => !Uri.IsHexDigit(c)))
            throw new FormatException("Content hash must be 64 hexadecimal characters.");
        return Prefix + hash;
    }

    public static byte[] Bytes(string contentHash) => Encoding.UTF8.GetBytes(Text(contentHash));
}
