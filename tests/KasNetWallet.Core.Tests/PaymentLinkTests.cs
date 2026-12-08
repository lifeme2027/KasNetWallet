using KasNetWallet.Core;

namespace KasNetWallet.Core.Tests;

public class PaymentLinkTests
{
    [Fact]
    public void AddressOnly() =>
        Assert.Equal(TestData.AbandonMainnet, PaymentLink.Format(TestData.AbandonMainnet));

    [Fact]
    public void AmountAndMessage()
    {
        var link = PaymentLink.Format(TestData.AbandonMainnet, "1.5", "coffee payment");
        Assert.Equal(TestData.AbandonMainnet + "?amount=1.5&message=coffee%20payment", link);
    }

    [Fact]
    public void TooManyDecimalsRejected() =>
        Assert.Throws<FormatException>(() => PaymentLink.Format(TestData.AbandonMainnet, "1.123456789"));
}
