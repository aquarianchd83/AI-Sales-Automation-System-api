using Microsoft.Extensions.Logging.Abstractions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Notifications;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Entities.Tenancy;
using WhatsAppSalesAutomation.Domain.Enums;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>Messages the platform sends from its own number (notices, test sends) show up in Delivery Tracking and follow the delivery webhook.</summary>
public sealed class PlatformNoticeTrackingTests : IDisposable
{
    private readonly IdentityHarness _h = new();
    private readonly Guid _tenant = Guid.NewGuid();

    public PlatformNoticeTrackingTests()
    {
        _h.Db.Tenants.Add(new Tenant { Id = _tenant, Name = "Acme Traders", Slug = "acme", Status = TenantStatus.Active });
        _h.Db.SaveChanges();
    }

    public void Dispose() => _h.Dispose();

    private PlatformMessageLog Log() => new(_h.Db, _h.Clock, NullLogger<PlatformMessageLog>.Instance);

    private PlatformDeliveryTrackingService Tracking() => new(_h.Db);

    [Fact]
    public async Task A_notice_is_listed_and_follows_the_delivery_receipts()
    {
        await Log().RecordAsync("+919820098200", _tenant, "billing_alert", "Low credits\n\nTop up soon", new DeliveryResult(true, MessageId: "wamid.n1"));

        var q = new DeliveryTrackingQuery(null, null, null, null, null, null, Source: "platform");
        var page = await Tracking().ListAsync(q, default);
        var row = Assert.Single(page.Items);
        Assert.Equal("Acme Traders", row.TenantName);
        Assert.Equal("billing_alert", row.TemplateName);
        Assert.Equal("Sent", row.Status);
        Assert.Equal("Platform", row.Source);

        var conversations = new PlatformConversationService(_h.Db, _h.Users, new FakePlatformWhatsApp(), _h.Clock, NullLogger<PlatformConversationService>.Instance);
        await conversations.RecordWebhookAsync(new WhatsAppWebhookParseResult(
            Array.Empty<InboundWhatsAppMessage>(),
            new[] { new WhatsAppStatusUpdate("wamid.n1", "delivered", _h.Clock.UtcNow) }, "111"));

        var summary = await Tracking().SummaryAsync(q, default);
        Assert.Equal(1, summary.Total);
        Assert.Equal(1, summary.Delivered);

        // Campaign view does not mix them in.
        Assert.Empty((await Tracking().ListAsync(new DeliveryTrackingQuery(null, null, null, null, null, null), default)).Items);
    }

    [Fact]
    public async Task A_test_message_is_listed_only_on_the_test_tab_for_its_own_tenant_and_stays_out_of_the_chat()
    {
        await Log().RecordAsync("+919820098200", null, "billing_alert", "real notice", new DeliveryResult(true, MessageId: "wamid.real"));
        await Log().RecordTestAsync("+919820098200", _tenant, "hello_world", "Test message", new DeliveryResult(true, MessageId: "wamid.t1"), "Tenant test (WhatsApp Settings)");

        var test = await Tracking().ListAsync(new DeliveryTrackingQuery(null, null, null, null, null, null, Source: "test"), default);
        var row = Assert.Single(test.Items);
        Assert.Equal("Acme Traders", row.TenantName);
        Assert.Equal("Test", row.Source);
        Assert.Equal("Tenant test (WhatsApp Settings)", row.SentBy);

        var notices = await Tracking().ListAsync(new DeliveryTrackingQuery(null, null, null, null, null, null, Source: "platform"), default);
        Assert.Equal("billing_alert", Assert.Single(notices.Items).TemplateName);

        var forTenant = await Tracking().ListAsync(new DeliveryTrackingQuery(_tenant, null, null, null, null, null, Source: "test"), default);
        Assert.Single(forTenant.Items);
        Assert.Equal(1, (await Tracking().SummaryAsync(new DeliveryTrackingQuery(null, null, null, null, null, null, Source: "test"), default)).Total);

        var conversations = new PlatformConversationService(_h.Db, _h.Users, new FakePlatformWhatsApp(), _h.Clock, NullLogger<PlatformConversationService>.Instance);
        var chat = Assert.Single(await conversations.ListAsync(null));
        var detail = await conversations.GetAsync(chat.Id, null, 50);
        Assert.Equal("real notice", Assert.Single(detail.Messages).Body);
    }

    [Fact]
    public async Task A_failed_notice_says_why_and_a_skipped_one_is_not_recorded()
    {
        await Log().RecordAsync("+919820098200", _tenant, "billing_alert", "x", new DeliveryResult(false, "[131026] Message undeliverable"));
        await Log().RecordAsync("+919820098201", _tenant, "billing_alert", "x", new DeliveryResult(false, "not configured", Skipped: true));

        var page = await Tracking().ListAsync(new DeliveryTrackingQuery(null, null, "failed", null, null, null, Source: "platform"), default);
        var row = Assert.Single(page.Items);
        Assert.Equal("RejectedByWhatsApp", row.Stage);
        Assert.Equal("131026", row.ProviderCode);
    }

    [Fact]
    public void Recipient_not_in_the_allowed_list_is_explained_as_a_test_mode_limit_not_a_locked_account()
    {
        var reason = DeliveryFailureReasons.Explain("131030");
        Assert.Contains("allowed recipients", reason);
        Assert.DoesNotContain("locked", reason);
    }

    [Fact]
    public void Window_closed_text_is_explained_as_131047()
    {
        var r = PlatformDeliveryTrackingService.DescribePlatform(MessageStatus.Failed, "The 24-hour window had closed, so WhatsApp did not deliver the free text.", "wamid.x");
        Assert.Equal("131047", r.Code);
    }

    [Theory]
    [InlineData("[131005] Access denied")]
    [InlineData("(#131005) Access denied")]
    public void Both_meta_error_formats_are_recognised_even_without_a_message_id(string error)
    {
        var r = PlatformDeliveryTrackingService.DescribePlatform(MessageStatus.Failed, error, null);
        Assert.Equal("RejectedByWhatsApp", r.Stage);
        Assert.Equal("131005", r.Code);
    }

    [Fact]
    public async Task A_notice_history_shows_each_receipt_with_its_time()
    {
        await Log().RecordAsync("+919820098200", _tenant, "billing_alert", "Low credits", new DeliveryResult(true, MessageId: "wamid.h1"));
        var id = Assert.Single((await Tracking().ListAsync(new DeliveryTrackingQuery(null, null, null, null, null, null, Source: "platform"), default)).Items).Id;

        var conversations = new PlatformConversationService(_h.Db, _h.Users, new FakePlatformWhatsApp(), _h.Clock, NullLogger<PlatformConversationService>.Instance);
        var deliveredAt = new DateTime(2026, 11, 30, 16, 12, 11, DateTimeKind.Utc);
        var readAt = deliveredAt.AddMinutes(3);
        await conversations.RecordWebhookAsync(new WhatsAppWebhookParseResult(Array.Empty<InboundWhatsAppMessage>(),
            new[] { new WhatsAppStatusUpdate("wamid.h1", "delivered", deliveredAt), new WhatsAppStatusUpdate("wamid.h1", "read", readAt) }, "111"));

        var history = await Tracking().HistoryAsync(id, platform: true, default);
        Assert.NotNull(history);
        Assert.Equal(new[] { "Queued", "Sent", "Delivered", "Read" }, history!.Events.Select(e => e.Step).ToArray());
        Assert.Equal(deliveredAt, history.Events.Single(e => e.Step == "Delivered").AtUtc);
        Assert.Equal(readAt, history.Events.Single(e => e.Step == "Read").AtUtc);

        Assert.Null(await Tracking().HistoryAsync(Guid.NewGuid(), platform: true, default));
    }

    [Fact]
    public async Task A_late_delivered_receipt_keeps_its_own_time_and_does_not_lower_the_status()
    {
        await Log().RecordAsync("+919820098200", _tenant, "billing_alert", "Low credits", new DeliveryResult(true, MessageId: "wamid.h2"));
        var id = Assert.Single((await Tracking().ListAsync(new DeliveryTrackingQuery(null, null, null, null, null, null, Source: "platform"), default)).Items).Id;

        var conversations = new PlatformConversationService(_h.Db, _h.Users, new FakePlatformWhatsApp(), _h.Clock, NullLogger<PlatformConversationService>.Instance);
        var deliveredAt = new DateTime(2026, 11, 30, 16, 12, 11, DateTimeKind.Utc);
        var readAt = deliveredAt.AddMinutes(3);
        // Read arrives first, the delayed delivered receipt after it.
        await conversations.RecordWebhookAsync(new WhatsAppWebhookParseResult(Array.Empty<InboundWhatsAppMessage>(),
            new[] { new WhatsAppStatusUpdate("wamid.h2", "read", readAt) }, "111"));
        await conversations.RecordWebhookAsync(new WhatsAppWebhookParseResult(Array.Empty<InboundWhatsAppMessage>(),
            new[] { new WhatsAppStatusUpdate("wamid.h2", "delivered", deliveredAt) }, "111"));

        var history = await Tracking().HistoryAsync(id, platform: true, default);
        Assert.Equal("Read", history!.Status);
        Assert.Equal(deliveredAt, history.Events.Single(e => e.Step == "Delivered").AtUtc);
        Assert.Equal(readAt, history.Events.Single(e => e.Step == "Read").AtUtc);
    }
}
