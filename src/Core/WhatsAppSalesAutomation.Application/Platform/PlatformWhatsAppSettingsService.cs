using System.Text.RegularExpressions;
using FluentValidation;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Notifications;

namespace WhatsAppSalesAutomation.Application.Platform;

/// <summary>The WhatsApp number the PLATFORM sends notices from - plan expiring, credits running out. Not a tenant's number. The access token
/// never leaves the server: only whether one is stored, plus its last four characters.</summary>
public record PlatformWhatsAppSettingsDto(
    bool Enabled,
    string PhoneNumberId,
    string WhatsAppBusinessAccountId,
    bool HasAccessToken,
    string? AccessTokenHint,
    string ApiVersion,
    string ApiBaseUrl,
    bool IsConfigured,
    bool CanManageTemplates,
    bool HasAppSecret = false,
    string? AppSecretHint = null,
    string DisplayPhoneNumber = "",
    string ActiveMode = "test",
    PlatformWhatsAppSlotDto? Test = null,
    PlatformWhatsAppSlotDto? Live = null,
    bool EmbeddedSignupEnabled = true,
    string FrontendUrl = "",
    string BackendUrl = "");

/// <summary>One mode's saved number. The access token and app secret only come back as "stored?" plus the last four characters.</summary>
public record PlatformWhatsAppSlotDto(
    string Mode,
    string PhoneNumberId,
    string WhatsAppBusinessAccountId,
    string DisplayPhoneNumber,
    bool HasAccessToken,
    string? AccessTokenHint,
    bool HasAppSecret,
    string? AppSecretHint,
    string MetaAppId = "",
    bool HasMetaAppSecret = false,
    string? MetaAppSecretHint = null,
    string EmbeddedSignupConfigId = "",
    bool HasWebhookVerifyToken = false,
    string? WebhookVerifyTokenHint = null)
{
    /// <summary>Phone number id and access token saved: enough to send from this mode.</summary>
    public bool IsSaved => PhoneNumberId.Length > 0 && HasAccessToken;

    /// <summary>App id, app secret and Embedded Signup config id saved: enough for tenants to use "Connect with Meta" through this mode's app.</summary>
    public bool IsMetaAppSaved => MetaAppId.Length > 0 && HasMetaAppSecret && EmbeddedSignupConfigId.Length > 0;
}

public record SetPlatformWhatsAppActiveModeRequest(string Mode);

/// <param name="AccessToken">null keeps the stored token, "" clears it, anything else replaces it.</param>
/// <param name="AppSecret">The Meta App Secret of the app the platform number's webhooks come through - what proves a reply on the Tenant
/// conversations page really came from Meta. Same rules as the token: null keeps it, "" clears it (then WhatsApp:AppSecret is used).</param>
/// <param name="DisplayPhoneNumber">The number itself, as tenants dial it (+91...) - what the "message us first" link on Tenant conversations opens. null keeps it.
/// Verify fills it in from Meta.</param>
/// <param name="Mode">"test" or "live": whose number, token and ids these are. null means the active mode. Only that mode's saved values change.</param>
/// <param name="MetaAppId">That mode's Meta app: App id, App secret, Embedded Signup config id and webhook verify token. null keeps the saved value; for the
/// two secrets "" clears it. Only that mode's app changes. <c>EmbeddedSignupEnabled</c> is the one "Connect with Meta" switch for both modes (null keeps it).</param>
public record UpdatePlatformWhatsAppSettingsRequest(
    bool Enabled,
    string PhoneNumberId,
    string WhatsAppBusinessAccountId,
    string? AccessToken,
    string ApiVersion,
    string ApiBaseUrl,
    string? AppSecret = null,
    string? DisplayPhoneNumber = null,
    string? Mode = null,
    string? MetaAppId = null,
    string? MetaAppSecret = null,
    string? EmbeddedSignupConfigId = null,
    string? WebhookVerifyToken = null,
    bool? EmbeddedSignupEnabled = null,
    string? FrontendUrl = null,
    string? BackendUrl = null);

public record SendPlatformWhatsAppTestRequest(string To);

public interface IPlatformWhatsAppSettingsService
{
    Task<PlatformWhatsAppSettingsDto> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>Validates and stores the settings in the AppSettings table. Takes effect on the next request - no restart.</summary>
    Task<PlatformWhatsAppSettingsDto> UpdateAsync(UpdatePlatformWhatsAppSettingsRequest request, Guid? updatedByUserId, CancellationToken cancellationToken = default);

    /// <summary>Sends Meta's own sample template ("hello_world") from the SAVED number, to prove the credentials work end to end.</summary>
    /// <summary>Makes Test or Live the mode the platform sends from. Needs that mode's phone number id and access token saved; changes nothing else.</summary>
    Task<PlatformWhatsAppSettingsDto> SetActiveModeAsync(string mode, Guid? updatedByUserId, CancellationToken cancellationToken = default);

    Task<DeliveryTestResultDto> SendTestAsync(string toPhone, CancellationToken cancellationToken = default);
}

/// <summary>
/// The platform keeps a Test number and a Live number side by side (PlatformWhatsApp:Test:* and PlatformWhatsApp:Live:*) and an operator-chosen
/// active mode. The flat PlatformWhatsApp:* keys that the sender, verifier and webhooks read always hold a COPY of the active mode's values, so
/// those readers need no change, and saving or switching one mode never touches the other mode's saved values.
/// <para>Before the two sets existed there was only the flat set. Until the first save moves it into a slot, it is read as the Test slot.</para>
/// </summary>
public static class PlatformWhatsAppModes
{
    public const string Test = "test";
    public const string Live = "live";
    public const string ActiveModeKey = "PlatformWhatsApp:ActiveMode";

    public static readonly string[] Fields = { "PhoneNumberId", "WhatsAppBusinessAccountId", "AccessToken", "AppSecret", "DisplayPhoneNumber" };

    public static string? Normalize(string? mode) =>
        string.Equals(mode?.Trim(), Test, StringComparison.OrdinalIgnoreCase) ? Test
        : string.Equals(mode?.Trim(), Live, StringComparison.OrdinalIgnoreCase) ? Live
        : null;

    public static string SlotKey(string mode, string field) => $"PlatformWhatsApp:{(Normalize(mode) == Live ? "Live" : "Test")}:{field}";
    public static string FlatKey(string field) => $"PlatformWhatsApp:{field}";

    /// <summary>The Meta app of one mode (WhatsApp:Test:* / WhatsApp:Live:*). The flat WhatsApp:* keys copy the active mode's app.</summary>
    public static readonly string[] MetaAppFields = { "AppId", "AppSecret", "EmbeddedSignupConfigId", "WebhookVerifyToken" };

    /// <summary>Set once the Meta app has been split into Test and Live. Before that, the flat WhatsApp:* values are the Test app.</summary>
    public const string MetaAppsSplitKey = "WhatsApp:MetaAppsSplit";

    public static string MetaSlotKey(string mode, string field) => $"WhatsApp:{(Normalize(mode) == Live ? "Live" : "Test")}:{field}";
    public static string MetaFlatKey(string field) => $"WhatsApp:{field}";

    /// <summary>The saved Meta app of one mode, by field name. Until the split happens the old single app is read as the Test app.</summary>
    public static Dictionary<string, string> MetaSlot(IReadOnlyDictionary<string, string?> stored, string mode)
    {
        var m = Normalize(mode) ?? Test;
        var slot = MetaAppFields.ToDictionary(f => f, f => Get(stored, MetaSlotKey(m, f)));
        var split = string.Equals(Get(stored, MetaAppsSplitKey), "true", StringComparison.OrdinalIgnoreCase);
        if (!split && m == Test && slot.Values.All(v => v.Length == 0))
            foreach (var f in MetaAppFields)
                slot[f] = Get(stored, MetaFlatKey(f));
        return slot;
    }

    public static bool MetaAppsSplit(IReadOnlyDictionary<string, string?> stored) =>
        string.Equals(Get(stored, MetaAppsSplitKey), "true", StringComparison.OrdinalIgnoreCase);

    public static string ActiveMode(IReadOnlyDictionary<string, string?> stored) => Normalize(Get(stored, ActiveModeKey)) ?? Test;

    /// <summary>The saved values of one mode, by field name.</summary>
    public static Dictionary<string, string> Slot(IReadOnlyDictionary<string, string?> stored, string mode)
    {
        var m = Normalize(mode) ?? Test;
        var slot = Fields.ToDictionary(f => f, f => Get(stored, SlotKey(m, f)));
        var pinned = Normalize(Get(stored, ActiveModeKey)) is not null;
        if (!pinned && m == Test && slot.Values.All(v => v.Length == 0))
            foreach (var f in Fields)
                slot[f] = Get(stored, FlatKey(f));
        return slot;
    }

    public static string Get(IReadOnlyDictionary<string, string?> stored, string key) =>
        stored.TryGetValue(key, out var value) ? value?.Trim() ?? string.Empty : string.Empty;
}

/// <summary>
/// Platform-admin-owned WhatsApp number settings. They live ONLY in the AppSettings table (the access token encrypted at rest); the keys are the ones
/// the platform sender binds from "PlatformWhatsApp", read through IOptionsSnapshot, so a save is live on the next request.
/// </summary>
public class PlatformWhatsAppSettingsService : IPlatformWhatsAppSettingsService
{
    public const string EnabledKey = "PlatformWhatsApp:Enabled";
    public const string PhoneNumberIdKey = "PlatformWhatsApp:PhoneNumberId";
    public const string BusinessAccountIdKey = "PlatformWhatsApp:WhatsAppBusinessAccountId";
    public const string AccessTokenKey = "PlatformWhatsApp:AccessToken";
    public const string AppSecretKey = "PlatformWhatsApp:AppSecret";
    public const string DisplayPhoneNumberKey = "PlatformWhatsApp:DisplayPhoneNumber";
    public const string EmbeddedSignupEnabledKey = "WhatsApp:EmbeddedSignupEnabled";
    /// <summary>Where users open the app. The same key the Email settings use for links in emails, so there is one saved Frontend URL.</summary>
    public const string FrontendUrlKey = "App:PublicUrl";
    /// <summary>The public address of this API. The webhook address for Meta is built from it.</summary>
    public const string BackendUrlKey = "App:BackendUrl";
    public const string ApiVersionKey = "PlatformWhatsApp:ApiVersion";
    public const string ApiBaseUrlKey = "PlatformWhatsApp:ApiBaseUrl";

    public const string DefaultApiVersion = "v19.0";
    public const string DefaultApiBaseUrl = "https://graph.facebook.com/";

    private readonly IAppSettingsStore _store;
    private readonly IValidator<UpdatePlatformWhatsAppSettingsRequest> _validator;
    private readonly IPlatformWhatsAppSender _sender;
    private readonly IPlatformMessageLog? _messageLog;

    public PlatformWhatsAppSettingsService(IAppSettingsStore store, IValidator<UpdatePlatformWhatsAppSettingsRequest> validator, IPlatformWhatsAppSender sender, IPlatformMessageLog? messageLog = null)
    {
        _store = store;
        _validator = validator;
        _sender = sender;
        _messageLog = messageLog;
    }

    public async Task<PlatformWhatsAppSettingsDto> GetAsync(CancellationToken cancellationToken = default) =>
        ToDto(await _store.GetAllAsync(cancellationToken));

    public async Task<PlatformWhatsAppSettingsDto> UpdateAsync(UpdatePlatformWhatsAppSettingsRequest request, Guid? updatedByUserId, CancellationToken cancellationToken = default)
    {
        await _validator.ValidateAndThrowAsync(request, cancellationToken);

        var stored = await _store.GetAllAsync(cancellationToken);
        var active = PlatformWhatsAppModes.ActiveMode(stored);
        var mode = PlatformWhatsAppModes.Normalize(request.Mode) ?? active;

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        // First save since Test and Live were kept apart: move the old single number into the Test slot and pin the active mode. Nothing is lost.
        if (PlatformWhatsAppModes.Normalize(PlatformWhatsAppModes.Get(stored, PlatformWhatsAppModes.ActiveModeKey)) is null)
        {
            values[PlatformWhatsAppModes.ActiveModeKey] = active;
            foreach (var (field, value) in PlatformWhatsAppModes.Slot(stored, PlatformWhatsAppModes.Test))
                values[PlatformWhatsAppModes.SlotKey(PlatformWhatsAppModes.Test, field)] = value;
        }

        // Only the edited mode's slot changes; a secret is only touched when the caller said something about it.
        var slot = PlatformWhatsAppModes.Slot(stored, mode);
        slot["PhoneNumberId"] = request.PhoneNumberId.Trim();
        slot["WhatsAppBusinessAccountId"] = request.WhatsAppBusinessAccountId.Trim();
        if (request.AccessToken is not null)
            slot["AccessToken"] = request.AccessToken.Trim();
        if (request.AppSecret is not null)
            slot["AppSecret"] = request.AppSecret.Trim();
        if (request.DisplayPhoneNumber is not null)
            slot["DisplayPhoneNumber"] = request.DisplayPhoneNumber.Trim();

        // Switching the number on without credentials would make every notice fail quietly - refuse it here instead.
        var activeSlot = mode == active ? slot : PlatformWhatsAppModes.Slot(stored, active);
        if (request.Enabled && (activeSlot["PhoneNumberId"].Length == 0 || activeSlot["AccessToken"].Length == 0))
            throw new ValidationException(new[]
            {
                new FluentValidation.Results.ValidationFailure(nameof(request.Enabled), "Enter the phone number id and the access token before turning the platform WhatsApp number on.")
            });

        foreach (var (field, value) in slot)
            values[PlatformWhatsAppModes.SlotKey(mode, field)] = value;

        // The Meta app of the edited mode. The first time anything touches it, the old single app is moved into the Test slot so nothing is lost.
        var metaSlot = PlatformWhatsAppModes.MetaSlot(stored, mode);
        if (request.MetaAppId is not null)
            metaSlot["AppId"] = request.MetaAppId.Trim();
        if (request.MetaAppSecret is not null)
            metaSlot["AppSecret"] = request.MetaAppSecret.Trim();
        if (request.EmbeddedSignupConfigId is not null)
            metaSlot["EmbeddedSignupConfigId"] = request.EmbeddedSignupConfigId.Trim();
        if (request.WebhookVerifyToken is not null)
            metaSlot["WebhookVerifyToken"] = request.WebhookVerifyToken.Trim();
        PinMetaApps(stored, values);
        foreach (var (field, value) in metaSlot)
            values[PlatformWhatsAppModes.MetaSlotKey(mode, field)] = value;
        if (mode == active)
            foreach (var (field, value) in metaSlot)
                values[PlatformWhatsAppModes.MetaFlatKey(field)] = value;
        if (request.EmbeddedSignupEnabled is not null)
            values[EmbeddedSignupEnabledKey] = request.EmbeddedSignupEnabled.Value ? "true" : "false";

        // Platform-wide addresses. null keeps the saved one, "" clears it. Never a trailing slash.
        if (request.FrontendUrl is not null)
            values[FrontendUrlKey] = request.FrontendUrl.Trim().TrimEnd('/');
        if (request.BackendUrl is not null)
            values[BackendUrlKey] = request.BackendUrl.Trim().TrimEnd('/');

        values[EnabledKey] = request.Enabled ? "true" : "false";
        values[ApiVersionKey] = string.IsNullOrWhiteSpace(request.ApiVersion) ? DefaultApiVersion : request.ApiVersion.Trim();
        values[ApiBaseUrlKey] = string.IsNullOrWhiteSpace(request.ApiBaseUrl) ? DefaultApiBaseUrl : request.ApiBaseUrl.Trim();

        // The flat keys everything else reads mirror the ACTIVE mode.
        if (mode == active)
            foreach (var (field, value) in slot)
                values[PlatformWhatsAppModes.FlatKey(field)] = value;

        await _store.UpsertAsync(values, updatedByUserId, cancellationToken);
        return await GetAsync(cancellationToken);
    }

    public async Task<PlatformWhatsAppSettingsDto> SetActiveModeAsync(string mode, Guid? updatedByUserId, CancellationToken cancellationToken = default)
    {
        var target = PlatformWhatsAppModes.Normalize(mode)
            ?? throw new ValidationException(new[] { new FluentValidation.Results.ValidationFailure("Mode", "Choose Test or Live.") });

        var stored = await _store.GetAllAsync(cancellationToken);
        var slot = PlatformWhatsAppModes.Slot(stored, target);
        var label = target == PlatformWhatsAppModes.Live ? "Live" : "Test";
        if (slot["PhoneNumberId"].Length == 0 || slot["AccessToken"].Length == 0)
            throw new ValidationException(new[]
            {
                new FluentValidation.Results.ValidationFailure("Mode", $"Save the {label} phone number id and access token before switching to {label} mode.")
            });

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [PlatformWhatsAppModes.ActiveModeKey] = target,
        };
        // Pin the old single number into the Test slot too, so it is not lost when the flat keys now hold the other mode.
        if (PlatformWhatsAppModes.Normalize(PlatformWhatsAppModes.Get(stored, PlatformWhatsAppModes.ActiveModeKey)) is null)
            foreach (var (field, value) in PlatformWhatsAppModes.Slot(stored, PlatformWhatsAppModes.Test))
                values[PlatformWhatsAppModes.SlotKey(PlatformWhatsAppModes.Test, field)] = value;
        foreach (var (field, value) in slot)
            values[PlatformWhatsAppModes.FlatKey(field)] = value;

        // The Meta app follows the mode too: pin the old single app as Test first, then copy the chosen mode's app into the flat keys.
        PinMetaApps(stored, values);
        foreach (var (field, value) in PlatformWhatsAppModes.MetaSlot(stored, target))
            values[PlatformWhatsAppModes.MetaFlatKey(field)] = value;

        await _store.UpsertAsync(values, updatedByUserId, cancellationToken);
        return await GetAsync(cancellationToken);
    }

    /// <summary>The first time the Meta app is saved or switched, copies the old single app (the flat WhatsApp:* keys) into the Test slot and marks the split done.</summary>
    private static void PinMetaApps(IReadOnlyDictionary<string, string?> stored, Dictionary<string, string?> values)
    {
        if (PlatformWhatsAppModes.MetaAppsSplit(stored))
            return;
        values[PlatformWhatsAppModes.MetaAppsSplitKey] = "true";
        foreach (var (field, value) in PlatformWhatsAppModes.MetaSlot(stored, PlatformWhatsAppModes.Test))
            values[PlatformWhatsAppModes.MetaSlotKey(PlatformWhatsAppModes.Test, field)] = value;
    }

    public async Task<DeliveryTestResultDto> SendTestAsync(string toPhone, CancellationToken cancellationToken = default)
    {
        if (!Auth.PhoneNumbers.TryNormalize(toPhone, out var phone))
            throw new ValidationException(new[]
            {
                new FluentValidation.Results.ValidationFailure("To", "Enter the WhatsApp number with the country code, for example +919876543210.")
            });

        var sent = await _sender.SendTemplateAsync(
            phone, PlatformTemplateCatalog.ConnectionTestTemplate, PlatformTemplateCatalog.ConnectionTestLanguage, Array.Empty<string>(), cancellationToken);

        if (_messageLog is not null)
            await _messageLog.RecordTestAsync(phone, null, PlatformTemplateCatalog.ConnectionTestTemplate, "Test message: Meta's sample message", sent, "Platform admin test (WhatsApp page)", cancellationToken);

        if (sent.Success)
            return new DeliveryTestResultDto(true, $"Sent Meta's sample message to {phone}.");

        return new DeliveryTestResultDto(false, sent.Skipped
            ? "The platform WhatsApp number isn't set up yet (or is switched off). Save the phone number id and access token first."
            : sent.Note ?? "WhatsApp did not accept the message.");
    }

    private static string Get(IReadOnlyDictionary<string, string?> stored, string key) =>
        stored.TryGetValue(key, out var value) ? value?.Trim() ?? string.Empty : string.Empty;

    private static PlatformWhatsAppSlotDto ToSlotDto(IReadOnlyDictionary<string, string?> stored, string mode)
    {
        var slot = PlatformWhatsAppModes.Slot(stored, mode);
        var meta = PlatformWhatsAppModes.MetaSlot(stored, mode);
        return new PlatformWhatsAppSlotDto(
            mode, slot["PhoneNumberId"], slot["WhatsAppBusinessAccountId"], slot["DisplayPhoneNumber"],
            slot["AccessToken"].Length > 0, Mask(slot["AccessToken"]), slot["AppSecret"].Length > 0, Mask(slot["AppSecret"]),
            meta["AppId"], meta["AppSecret"].Length > 0, Mask(meta["AppSecret"]), meta["EmbeddedSignupConfigId"],
            meta["WebhookVerifyToken"].Length > 0, Mask(meta["WebhookVerifyToken"]));
    }

    private static PlatformWhatsAppSettingsDto ToDto(IReadOnlyDictionary<string, string?> stored)
    {
        var activeMode = PlatformWhatsAppModes.ActiveMode(stored);
        // The top-level fields describe the ACTIVE mode - what the platform sends from right now.
        var active = PlatformWhatsAppModes.Slot(stored, activeMode);
        var phoneId = active["PhoneNumberId"];
        var waba = active["WhatsAppBusinessAccountId"];
        var token = active["AccessToken"];
        // Absent means on: the switch only exists to pause a configured number.
        var enabled = !string.Equals(Get(stored, EnabledKey), "false", StringComparison.OrdinalIgnoreCase);
        var version = Get(stored, ApiVersionKey);
        var baseUrl = Get(stored, ApiBaseUrlKey);
        var configured = enabled && phoneId.Length > 0 && token.Length > 0;

        return new PlatformWhatsAppSettingsDto(
            enabled, phoneId, waba, token.Length > 0, Mask(token),
            version.Length > 0 ? version : DefaultApiVersion,
            baseUrl.Length > 0 ? baseUrl : DefaultApiBaseUrl,
            configured, configured && waba.Length > 0,
            active["AppSecret"].Length > 0, Mask(active["AppSecret"]), active["DisplayPhoneNumber"],
            activeMode, ToSlotDto(stored, PlatformWhatsAppModes.Test), ToSlotDto(stored, PlatformWhatsAppModes.Live),
            !string.Equals(Get(stored, EmbeddedSignupEnabledKey), "false", StringComparison.OrdinalIgnoreCase),
            Get(stored, FrontendUrlKey).TrimEnd('/'), Get(stored, BackendUrlKey).TrimEnd('/'));
    }

    private static string? Mask(string value) =>
        value.Length == 0 ? null : value.Length <= 4 ? "••••" : $"••••{value[^4..]}";
}

public class UpdatePlatformWhatsAppSettingsRequestValidator : AbstractValidator<UpdatePlatformWhatsAppSettingsRequest>
{
    private static readonly Regex Digits = new(@"^\d{5,30}$", RegexOptions.Compiled);
    private static readonly Regex Version = new(@"^v\d{1,2}\.\d{1,2}$", RegexOptions.Compiled);

    public UpdatePlatformWhatsAppSettingsRequestValidator()
    {
        RuleFor(x => x.PhoneNumberId).NotNull().Must(v => v is not null && (v.Trim().Length == 0 || Digits.IsMatch(v.Trim())))
            .WithMessage("The phone number id is the numeric id Meta shows next to the number (not the phone number itself).");

        RuleFor(x => x.WhatsAppBusinessAccountId).NotNull().Must(v => v is not null && (v.Trim().Length == 0 || Digits.IsMatch(v.Trim())))
            .WithMessage("The WhatsApp Business Account id is the numeric id from Meta's WhatsApp Manager.");

        RuleFor(x => x.Mode).Must(v => string.IsNullOrWhiteSpace(v) || PlatformWhatsAppModes.Normalize(v) is not null)
            .WithMessage("Choose Test or Live.");
        RuleFor(x => x.AccessToken).MaximumLength(1000);
        RuleFor(x => x.AppSecret).MaximumLength(200);
        RuleFor(x => x.MetaAppId).Must(v => v is null || v.Trim().Length == 0 || Digits.IsMatch(v.Trim()))
            .WithMessage("The App id is the numeric id shown at the top of your app's dashboard on Meta.");
        RuleFor(x => x.EmbeddedSignupConfigId).Must(v => v is null || v.Trim().Length == 0 || Digits.IsMatch(v.Trim()))
            .WithMessage("The Embedded Signup config id is the numeric id of the configuration you created in your Meta app.");
        RuleFor(x => x.MetaAppSecret).MaximumLength(200);
        RuleFor(x => x.WebhookVerifyToken).MaximumLength(200);
        RuleFor(x => x.DisplayPhoneNumber).Must(v => string.IsNullOrWhiteSpace(v) || Common.PhoneNumberNormalizer.TryNormalize(v, out _))
            .WithMessage("Enter the platform's WhatsApp number with the country code, for example +919876543210.");

        RuleFor(x => x.FrontendUrl).Must(v => v is null || v.Trim().Length == 0 || IsSiteAddress(v.Trim()))
            .WithMessage("Frontend URL must be the website address starting with https://, for example https://login.aisaarthi.in (no page path).");
        RuleFor(x => x.BackendUrl).Must(v => v is null || v.Trim().Length == 0 || IsSiteAddress(v.Trim()))
            .WithMessage("Backend URL must be the API address starting with https://, for example https://api.aisaarthi.in (no page path).");

        RuleFor(x => x.ApiVersion).NotNull().Must(v => v is not null && (v.Trim().Length == 0 || Version.IsMatch(v.Trim())))
            .WithMessage("API version looks like v19.0.");

        RuleFor(x => x.ApiBaseUrl).NotNull().Must(v => v is not null && (v.Trim().Length == 0 || IsHttps(v.Trim())))
            .WithMessage("API address must be an https address.");
    }

    /// <summary>https://host[:port] with nothing after it (a lone trailing slash is fine). http is only accepted for a local machine.</summary>
    private static bool IsSiteAddress(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
        && uri.PathAndQuery == "/" && string.IsNullOrEmpty(uri.Fragment) && string.IsNullOrEmpty(uri.UserInfo);

    private static bool IsHttps(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
}
