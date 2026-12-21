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
    public void Split_also_reads_a_code_in_metas_own_wording()
    {
        var (c, d) = DeliveryFailureReasons.Split("(#131037) WhatsApp provided number needs display name approval before message can be sent.");
        Assert.Equal("131037", c);
        Assert.StartsWith("WhatsApp provided number", d);
    }

    [Fact]
    public void Display_name_not_approved_is_explained_and_unknown_codes_have_no_explanation()
    {
        var explained = DeliveryFailureReasons.ExplainRaw("(#131037) WhatsApp provided number needs display name approval before message can be sent.");
        Assert.Contains("display name", explained);
        Assert.Null(DeliveryFailureReasons.ExplainRaw("(#999999) something new"));
        Assert.Null(DeliveryFailureReasons.ExplainRaw("Request to WhatsApp API failed: timeout"));
        Assert.Null(DeliveryFailureReasons.ExplainRaw(null));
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

    [Fact]
    public void History_lists_the_steps_in_time_order_and_ends_a_failure_in_red()
    {
        var t0 = new DateTime(2026, 11, 30, 16, 0, 0, DateTimeKind.Utc);
        var ok = PlatformDeliveryTrackingService.BuildHistory(MessageStatus.Read, t0, t0.AddSeconds(2), null, t0.AddMinutes(2), null, null);
        // Delivered time was never stored for this message, so it is shown at the read time rather than left out.
        Assert.Equal(new[] { "Queued", "Sent", "Delivered", "Read" }, ok.Events.Select(e => e.Step).ToArray());
        Assert.All(ok.Events, e => Assert.Equal(DateTimeKind.Utc, e.AtUtc.Kind));

        var failed = PlatformDeliveryTrackingService.BuildHistory(MessageStatus.Failed, t0, null, null, null, t0.AddSeconds(5), "Cannot reach this customer");
        Assert.Equal(new[] { "Queued", "Failed" }, failed.Events.Select(e => e.Step).ToArray());
        Assert.True(failed.Events[1].IsFailure);
        Assert.Equal("Cannot reach this customer", failed.Events[1].Note);
    }
}
