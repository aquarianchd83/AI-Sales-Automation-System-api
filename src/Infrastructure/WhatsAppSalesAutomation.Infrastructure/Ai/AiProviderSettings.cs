namespace WhatsAppSalesAutomation.Infrastructure.Ai;

/// <summary>
/// Bound from the "AiProviders" config section. Kept separate from Application's AiOptions (the "Ai"
/// section - confidence threshold, escalation intents, RAG tuning) because this holds API keys and
/// model identifiers, which are Infrastructure-only concerns - the same split as WhatsAppSettings vs
/// MessagingOptions.
/// </summary>
public class AiProviderSettings
{
    /// <summary>
    /// "Simulated" (default, no API key needed - rule-based keyword matching, like
    /// WhatsAppSettings.Provider's own "Simulated" option), "Anthropic", "OpenAI", or "Google" - which
    /// IAiService implementation actually generates replies. Defaults to Simulated for the same reason
    /// the WhatsApp client does: the whole pipeline should be runnable and testable with zero external
    /// credentials. Of the three real options, Google's Gemini Flash-Lite tier is the cheapest per-token
    /// as of this codebase's knowledge cutoff (Jan 2026) - a reasonable first choice if/when this is
    /// switched to a real provider, though pricing changes and should be re-checked before relying on
    /// it for cost planning.
    /// </summary>
    public string Provider { get; set; } = "Simulated";

    /// <summary>"Simulated" (default), "OpenAI", or "Google" - which IEmbeddingService implementation
    /// generates vectors for RAG. Independent of <see cref="Provider"/>: Anthropic's Messages API has
    /// no embeddings endpoint, so a Claude-for-chat deployment still needs one of the other two (or
    /// Simulated) here.</summary>
    public string EmbeddingProvider { get; set; } = "Simulated";

    public AnthropicSettings Anthropic { get; set; } = new();

    public OpenAiSettings OpenAI { get; set; } = new();

    public GoogleAiSettings Google { get; set; } = new();

    /// <summary>0-100. Mirrors WhatsAppSettings.SimulatedFailureRatePercent - lets the escalation-on-
    /// send-failure path be exercised locally without needing a real provider outage.</summary>
    public int SimulatedFailureRatePercent { get; set; } = 0;

    /// <summary>Bound from "AiProviders:TaskModels": group name, then provider name, then the model that group runs on for that provider. Blank or
    /// absent means the provider's chat model. Edited under "Model by task" on the AI Providers page.</summary>
    public Dictionary<string, Dictionary<string, string?>> TaskModels { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public class AnthropicSettings
{
    /// <summary>The platform admin's On/Off switch (Configuration > AI Providers). Off means this provider is not used anywhere in the
    /// application, whatever else is saved: its key is treated as absent and anything that was set to it runs on the simulator.</summary>
    public bool Enabled { get; set; } = true;

    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Anthropic's cheapest current model as of this codebase's knowledge cutoff (Jan 2026) -
    /// verify against Anthropic's model list before relying on this for production cost planning; model
    /// names and pricing tiers change over time.</summary>
    public string Model { get; set; } = "claude-haiku-4-5-20251001";

    public string ApiVersion { get; set; } = "2023-06-01";

    /// <summary>Not a secret (a public, well-known API domain) - configurable for the same reason as
    /// WhatsAppSettings.ApiBaseUrl: a regional endpoint or a mock server for testing shouldn't need a
    /// code change.</summary>
    public string BaseUrl { get; set; } = "https://api.anthropic.com/v1/";

    /// <summary>US dollars per million input tokens for the model above, as entered by the platform admin. Used only to estimate cost.</summary>
    public decimal InputPer1MUsd { get; set; }

    /// <summary>US dollars per million output tokens.</summary>
    public decimal OutputPer1MUsd { get; set; }
}

public class OpenAiSettings
{
    /// <summary>The platform admin's On/Off switch (Configuration > AI Providers). Off means this provider is not used anywhere in the
    /// application, whatever else is saved: its key is treated as absent and anything that was set to it runs on the simulator.</summary>
    public bool Enabled { get; set; } = true;

    public string ApiKey { get; set; } = string.Empty;

    /// <summary>See AnthropicSettings.Model's doc comment - the same "verify before relying on this"
    /// caveat applies to every model default in this file.</summary>
    public string ChatModel { get; set; } = "gpt-5-nano";

    public string EmbeddingModel { get; set; } = "text-embedding-3-small";

    /// <summary>See AnthropicSettings.BaseUrl's doc comment. Shared by both the chat and embeddings
    /// clients, same as OpenAI's own API structure.</summary>
    public string BaseUrl { get; set; } = "https://api.openai.com/v1/";

    /// <summary>US dollars per million input tokens for the model above, as entered by the platform admin. Used only to estimate cost.</summary>
    public decimal InputPer1MUsd { get; set; }

    /// <summary>US dollars per million output tokens.</summary>
    public decimal OutputPer1MUsd { get; set; }
}

public class GoogleAiSettings
{
    /// <summary>The platform admin's On/Off switch (Configuration > AI Providers). Off means this provider is not used anywhere in the
    /// application, whatever else is saved: its key is treated as absent and anything that was set to it runs on the simulator.</summary>
    public bool Enabled { get; set; } = true;

    public string ApiKey { get; set; } = string.Empty;

    public string ChatModel { get; set; } = "gemini-flash-lite-latest";

    public string EmbeddingModel { get; set; } = "gemini-embedding-001";

    /// <summary>See AnthropicSettings.BaseUrl's doc comment.</summary>
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta/";

    /// <summary>US dollars per million input tokens for the model above, as entered by the platform admin. Used only to estimate cost.</summary>
    public decimal InputPer1MUsd { get; set; }

    /// <summary>US dollars per million output tokens.</summary>
    public decimal OutputPer1MUsd { get; set; }
}
