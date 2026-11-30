using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Enums;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

public class PlatformDeliveryTrackingTests
{
    [Theory]
    [InlineData("[131026] Message undeliverable", "131026", "Message undeliverable")]
    [InlineData("plain text", null, "plain text")]
    [InlineData(null, null, null)]
    public void Split_reads_the_meta_code(string? raw, string? code, string? detail)
    {
        var (c, d) = DeliveryFailureReasons.Split(raw);
        Assert.Equal(code, c);
        Assert.Equal(detail, d);
    }

    [Fact]
    public void Failed_with_code_is_rejected_by_whatsapp_with_plain_reason()
    {
        var r = PlatformDeliveryTrackingService.Describe(MessageStatus.Failed, "[131050] user opted out", null, null);
        Assert.Equal("RejectedByWhatsApp", r.Stage);
        Assert.Equal("131050", r.Code);
        Assert.Contains("opted out", r.Reason);
    }

    [Fact]
    public void Failed_without_code_is_our_side_and_sent_waits_for_receipt()
    {
        Assert.Equal("FailedOnOurSide", PlatformDeliveryTrackingService.Describe(MessageStatus.Failed, "Customer opted out before retry", null, null).Stage);
        Assert.Equal("WaitingForReceipt", PlatformDeliveryTrackingService.Describe(MessageStatus.Sent, null, null, DateTime.UtcNow).Stage);
        Assert.Equal("OurQueue", PlatformDeliveryTrackingService.Describe(MessageStatus.Queued, null, null, null).Stage);
        Assert.Null(PlatformDeliveryTrackingService.Describe(MessageStatus.Read, null, null, null).Reason);
    }

    [Fact]
    public void Phone_is_masked()
        => Assert.Equal("+91••••••4521", DeliveryFailureReasons.MaskPhone("+919876544521"));
}
