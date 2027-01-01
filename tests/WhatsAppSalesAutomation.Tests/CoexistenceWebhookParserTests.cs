using Microsoft.Extensions.Logging.Abstractions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Infrastructure.WhatsApp;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>Coexistence (number also on the WhatsApp Business app): echoes of messages typed on the phone and the shared chat history are read as synced messages.</summary>
public class CoexistenceWebhookParserTests
{
    private static WhatsAppWebhookParseResult Parse(string payload) => new WhatsAppWebhookParser(NullLogger<WhatsAppWebhookParser>.Instance).Parse(payload);

    [Fact]
    public void Message_echo_is_an_outbound_synced_message_routed_by_phone_number_id()
    {
        var p = Parse("""{"entry":[{"id":"w1","changes":[{"field":"smb_message_echoes","value":{"metadata":{"phone_number_id":"p1"},"message_echoes":[{"from":"919800000000","to":"919800000001","id":"E1","timestamp":"1793071801","type":"text","text":{"body":"Hello from the phone"}}]}}]}]}""");

        Assert.Equal("p1", p.PhoneNumberId);
        var m = Assert.Single(p.SyncedMessages!);
        Assert.True(m.FromBusiness);
        Assert.False(m.IsHistory);
        Assert.Equal("919800000001", m.CustomerPhone);
        Assert.Equal("Hello from the phone", m.TextBody);
    }

    [Fact]
    public void History_thread_tells_customer_and_business_messages_apart()
    {
        var p = Parse("""{"entry":[{"id":"w1","changes":[{"field":"history","value":{"metadata":{"phone_number_id":"p1"},"history":[{"metadata":{"phase":0,"chunk_order":1,"progress":50},"threads":[{"id":"919800000001","messages":[{"from":"919800000001","id":"H1","timestamp":"1793071700","type":"text","text":{"body":"Price?"}},{"from":"919800000000","id":"H2","timestamp":"1793071750","type":"text","text":{"body":"500"}}]}]}]}}]}]}""");

        Assert.Equal(2, p.SyncedMessages!.Count);
        Assert.All(p.SyncedMessages, m => Assert.True(m.IsHistory));
        Assert.False(p.SyncedMessages[0].FromBusiness);
        Assert.True(p.SyncedMessages[1].FromBusiness);
    }
}
