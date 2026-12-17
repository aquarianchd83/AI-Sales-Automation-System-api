using System.Net;
using WhatsAppSalesAutomation.Infrastructure.WhatsApp;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>An account must be subscribed to the app before Meta sends delivery receipts: check with GET first, subscribe with POST only when needed.</summary>
public sealed class WhatsAppWebhookSubscriptionTests
{
    private sealed class FakeMeta : HttpMessageHandler
    {
        public List<string> Calls { get; } = new();
        public string ListReply { get; set; } = "{\"data\":[]}";
        public HttpStatusCode PostStatus { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(request.Method.Method);
            return Task.FromResult(request.Method == HttpMethod.Get
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ListReply) }
                : new HttpResponseMessage(PostStatus) { Content = new StringContent("{\"success\":true}") });
        }
    }

    private static readonly Uri Root = new("https://graph.facebook.com/v19.0/");
    private const string Listed = "{\"data\":[{\"whatsapp_business_api_data\":{\"id\":\"111\",\"name\":\"Mine\"}},{\"whatsapp_business_api_data\":{\"id\":\"222\",\"name\":\"Meta\"}}]}";

    [Fact]
    public async Task An_account_already_on_the_app_is_left_alone()
    {
        var meta = new FakeMeta { ListReply = Listed };
        var outcome = await WhatsAppWebhookSubscription.EnsureAsync(new HttpClient(meta), Root, "WABA", "tok", "111", default);
        Assert.Equal(WhatsAppWebhookSubscription.Outcome.AlreadySubscribed, outcome);
        Assert.Equal(new[] { "GET" }, meta.Calls);
    }

    [Fact]
    public async Task An_account_missing_the_app_is_subscribed_after_the_check()
    {
        var meta = new FakeMeta { ListReply = "{\"data\":[{\"whatsapp_business_api_data\":{\"id\":\"222\"}}]}" };
        var outcome = await WhatsAppWebhookSubscription.EnsureAsync(new HttpClient(meta), Root, "WABA", "tok", "111", default);
        Assert.Equal(WhatsAppWebhookSubscription.Outcome.Subscribed, outcome);
        Assert.Equal(new[] { "GET", "POST" }, meta.Calls);
    }

    [Fact]
    public async Task Without_a_known_app_id_the_account_is_just_subscribed_and_a_refusal_is_reported()
    {
        var meta = new FakeMeta { PostStatus = HttpStatusCode.BadRequest };
        var outcome = await WhatsAppWebhookSubscription.EnsureAsync(new HttpClient(meta), Root, "WABA", "tok", null, default);
        Assert.Equal(WhatsAppWebhookSubscription.Outcome.Failed, outcome);
        Assert.Equal(new[] { "POST" }, meta.Calls);
    }

    [Theory]
    [InlineData("not json", false)]
    [InlineData("{}", false)]
    public void An_unreadable_list_counts_as_not_subscribed(string json, bool expected) => Assert.Equal(expected, WhatsAppWebhookSubscription.IsListed(json, "111"));
}
