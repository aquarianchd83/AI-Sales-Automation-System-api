using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.Common;
using WhatsAppSalesAutomation.Application.Common.Interfaces;

namespace WhatsAppSalesAutomation.Infrastructure.WhatsApp;

/// <summary>
/// Real Meta WhatsApp Cloud API client. No longer implements <see cref="IWhatsAppService"/> directly -
/// <see cref="WhatsAppServiceFactory"/> is the DI-registered <see cref="IWhatsAppService"/> and is the
/// only caller of this class, passing the calling tenant's already-resolved
/// <see cref="TenantWhatsAppCredentials"/> into every method instead of this class reading one fixed
/// global setting. Never exercised against a live account in this codebase - no WhatsApp Business
/// Account was available when Phase 3 was built (see the Phase 1 open assumptions) - so treat first use
/// against production credentials as the actual first test of this class, not as already-verified code.
/// </summary>
public class MetaWhatsAppCloudApiClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<MetaWhatsAppCloudApiClient> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public MetaWhatsAppCloudApiClient(HttpClient httpClient, ILogger<MetaWhatsAppCloudApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;

        // Without an explicit timeout, a stuck DNS lookup or dead connection can hang far past
        // any reasonable wait (observed: 5+ minutes with no error) instead of failing fast into
        // the existing app-level retry/backoff (Messaging:MaxRetryAttempts / RetryBackoffMinutes).
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
    }

    /// <summary>Builds the absolute Cloud API URL for one call against this tenant's own
    /// ApiBaseUrl/ApiVersion, and applies this tenant's bearer token - done per call (never cached
    /// on the HttpClient instance) since the same typed client is reused across whichever tenant's
    /// request/job happens to resolve it within one DI scope's lifetime.</summary>
    private Uri BuildUri(TenantWhatsAppCredentials credentials, string relativePath)
    {
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credentials.AccessToken);

        var baseUrl = credentials.ApiBaseUrl.EndsWith('/') ? credentials.ApiBaseUrl : $"{credentials.ApiBaseUrl}/";
        return new Uri(new Uri($"{baseUrl}{credentials.ApiVersion}/"), relativePath);
    }

    public async Task<WhatsAppSendResult> SendTemplateMessageAsync(
        TenantWhatsAppCredentials credentials,
        string toPhoneNumberE164,
        string templateName,
        string languageCode,
        IReadOnlyList<string> parameterValues,
        string? mediaUrl,
        CancellationToken cancellationToken)
    {
        var components = new List<object>();

        if (!string.IsNullOrWhiteSpace(mediaUrl))
        {
            // Meta downloads the header image or video from this link, so it has to be a public absolute URL. A
            // relative one (the local media folder with no PublicBaseUrl set) can never work; say so instead of
            // letting Meta answer with a vague media error.
            if (!Uri.TryCreate(mediaUrl, UriKind.Absolute, out var mediaUri) || (mediaUri.Scheme != Uri.UriSchemeHttp && mediaUri.Scheme != Uri.UriSchemeHttps))
                return WhatsAppSendResult.Failed(
                    "The template's header image or video isn't reachable by Meta: its address is not a public URL. Set the media storage PublicBaseUrl to this API's public address.");

            // Anonymous types cannot have a computed member name, so the "image"/"video" branch
            // is spelled out explicitly rather than building the property name from mediaKind.
            object mediaParameter = InferMediaKind(mediaUrl) == "video"
                ? new { type = "video", video = new { link = mediaUrl } }
                : new { type = "image", image = new { link = mediaUrl } };

            components.Add(new { type = "header", parameters = new[] { mediaParameter } });
        }

        if (parameterValues.Count > 0)
        {
            components.Add(new
            {
                type = "body",
                parameters = parameterValues.Select(v => new { type = "text", text = v }).ToArray()
            });
        }

        var payload = new
        {
            messaging_product = "whatsapp",
            to = toPhoneNumberE164.TrimStart('+'), // Meta expects the number without the leading '+'
            type = "template",
            template = new
            {
                name = templateName,
                language = new { code = languageCode },
                components
            }
        };

        return await PostMessageAsync(credentials, payload, toPhoneNumberE164, cancellationToken);
    }

    public async Task<WhatsAppSendResult> SendTextMessageAsync(
        TenantWhatsAppCredentials credentials, string toPhoneNumberE164, string text, CancellationToken cancellationToken)
    {
        var payload = new
        {
            messaging_product = "whatsapp",
            to = toPhoneNumberE164.TrimStart('+'),
            type = "text",
            text = new { body = text }
        };

        return await PostMessageAsync(credentials, payload, toPhoneNumberE164, cancellationToken);
    }

    private async Task<WhatsAppSendResult> PostMessageAsync(
        TenantWhatsAppCredentials credentials, object payload, string toPhoneNumberE164, CancellationToken cancellationToken)
    {
        try
        {
            var uri = BuildUri(credentials, $"{credentials.PhoneNumberId}/messages");
            using var response = await _httpClient.PostAsJsonAsync(uri, payload, JsonOptions, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                var success = JsonSerializer.Deserialize<MetaSendResponse>(body, JsonOptions);
                var messageId = success?.Messages?.FirstOrDefault()?.Id;

                if (string.IsNullOrEmpty(messageId))
                    return WhatsAppSendResult.Failed("Meta returned success but no message id.");

                return WhatsAppSendResult.Succeeded(messageId);
            }

            var error = JsonSerializer.Deserialize<MetaErrorResponse>(body, JsonOptions);
            var errorMessage = error?.Error?.Message ?? $"Meta API returned {(int)response.StatusCode}.";

            // The top-level message (e.g. "(#131005) Access denied") is often too generic to act on;
            // subcode/details/fbtrace_id are what Meta support actually needs to diagnose it, and what
            // usually names the real cause (e.g. recipient not in the test allow-list vs. a real
            // permission problem) - log the full raw body rather than re-guessing from the summary.
            _logger.LogWarning(
                "Meta send failed for {Phone}: {Error} (code={Code}, subcode={Subcode}, details={Details}, fbtrace_id={FbtraceId}). Raw: {Body}",
                toPhoneNumberE164, errorMessage, error?.Error?.Code, error?.Error?.ErrorSubcode,
                error?.Error?.ErrorData?.Details, error?.Error?.FbtraceId, body);
            return WhatsAppSendResult.Failed(errorMessage);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Meta send threw for {Phone}", toPhoneNumberE164);
            return WhatsAppSendResult.Failed($"Request to WhatsApp API failed: {ex.Message}");
        }
    }

    public async Task<string> UploadMediaAsync(
        TenantWhatsAppCredentials credentials, Stream content, string contentType, CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        using var streamContent = new StreamContent(content);
        streamContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);

        form.Add(streamContent, "file", "upload");
        form.Add(new StringContent("whatsapp"), "messaging_product");

        var uri = BuildUri(credentials, $"{credentials.PhoneNumberId}/media");
        using var response = await _httpClient.PostAsync(uri, form, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var error = JsonSerializer.Deserialize<MetaErrorResponse>(body, JsonOptions);
            throw new InvalidOperationException($"Meta media upload failed: {error?.Error?.Message ?? body}");
        }

        var result = JsonSerializer.Deserialize<MetaMediaUploadResponse>(body, JsonOptions);
        return result?.Id ?? throw new InvalidOperationException("Meta returned success but no media id.");
    }

    public async Task<IReadOnlyList<WhatsAppRemoteTemplate>> GetMessageTemplatesAsync(
        TenantWhatsAppCredentials credentials, CancellationToken cancellationToken) =>
        (await TryGetMessageTemplatesAsync(credentials, cancellationToken)).Templates;

    /// <summary>Like <see cref="GetMessageTemplatesAsync"/>, but says why the list could not be read (bad token, wrong WABA id) instead of
    /// answering an empty list - a caller that decides "this template is not on Meta" from the list must not decide it from a failed read.</summary>
    public async Task<(IReadOnlyList<WhatsAppRemoteTemplate> Templates, string? Error)> TryGetMessageTemplatesAsync(
        TenantWhatsAppCredentials credentials, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(credentials.WhatsAppBusinessAccountId))
        {
            _logger.LogWarning("WhatsApp template sync skipped: WhatsAppBusinessAccountId is not configured.");
            return (Array.Empty<WhatsAppRemoteTemplate>(), "The WhatsApp Business Account ID is not set, so the templates on Meta cannot be read.");
        }

        var results = new List<WhatsAppRemoteTemplate>();

        // Meta paginates at 100/page by default for this endpoint; following paging.next until it's
        // absent is the documented way to get the full list rather than assuming one page is everything -
        // a WABA with more templates than that would otherwise silently look fully synced when it isn't.
        Uri? nextUri = BuildUri(credentials, $"{credentials.WhatsAppBusinessAccountId}/message_templates?fields=id,name,language,status,category,rejected_reason,components&limit=100");

        while (nextUri is not null)
        {
            using var response = await _httpClient.GetAsync(nextUri, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                MetaErrorResponse? error = null;
                try { error = JsonSerializer.Deserialize<MetaErrorResponse>(body, JsonOptions); } catch (JsonException) { }
                _logger.LogWarning(
                    "Meta template list fetch failed: {Error} (code={Code}, fbtrace_id={FbtraceId}). Raw: {Body}",
                    error?.Error?.Message, error?.Error?.Code, error?.Error?.FbtraceId, body);
                return (results, $"Meta did not return the template list: {error?.Error?.Message ?? $"HTTP {(int)response.StatusCode}"}");
            }

            var parsed = JsonSerializer.Deserialize<MetaTemplateListResponse>(body, JsonOptions);
            if (parsed?.Data is not null)
            {
                results.AddRange(parsed.Data
                    .Where(t => t.Id is not null && t.Name is not null && t.Language is not null && t.Status is not null && t.Category is not null)
                    .Select(t => new WhatsAppRemoteTemplate(t.Id!, t.Name!, t.Language!, t.Status!, t.Category!, t.RejectedReason,
                        t.Components?.FirstOrDefault(c => string.Equals(c.Type, "BODY", StringComparison.OrdinalIgnoreCase))?.Text)));
            }

            // paging.next is already a full, absolute Meta URL from the second page onward.
            nextUri = parsed?.Paging?.Next is { } next ? new Uri(next) : null;
        }

        return (results, null);
    }

    public async Task<WhatsAppTemplateSubmitResult> CreateMessageTemplateAsync(
        TenantWhatsAppCredentials credentials, WhatsAppTemplateSubmission submission, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(credentials.WhatsAppBusinessAccountId))
            return new WhatsAppTemplateSubmitResult(false, null, null, "WhatsAppBusinessAccountId is not configured.");

        string? headerHandle = null;
        if (submission.HeaderImage is not null)
        {
            var (handle, uploadError) = await UploadHeaderImageAsync(credentials, submission.HeaderImage, cancellationToken);
            if (handle is null)
                return new WhatsAppTemplateSubmitResult(false, null, null, uploadError);
            headerHandle = handle;
        }

        var payload = new
        {
            name = submission.Name,
            language = submission.Language,
            category = submission.Category.ToUpperInvariant(),
            components = BuildTemplateComponents(submission, headerHandle)
        };

        try
        {
            var uri = BuildUri(credentials, $"{credentials.WhatsAppBusinessAccountId}/message_templates");
            using var response = await _httpClient.PostAsJsonAsync(uri, payload, JsonOptions, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
                return FailedTemplateSubmit(submission.Name, "create", body);

            var created = JsonSerializer.Deserialize<MetaTemplateSubmitResponse>(body, JsonOptions);
            if (string.IsNullOrEmpty(created?.Id))
                return new WhatsAppTemplateSubmitResult(false, null, null, "Meta returned success but no template id.");

            return new WhatsAppTemplateSubmitResult(true, created.Id, created.Status, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "Meta template create threw for {Name}", submission.Name);
            return new WhatsAppTemplateSubmitResult(false, null, null, $"Request to WhatsApp API failed: {ex.Message}");
        }
    }

    public async Task<WhatsAppTemplateSubmitResult> UpdateMessageTemplateAsync(
        TenantWhatsAppCredentials credentials, string metaTemplateId, WhatsAppTemplateSubmission submission, CancellationToken cancellationToken)
    {
        // An edit replaces the template's components, so a template that has an image header must send it again.
        string? headerHandle = null;
        if (submission.HeaderImage is not null)
        {
            var (handle, uploadError) = await UploadHeaderImageAsync(credentials, submission.HeaderImage, cancellationToken);
            if (handle is null)
                return new WhatsAppTemplateSubmitResult(false, metaTemplateId, null, uploadError);
            headerHandle = handle;
        }

        var payload = new { components = BuildTemplateComponents(submission, headerHandle) };

        try
        {
            var uri = BuildUri(credentials, metaTemplateId);
            using var response = await _httpClient.PostAsJsonAsync(uri, payload, JsonOptions, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
                return FailedTemplateSubmit(submission.Name, "update", body);

            // The edit endpoint's own response does not reliably include a fresh status the way create
            // does - MessageTemplateSyncJob's existing pull half (GetMessageTemplatesAsync) is what
            // picks up the real post-edit status on its next run, so null here is honest, not a gap.
            return new WhatsAppTemplateSubmitResult(true, metaTemplateId, null, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "Meta template update threw for {MetaTemplateId}", metaTemplateId);
            return new WhatsAppTemplateSubmitResult(false, metaTemplateId, null, $"Request to WhatsApp API failed: {ex.Message}");
        }
    }

    private WhatsAppTemplateSubmitResult FailedTemplateSubmit(string name, string action, string rawBody)
    {
        var error = JsonSerializer.Deserialize<MetaErrorResponse>(rawBody, JsonOptions);
        var errorMessage = error?.Error?.Message ?? "Meta API returned an error.";

        _logger.LogWarning(
            "Meta template {Action} failed for {Name}: {Error} (code={Code}, subcode={Subcode}, details={Details}, fbtrace_id={FbtraceId}). Raw: {Body}",
            action, name, errorMessage, error?.Error?.Code, error?.Error?.ErrorSubcode,
            error?.Error?.ErrorData?.Details, error?.Error?.FbtraceId, rawBody);

        return new WhatsAppTemplateSubmitResult(false, null, null, errorMessage);
    }

    /// <summary>Meta requires an "example" for every numbered placeholder in a BODY component - see
    /// TemplatePlaceholderResolver.ToMetaTemplateBody's own doc comment for where ExampleValues comes
    /// from. Built as a plain Dictionary rather than an anonymous type since the "example" key is
    /// only added conditionally (a template with no placeholders has nothing to give an example for,
    /// and Meta rejects an empty body_text example array as readily as a missing one).</summary>
    private static object[] BuildTemplateComponents(WhatsAppTemplateSubmission submission, string? headerImageHandle = null)
    {
        var component = new Dictionary<string, object?>
        {
            ["type"] = "BODY",
            ["text"] = submission.MetaBodyText
        };

        if (submission.ExampleValues.Count > 0)
            component["example"] = new { body_text = new[] { submission.ExampleValues.ToArray() } };

        if (headerImageHandle is null)
            return new object[] { component };

        // An image or video header is defined here, once, with a handle to a sample of it (from the Resumable
        // Upload API): Meta reviews the template against that sample and afterwards only accepts a header
        // parameter of that kind for it. The file actually shown to a customer is supplied per send, by link.
        var header = new Dictionary<string, object?>
        {
            ["type"] = "HEADER",
            ["format"] = TemplateHeaderMedia.FormatOf(submission.HeaderImage!.ContentType) ?? TemplateHeaderMedia.Image,
            ["example"] = new { header_handle = new[] { headerImageHandle } }
        };

        return new object[] { header, component };
    }

    /// <summary>Uploads a sample of the header image with Meta's Resumable Upload API and returns the handle a
    /// template's HEADER example needs: first a session is opened under the Meta App id, then the file's bytes are
    /// sent to that session. Returns null and an error message (never throws) so the caller can report it like any
    /// other push failure.</summary>
    private async Task<(string? Handle, string? Error)> UploadHeaderImageAsync(
        TenantWhatsAppCredentials credentials, WhatsAppTemplateHeaderImage image, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(credentials.AppId))
            return (null, "The Meta App ID isn't configured for this workspace, and Meta needs it to upload the header image. Ask your platform administrator to add it in the WhatsApp settings.");

        try
        {
            var baseUrl = credentials.ApiBaseUrl.EndsWith('/') ? credentials.ApiBaseUrl : $"{credentials.ApiBaseUrl}/";
            var versioned = new Uri($"{baseUrl}{credentials.ApiVersion}/");

            var openSession = new Uri(
                versioned,
                $"{credentials.AppId}/uploads?file_length={image.Content.Length}&file_type={Uri.EscapeDataString(image.ContentType)}&file_name={Uri.EscapeDataString(image.FileName)}");
            using var openRequest = new HttpRequestMessage(HttpMethod.Post, openSession);
            openRequest.Headers.Authorization = new AuthenticationHeaderValue("OAuth", credentials.AccessToken);
            using var openResponse = await _httpClient.SendAsync(openRequest, cancellationToken);
            var openBody = await openResponse.Content.ReadAsStringAsync(cancellationToken);
            if (!openResponse.IsSuccessStatusCode)
                return (null, ReadMetaError(openBody, "Meta would not open an upload for the header image."));

            var sessionId = JsonSerializer.Deserialize<MetaUploadSession>(openBody, JsonOptions)?.Id;
            if (string.IsNullOrEmpty(sessionId))
                return (null, "Meta did not return an upload session for the header image.");

            // Meta's session id looks like "upload:MTph...". Resolving it as a relative Uri would read "upload:" as a
            // URL scheme, so it is appended to the versioned base as plain text instead.
            using var uploadRequest = new HttpRequestMessage(HttpMethod.Post, new Uri($"{versioned}{sessionId}"))
            {
                Content = new ByteArrayContent(image.Content)
            };
            uploadRequest.Headers.Authorization = new AuthenticationHeaderValue("OAuth", credentials.AccessToken);
            uploadRequest.Headers.TryAddWithoutValidation("file_offset", "0");
            using var uploadResponse = await _httpClient.SendAsync(uploadRequest, cancellationToken);
            var uploadBody = await uploadResponse.Content.ReadAsStringAsync(cancellationToken);
            if (!uploadResponse.IsSuccessStatusCode)
                return (null, ReadMetaError(uploadBody, "Meta rejected the header image upload."));

            var handle = JsonSerializer.Deserialize<MetaUploadHandle>(uploadBody, JsonOptions)?.Handle;
            return string.IsNullOrEmpty(handle)
                ? (null, "Meta did not return a handle for the uploaded header image.")
                : (handle, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "Meta header image upload threw for {File}", image.FileName);
            return (null, $"Uploading the header image to Meta failed: {ex.Message}");
        }
    }

    private static string ReadMetaError(string rawBody, string fallback)
    {
        try
        {
            return JsonSerializer.Deserialize<MetaErrorResponse>(rawBody, JsonOptions)?.Error?.Message ?? fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    private class MetaUploadSession
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }
    }

    private class MetaUploadHandle
    {
        [JsonPropertyName("h")]
        public string? Handle { get; set; }
    }

    private class MetaTemplateSubmitResponse
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }
    }

    /// <summary>Meta's template header requires the media kind up front; there is no generic "file"
    /// header type, so this infers image vs. video from the extension. Good enough for the two
    /// content types the Media Library actually accepts (see MediaOptions.AllowedContentTypes) -
    /// revisit if that allow-list grows to audio/documents.</summary>
    private static string InferMediaKind(string mediaUrl)
    {
        var extension = Path.GetExtension(new Uri(mediaUrl, UriKind.RelativeOrAbsolute).ToString()).ToLowerInvariant();
        return extension is ".mp4" or ".3gp" ? "video" : "image";
    }

    private class MetaSendResponse
    {
        [JsonPropertyName("messages")]
        public List<MetaMessageId>? Messages { get; set; }
    }

    private class MetaMessageId
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }
    }

    private class MetaTemplateListResponse
    {
        [JsonPropertyName("data")]
        public List<MetaTemplateItem>? Data { get; set; }

        [JsonPropertyName("paging")]
        public MetaPaging? Paging { get; set; }
    }

    private class MetaTemplateItem
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("language")]
        public string? Language { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("category")]
        public string? Category { get; set; }

        [JsonPropertyName("rejected_reason")]
        public string? RejectedReason { get; set; }

        [JsonPropertyName("components")]
        public List<MetaTemplateComponent>? Components { get; set; }
    }

    private class MetaTemplateComponent
    {
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("text")]
        public string? Text { get; set; }
    }

    private class MetaPaging
    {
        [JsonPropertyName("next")]
        public string? Next { get; set; }
    }

    private class MetaMediaUploadResponse
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }
    }

    private class MetaErrorResponse
    {
        [JsonPropertyName("error")]
        public MetaError? Error { get; set; }
    }

    private class MetaError
    {
        [JsonPropertyName("message")]
        public string? Message { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("code")]
        public int? Code { get; set; }

        [JsonPropertyName("error_subcode")]
        public int? ErrorSubcode { get; set; }

        [JsonPropertyName("error_data")]
        public MetaErrorData? ErrorData { get; set; }

        [JsonPropertyName("fbtrace_id")]
        public string? FbtraceId { get; set; }
    }

    /// <summary>Meta's top-level error message (e.g. "(#131005) Access denied") is often generic;
    /// "details" here is what actually names the cause (e.g. recipient not in the allowed test list).</summary>
    private class MetaErrorData
    {
        [JsonPropertyName("details")]
        public string? Details { get; set; }
    }
}
