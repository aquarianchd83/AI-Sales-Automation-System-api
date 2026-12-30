using System.Net;
using FluentValidation;
using Microsoft.Extensions.Logging.Abstractions;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Infrastructure.WhatsApp;
using Xunit;

namespace WhatsAppSalesAutomation.Tests;

/// <summary>The Platform WhatsApp page's "Meta setup checklist": five lines read from what is saved (and from Meta), three ticked by the admin.</summary>
public sealed class MetaSetupChecklistTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 13, 40, 0, DateTimeKind.Utc);

    private sealed class Clock : IDateTimeProvider
    {
        public DateTime UtcNow => Now;
        public DateTime IstNow => Now.AddHours(5.5);
    }

    private sealed class MemoryStore : IAppSettingsStore
    {
        public Dictionary<string, string?> Rows { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyDictionary<string, string?>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?>(Rows, StringComparer.OrdinalIgnoreCase));

        public Task UpsertAsync(IReadOnlyDictionary<string, string?> values, Guid? updatedByUserId, CancellationToken cancellationToken = default)
        {
            foreach (var (key, value) in values)
                Rows[key] = value;
            return Task.CompletedTask;
        }

        public Task ReplacePrefixesAsync(IReadOnlyDictionary<string, string?> values, IReadOnlyCollection<string> prefixes, Guid? updatedByUserId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool Throw { get; set; }
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (Throw) throw new HttpRequestException("down");
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent("{}") });
        }
    }

    private static (MetaSetupChecklistService Service, MemoryStore Store, StubHandler Handler) Create()
    {
        var store = new MemoryStore();
        var handler = new StubHandler();
        return (new MetaSetupChecklistService(new HttpClient(handler), store, new Clock()), store, handler);
    }

    private static void SaveLiveApp(MemoryStore store, bool configId = true)
    {
        store.Rows["WhatsApp:MetaAppsSplit"] = "true";
        store.Rows["WhatsApp:Live:AppId"] = "123";
        store.Rows["WhatsApp:Live:AppSecret"] = "secret";
        if (configId) store.Rows["WhatsApp:Live:EmbeddedSignupConfigId"] = "cfg";
    }

    private static MetaSetupStepDto Step(MetaSetupChecklistDto c, string id) => c.Steps.Single(s => s.Id == id);

    [Fact]
    public async Task Nothing_saved_leaves_every_step_to_do()
    {
        var (service, _, handler) = Create();

        var result = await service.GetAsync("live");

        Assert.Equal("live", result.Mode);
        Assert.Equal(8, result.TotalCount);
        Assert.Equal(0, result.DoneCount);
        Assert.False(result.AllDone);
        Assert.All(result.Steps, s => Assert.Equal("todo", s.Status));
        Assert.Equal(0, handler.Calls); // nothing to ask Meta about
        Assert.Equal(5, result.Steps.Count(s => s.Group == "auto"));
        Assert.Equal(3, result.Steps.Count(s => s.Group == "manual" && s.CanMarkDone));
    }

    [Fact]
    public async Task Saved_app_accepted_by_Meta_is_done_and_rejected_is_explained()
    {
        var (service, store, handler) = Create();
        SaveLiveApp(store);

        var ok = await service.GetAsync("live");
        Assert.Equal("done", Step(ok, "app-credentials").Status);
        Assert.Equal("done", Step(ok, "config-id").Status);

        handler.Status = HttpStatusCode.BadRequest;
        var rejected = await service.GetAsync("live");
        Assert.Equal("todo", Step(rejected, "app-credentials").Status);
        Assert.Contains("did not accept", Step(rejected, "app-credentials").Detail);
    }

    [Fact]
    public async Task Meta_unreachable_keeps_the_step_to_do_with_a_plain_reason()
    {
        var (service, store, handler) = Create();
        SaveLiveApp(store);
        handler.Throw = true;

        var result = await service.GetAsync("live");

        Assert.Equal("todo", Step(result, "app-credentials").Status);
        Assert.Contains("could not be reached", Step(result, "app-credentials").Detail);
    }

    [Fact]
    public async Task Missing_config_id_and_backend_address_are_to_do_and_saved_ones_are_done()
    {
        var (service, store, _) = Create();
        SaveLiveApp(store, configId: false);
        Assert.Equal("todo", Step(await service.GetAsync("live"), "config-id").Status);
        Assert.Equal("todo", Step(await service.GetAsync("live"), "website-addresses").Status);

        store.Rows["WhatsApp:Live:EmbeddedSignupConfigId"] = "cfg";
        store.Rows["App:BackendUrl"] = "https://api.aisaarthi.in";
        var result = await service.GetAsync("live");
        Assert.Equal("done", Step(result, "config-id").Status);
        Assert.Equal("done", Step(result, "website-addresses").Status);
        Assert.Contains("https://api.aisaarthi.in", Step(result, "website-addresses").Detail);
    }

    [Fact]
    public async Task Webhook_step_follows_the_last_call_from_Meta_and_carries_a_UTC_time()
    {
        var (service, store, _) = Create();
        Assert.Equal("todo", Step(await service.GetAsync("live"), "webhook").Status);

        store.Rows[MetaSetupChecklistKeys.LastWebhookVerifiedAt] = "2026-12-30T12:00:00.0000000Z";
        var handshake = Step(await service.GetAsync("live"), "webhook");
        Assert.Equal("done", handshake.Status);
        Assert.Equal(new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc), handshake.At);

        store.Rows[MetaSetupChecklistKeys.LastWebhookAt] = "2026-12-30T13:12:00";
        var delivery = Step(await service.GetAsync("live"), "webhook");
        Assert.Equal(DateTimeKind.Utc, delivery.At!.Value.Kind);
        Assert.Equal(13, delivery.At.Value.Hour); // a value with no Z is read as UTC, never as local time
    }

    [Fact]
    public async Task Platform_number_needs_id_and_token_and_is_shown_masked()
    {
        var (service, store, _) = Create();
        store.Rows["PlatformWhatsApp:ActiveMode"] = "live";
        store.Rows["PlatformWhatsApp:Live:PhoneNumberId"] = "999";
        Assert.Equal("todo", Step(await service.GetAsync("live"), "platform-number").Status);

        store.Rows["PlatformWhatsApp:Live:AccessToken"] = "tok";
        store.Rows["PlatformWhatsApp:Live:DisplayPhoneNumber"] = "+919812343210";
        var step = Step(await service.GetAsync("live"), "platform-number");
        Assert.Equal("done", step.Status);
        Assert.DoesNotContain("9812343", step.Detail);
        Assert.Contains("3210", step.Detail);
    }

    [Fact]
    public async Task Ticking_a_manual_step_is_saved_per_mode_and_can_be_undone()
    {
        var (service, _, _) = Create();

        var ticked = await service.SetManualStepAsync("live", MetaSetupChecklistKeys.StepAppReview, true, null);
        Assert.Equal("done", Step(ticked, "app-review").Status);
        Assert.Equal(1, ticked.DoneCount);

        var test = await service.GetAsync("test");
        Assert.Equal("todo", Step(test, "app-review").Status); // the Test app has its own ticks

        var undone = await service.SetManualStepAsync("live", MetaSetupChecklistKeys.StepAppReview, false, null);
        Assert.Equal("todo", Step(undone, "app-review").Status);
    }

    [Fact]
    public async Task An_unknown_step_cannot_be_ticked()
    {
        var (service, _, _) = Create();
        await Assert.ThrowsAsync<ValidationException>(() => service.SetManualStepAsync("live", "platform-number", true, null));
    }

    [Fact]
    public async Task Everything_done_turns_the_checklist_green()
    {
        var (service, store, _) = Create();
        SaveLiveApp(store);
        store.Rows["App:BackendUrl"] = "https://api.aisaarthi.in";
        store.Rows[MetaSetupChecklistKeys.LastWebhookAt] = "2026-12-30T13:00:00Z";
        store.Rows["PlatformWhatsApp:Live:PhoneNumberId"] = "999";
        store.Rows["PlatformWhatsApp:Live:AccessToken"] = "tok";
        foreach (var step in MetaSetupChecklistKeys.ManualSteps)
            await service.SetManualStepAsync("live", step, true, null);

        var result = await service.GetAsync("live");

        Assert.True(result.AllDone);
        Assert.Equal(8, result.DoneCount);
    }

    [Fact]
    public async Task The_webhook_recorder_writes_at_most_once_every_few_minutes()
    {
        var store = new MemoryStore();
        var recorder = new WebhookActivityRecorder(store, new Clock(), NullLogger<WebhookActivityRecorder>.Instance);

        await recorder.RecordAsync(handshake: true);
        Assert.True(store.Rows.ContainsKey(MetaSetupChecklistKeys.LastWebhookVerifiedAt));
        store.Rows.Remove(MetaSetupChecklistKeys.LastWebhookVerifiedAt);
        await recorder.RecordAsync(handshake: true); // same instant: skipped
        Assert.False(store.Rows.ContainsKey(MetaSetupChecklistKeys.LastWebhookVerifiedAt));
    }
}
