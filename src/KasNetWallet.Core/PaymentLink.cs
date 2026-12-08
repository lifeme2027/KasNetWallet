namespace KasNetWallet.Core;

/// <summary>kaspa: payment request. Amount is KAS, checked to at most 8 decimals.</summary>
public static class PaymentLink
{
    public static string Format(string address, string? amountKas = null, string? message = null)
    {
        if (string.IsNullOrWhiteSpace(address)) throw new ArgumentException("Address is required.");
        var link = address.Trim();
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(amountKas))
        {
            Transfer.Kas.ParseKas(amountKas);
            query.Add("amount=" + Uri.EscapeDataString(amountKas.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(message))
            query.Add("message=" + Uri.EscapeDataString(message));
        return query.Count == 0 ? link : link + "?" + string.Join("&", query);
    }
}
