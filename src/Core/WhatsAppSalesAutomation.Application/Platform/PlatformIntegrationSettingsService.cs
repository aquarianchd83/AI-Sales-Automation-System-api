using FluentValidation;
using WhatsAppSalesAutomation.Application.Common.Interfaces;

namespace WhatsAppSalesAutomation.Application.Platform;

/// <summary>How one outside service is handled: by the built-in simulator (nothing leaves the platform) or by a third-party API.
/// The API key never leaves the server - only whether one is stored, plus its last four characters.</summary>
public record IntegrationChannelDto(
    string Mode,
    string ApiUrl,
    string ApiKeyHeader,
    string SenderId,
    int TimeoutSeconds,
    bool HasApiKey,
    string? ApiKeyHint,
    bool IsLive,
    string TemplateId = "",
    string ReminderTemplateId = "");

public record PlatformIntegrationSettingsDto(IntegrationChannelDto ConsentSms, IntegrationChannelDto DndCheck);

/// <param name="Mode">"Simulator", "Api", or (consent SMS only) "Msg91".</param>
/// <param name="ApiKey">null keeps the stored key, "" clears it, anything else replaces it.</param>
/// <param name="SenderId">Only used by the consent SMS channel.</param>
/// <param name="TemplateId">MSG91 only: the template id of the consent SMS (a DLT-registered template kept at MSG91).</param>
/// <param name="ReminderTemplateId">MSG91 only: the reminder's template id; empty sends reminders with <paramref name="TemplateId"/>.</param>
public record IntegrationChannelRequest(
    string Mode,
    string ApiUrl,
    string? ApiKey,
    string ApiKeyHeader,
    string SenderId,
    int TimeoutSeconds,
    string? TemplateId = null,
    string? ReminderTemplateId = null);

public record UpdatePlatformIntegrationSettingsRequest(IntegrationChannelRequest ConsentSms, IntegrationChannelRequest DndCheck);

public record SendIntegrationTestRequest(IntegrationChannelRequest Settings, string To);

/// <summary>A channel's settings with the key already resolved (the form's, or the stored one), as the HTTP adapters take them.</summary>
/// <param name="Provider">"Api" (the generic JSON contract) or "Msg91".</param>
public record IntegrationApiSettings(
    string ApiUrl, string ApiKey, string ApiKeyHeader, string SenderId, int TimeoutSeconds,
    string Provider = PlatformIntegrationSettingsService.ApiMode, string TemplateId = "", string ReminderTemplateId = "");

/// <summary>Makes one real call to a third-party API with the given settings, saved or not, so an admin can check before committing.
/// Implemented in Infrastructure on the same code a real send uses.</summary>
public interface IIntegrationTester
{
    Task<DeliveryTestResultDto> SendConsentSmsAsync(IntegrationApiSettings settings, string toPhoneE164, CancellationToken cancellationToken = default);

    Task<DeliveryTestResultDto> CheckDndAsync(IntegrationApiSettings settings, string phoneE164, CancellationToken cancellationToken = default);
}

public interface IPlatformIntegrationSettingsService
{
    Task<PlatformIntegrationSettingsDto> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>Validates and stores the settings in the AppSettings table. Takes effect on the next request - no restart.</summary>
    Task<PlatformIntegrationSettingsDto> UpdateAsync(UpdatePlatformIntegrationSettingsRequest request, Guid? updatedByUserId, CancellationToken cancellationToken = default);

    Task<DeliveryTestResultDto> TestConsentSmsAsync(SendIntegrationTestRequest request, CancellationToken cancellationToken = default);

    Task<DeliveryTestResultDto> TestDndCheckAsync(SendIntegrationTestRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Platform-admin-owned choice, per outside service (the consent SMS and the DND check), between the built-in simulator and a third-party
/// API. Lives ONLY in the AppSettings table (the API keys encrypted at rest). The routing providers read it through IOptionsSnapshot, so a
/// save is live on the next request. Absent settings mean the simulator, so nothing changes until an admin switches a channel.
/// </summary>
public class PlatformIntegrationSettingsService : IPlatformIntegrationSettingsService
{
    public const string SimulatorMode = "Simulator";
    public const string ApiMode = "Api";

    /// <summary>Consent SMS only: MSG91's Flow API, with the wording in a DLT-registered template kept at MSG91.</summary>
    public const string Msg91Mode = "Msg91";

    public const string DefaultMsg91FlowUrl = "https://control.msg91.com/api/v5/flow";
    public const string DefaultApiKeyHeader = "Authorization";
    public const int DefaultTimeoutSeconds = 15;

    public const string ConsentSmsPrefix = "Integrations:ConsentSms";
    public const string DndCheckPrefix = "Integrations:DndCheck";

    private readonly IAppSettingsStore _store;
    private readonly IValidator<UpdatePlatformIntegrationSettingsRequest> _validator;
    private readonly IIntegrationTester _tester;

    public PlatformIntegrationSettingsService(
        IAppSettingsStore store, IValidator<UpdatePlatformIntegrationSettingsRequest> validator, IIntegrationTester tester)
    {
        _store = store;
        _validator = validator;
        _tester = tester;
    }

    public async Task<PlatformIntegrationSettingsDto> GetAsync(CancellationToken cancellationToken = default)
    {
        var stored = await _store.GetAllAsync(cancellationToken);
        return new PlatformIntegrationSettingsDto(ToDto(stored, ConsentSmsPrefix), ToDto(stored, DndCheckPrefix));
    }

    public async Task<PlatformIntegrationSettingsDto> UpdateAsync(UpdatePlatformIntegrationSettingsRequest request, Guid? updatedByUserId, CancellationToken cancellationToken = default)
    {
        await _validator.ValidateAndThrowAsync(request, cancellationToken);

        var stored = await _store.GetAllAsync(cancellationToken);
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        Collect(values, stored, ConsentSmsPrefix, request.ConsentSms, "ConsentSms");
        Collect(values, stored, DndCheckPrefix, request.DndCheck, "DndCheck");

        await _store.UpsertAsync(values, updatedByUserId, cancellationToken);
        return await GetAsync(cancellationToken);
    }

    public Task<DeliveryTestResultDto> TestConsentSmsAsync(SendIntegrationTestRequest request, CancellationToken cancellationToken = default) =>
        TestAsync(request, ConsentSmsPrefix, "ConsentSms", (settings, phone) =>
            _tester.SendConsentSmsAsync(settings, phone, cancellationToken), cancellationToken);

    public Task<DeliveryTestResultDto> TestDndCheckAsync(SendIntegrationTestRequest request, CancellationToken cancellationToken = default) =>
        TestAsync(request, DndCheckPrefix, "DndCheck", (settings, phone) =>
            _tester.CheckDndAsync(settings, phone, cancellationToken), cancellationToken);

    private async Task<DeliveryTestResultDto> TestAsync(
        SendIntegrationTestRequest request, string prefix, string property,
        Func<IntegrationApiSettings, string, Task<DeliveryTestResultDto>> run, CancellationToken cancellationToken)
    {
        if (!Auth.PhoneNumbers.TryNormalize(request.To, out var phone))
            throw Problem("To", "Enter the phone number with the country code, for example +919876543210.");

        if (ModeOf(request.Settings.Mode, property) == SimulatorMode)
            return new DeliveryTestResultDto(true, "The simulator is selected, so nothing is sent anywhere. Switch to a real provider to test a real call.");

        var channelErrors = ChannelRules.Validate(request.Settings, property);
        if (channelErrors.Count > 0)
            throw new ValidationException(channelErrors);

        var stored = await _store.GetAllAsync(cancellationToken);
        var apiKey = Resolve(request.Settings.ApiKey, Get(stored, prefix + ":ApiKey"));
        if (apiKey.Length == 0)
            throw Problem(property + ".ApiKey", "Enter the API key to test.");

        return await run(ToApiSettings(request.Settings, apiKey, property), phone);
    }

    private static void Collect(
        Dictionary<string, string?> values, IReadOnlyDictionary<string, string?> stored, string prefix, IntegrationChannelRequest channel, string property)
    {
        var mode = ModeOf(channel.Mode, property);
        var apiKey = Resolve(channel.ApiKey, Get(stored, prefix + ":ApiKey"));

        // Switching to a provider without a key behind it would make every call fail - refuse it here instead.
        if (mode != SimulatorMode && apiKey.Length == 0)
            throw Problem(property + ".ApiKey", mode == Msg91Mode
                ? "Enter the MSG91 auth key before switching to MSG91."
                : "Enter the API key before switching to the third-party API.");

        values[prefix + ":Mode"] = mode;
        values[prefix + ":TemplateId"] = (channel.TemplateId ?? string.Empty).Trim();
        values[prefix + ":ReminderTemplateId"] = (channel.ReminderTemplateId ?? string.Empty).Trim();
        values[prefix + ":ApiUrl"] = channel.ApiUrl.Trim();
        values[prefix + ":ApiKeyHeader"] = string.IsNullOrWhiteSpace(channel.ApiKeyHeader) ? DefaultApiKeyHeader : channel.ApiKeyHeader.Trim();
        values[prefix + ":SenderId"] = channel.SenderId.Trim();
        values[prefix + ":TimeoutSeconds"] = channel.TimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // Only touch the secret when the caller said something about it.
        if (channel.ApiKey is not null)
            values[prefix + ":ApiKey"] = apiKey;
    }

    internal static IntegrationApiSettings ToApiSettings(IntegrationChannelRequest channel, string apiKey, string property = "ConsentSms")
    {
        var mode = ModeOf(channel.Mode, property);
        var url = channel.ApiUrl.Trim();
        return new(mode == Msg91Mode && url.Length == 0 ? DefaultMsg91FlowUrl : url, apiKey,
            string.IsNullOrWhiteSpace(channel.ApiKeyHeader) ? DefaultApiKeyHeader : channel.ApiKeyHeader.Trim(),
            channel.SenderId.Trim(), channel.TimeoutSeconds,
            mode == Msg91Mode ? Msg91Mode : ApiMode, (channel.TemplateId ?? string.Empty).Trim(), (channel.ReminderTemplateId ?? string.Empty).Trim());
    }

    /// <summary>The mode as stored: Simulator, Api, or Msg91 (the consent SMS only). Anything else reads as the simulator.</summary>
    internal static string ModeOf(string? mode, string property)
    {
        var value = mode?.Trim() ?? string.Empty;
        if (string.Equals(value, ApiMode, StringComparison.OrdinalIgnoreCase))
            return ApiMode;
        if (property == "ConsentSms" && string.Equals(value, Msg91Mode, StringComparison.OrdinalIgnoreCase))
            return Msg91Mode;
        return SimulatorMode;
    }

    private static IntegrationChannelDto ToDto(IReadOnlyDictionary<string, string?> stored, string prefix)
    {
        var mode = ModeOf(Get(stored, prefix + ":Mode"), prefix == ConsentSmsPrefix ? "ConsentSms" : "DndCheck");
        var url = Get(stored, prefix + ":ApiUrl");
        var key = Get(stored, prefix + ":ApiKey");
        var header = Get(stored, prefix + ":ApiKeyHeader");
        var templateId = Get(stored, prefix + ":TemplateId");

        return new IntegrationChannelDto(
            mode,
            url,
            header.Length > 0 ? header : DefaultApiKeyHeader,
            Get(stored, prefix + ":SenderId"),
            int.TryParse(Get(stored, prefix + ":TimeoutSeconds"), out var timeout) && timeout > 0 ? timeout : DefaultTimeoutSeconds,
            key.Length > 0,
            Mask(key),
            mode == ApiMode ? url.Length > 0 && key.Length > 0 : mode == Msg91Mode && key.Length > 0 && templateId.Length > 0,
            templateId,
            Get(stored, prefix + ":ReminderTemplateId"));
    }

    private static ValidationException Problem(string property, string message) =>
        new(new[] { new FluentValidation.Results.ValidationFailure(property, message) });

    private static string Resolve(string? requested, string current) => requested is null ? current : requested.Trim();

    private static string Get(IReadOnlyDictionary<string, string?> stored, string key) =>
        stored.TryGetValue(key, out var value) ? value?.Trim() ?? string.Empty : string.Empty;

    private static string? Mask(string value) =>
        value.Length == 0 ? null : value.Length <= 4 ? "••••" : $"••••{value[^4..]}";
}

internal static class ChannelRules
{
    public static List<FluentValidation.Results.ValidationFailure> Validate(IntegrationChannelRequest channel, string property)
    {
        var errors = new List<FluentValidation.Results.ValidationFailure>();
        void Add(string name, string message) => errors.Add(new FluentValidation.Results.ValidationFailure($"{property}.{name}", message));

        var mode = channel.Mode?.Trim() ?? string.Empty;
        var isApi = string.Equals(mode, PlatformIntegrationSettingsService.ApiMode, StringComparison.OrdinalIgnoreCase);
        var isMsg91 = property == "ConsentSms" && string.Equals(mode, PlatformIntegrationSettingsService.Msg91Mode, StringComparison.OrdinalIgnoreCase);
        if (!isApi && !isMsg91 && !string.Equals(mode, PlatformIntegrationSettingsService.SimulatorMode, StringComparison.OrdinalIgnoreCase))
            Add("Mode", property == "ConsentSms" ? "Choose Simulator, MSG91 or Third-party API." : "Choose Simulator or Third-party API.");

        var templateId = channel.TemplateId?.Trim() ?? string.Empty;
        var reminderTemplateId = channel.ReminderTemplateId?.Trim() ?? string.Empty;
        if (isMsg91 && templateId.Length == 0)
            Add("TemplateId", "Enter the MSG91 template id of the consent SMS.");
        if (!TemplateIdOk(templateId))
            Add("TemplateId", "The template id can only contain letters and digits (at most 64).");
        if (!TemplateIdOk(reminderTemplateId))
            Add("ReminderTemplateId", "The template id can only contain letters and digits (at most 64).");

        var url = channel.ApiUrl?.Trim() ?? string.Empty;
        if (url.Length > 500)
            Add("ApiUrl", "The API address is too long.");
        else if (isApi && url.Length == 0)
            Add("ApiUrl", "Enter the third-party API address.");
        else if (url.Length > 0 && !(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps))
            Add("ApiUrl", "The API address must be an https address.");

        var header = channel.ApiKeyHeader?.Trim() ?? string.Empty;
        if (header.Length > 100 || header.Any(c => !(char.IsLetterOrDigit(c) || c == '-' || c == '_')))
            Add("ApiKeyHeader", "The key header can only contain letters, digits, dashes and underscores.");

        if ((channel.SenderId?.Length ?? 0) > 50)
            Add("SenderId", "The sender id is too long.");
        if ((channel.ApiKey?.Length ?? 0) > 1024)
            Add("ApiKey", "The API key is too long.");
        if (channel.TimeoutSeconds is < 1 or > 120)
            Add("TimeoutSeconds", "The timeout must be between 1 and 120 seconds.");

        return errors;
    }

    private static bool TemplateIdOk(string value) => value.Length <= 64 && value.All(char.IsAsciiLetterOrDigit);
}

public class UpdatePlatformIntegrationSettingsRequestValidator : AbstractValidator<UpdatePlatformIntegrationSettingsRequest>
{
    public UpdatePlatformIntegrationSettingsRequestValidator()
    {
        RuleFor(x => x.ConsentSms).NotNull().Custom((channel, context) => Run(channel, "ConsentSms", context));
        RuleFor(x => x.DndCheck).NotNull().Custom((channel, context) => Run(channel, "DndCheck", context));
    }

    private static void Run(IntegrationChannelRequest? channel, string property, ValidationContext<UpdatePlatformIntegrationSettingsRequest> context)
    {
        if (channel is null)
            return;
        foreach (var error in ChannelRules.Validate(channel, property))
            context.AddFailure(error.PropertyName, error.ErrorMessage);
    }
}
