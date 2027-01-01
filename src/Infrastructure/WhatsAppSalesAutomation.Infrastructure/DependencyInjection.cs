using System.Text;
using Hangfire;
using Hangfire.SqlServer;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using WhatsAppSalesAutomation.Application.Billing;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Application.Platform;
using WhatsAppSalesAutomation.Domain.Entities.Identity;
using WhatsAppSalesAutomation.Application.Ai;
using WhatsAppSalesAutomation.Infrastructure.Ai;
using WhatsAppSalesAutomation.Infrastructure.BackgroundJobs;
using WhatsAppSalesAutomation.Infrastructure.Billing;
using WhatsAppSalesAutomation.Infrastructure.Identity;
using WhatsAppSalesAutomation.Infrastructure.Logging;
using WhatsAppSalesAutomation.Application.KnowledgeBase;
using WhatsAppSalesAutomation.Infrastructure.KnowledgeBase;
using WhatsAppSalesAutomation.Infrastructure.Persistence;
using WhatsAppSalesAutomation.Infrastructure.Persistence.Interceptors;
using WhatsAppSalesAutomation.Infrastructure.Realtime;
using WhatsAppSalesAutomation.Infrastructure.Services;
using WhatsAppSalesAutomation.Infrastructure.Settings;
using WhatsAppSalesAutomation.Infrastructure.Storage;
using WhatsAppSalesAutomation.Infrastructure.Tenancy;
using WhatsAppSalesAutomation.Infrastructure.WhatsApp;

namespace WhatsAppSalesAutomation.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IDateTimeProvider, DateTimeProvider>();

        services.AddScoped<WhatsAppSalesAutomation.Application.ContentStudio.Cinematic.IStoryClipQueue, WhatsAppSalesAutomation.Infrastructure.BackgroundJobs.HangfireStoryClipQueue>();
        services.AddScoped<WhatsAppSalesAutomation.Infrastructure.Cinematic.SimulatorSpeechProvider>();
        services.AddHttpClient<WhatsAppSalesAutomation.Infrastructure.Cinematic.OpenAiSpeechProvider>();
        services.AddScoped<WhatsAppSalesAutomation.Application.ContentStudio.Cinematic.ISpeechProvider, WhatsAppSalesAutomation.Infrastructure.Cinematic.SpeechProviderSelector>();
        services.AddScoped<WhatsAppSalesAutomation.Infrastructure.Cinematic.SimulatorCharacterImageProvider>();
        services.AddHttpClient<WhatsAppSalesAutomation.Infrastructure.Cinematic.OpenAiCharacterImageProvider>();
        services.AddScoped<WhatsAppSalesAutomation.Application.ContentStudio.Cinematic.ICharacterImageProvider, WhatsAppSalesAutomation.Infrastructure.Cinematic.CharacterImageProviderSelector>();
        services.AddScoped<WhatsAppSalesAutomation.Application.ContentStudio.Cinematic.IStoryRenderQueue, WhatsAppSalesAutomation.Infrastructure.BackgroundJobs.HangfireStoryRenderQueue>();
        services.AddScoped<WhatsAppSalesAutomation.Application.ContentStudio.Cinematic.IFfmpegService, WhatsAppSalesAutomation.Infrastructure.Cinematic.FfmpegService>();
        services.AddScoped<WhatsAppSalesAutomation.Application.ContentStudio.Cinematic.ISceneVideoProvider, WhatsAppSalesAutomation.Infrastructure.Cinematic.SimulatorSceneVideoProvider>();
        services.AddScoped<WhatsAppSalesAutomation.Application.ContentStudio.Cinematic.ISceneVideoProvider, WhatsAppSalesAutomation.Infrastructure.Cinematic.FlowImportSceneVideoProvider>();
        services.AddHttpClient<WhatsAppSalesAutomation.Application.ContentStudio.Cinematic.ISceneVideoProvider, WhatsAppSalesAutomation.Infrastructure.Cinematic.VeoSceneVideoProvider>();
        services.AddScoped<WhatsAppSalesAutomation.Application.ContentStudio.Cinematic.ISceneVideoProviderFactory, WhatsAppSalesAutomation.Infrastructure.Cinematic.SceneVideoProviderFactory>();        services.AddScoped<AuditTrailSaveChangesInterceptor>();
        services.AddScoped<AuditableEntitySaveChangesInterceptor>();
        services.AddScoped<TenantStampingSaveChangesInterceptor>();
        services.AddScoped<FeatureAccessInvalidationInterceptor>();
        services.AddScoped<ITenantContext, TenantContext>();

        services.AddDbContext<ApplicationDbContext>((sp, options) =>
        {
            options.UseSqlServer(
                configuration.GetConnectionString("DefaultConnection"),
                sql => sql.MigrationsAssembly(typeof(ApplicationDbContext).Assembly.FullName));
            // The audit interceptor is FIRST, and the order matters: it adds AuditLog rows to the change
            // tracker during SavingChanges, and the two interceptors after it then timestamp and
            // tenant-stamp those rows like any other. Registered later, they would already have run.
            options.AddInterceptors(
                sp.GetRequiredService<AuditTrailSaveChangesInterceptor>(),
                sp.GetRequiredService<AuditableEntitySaveChangesInterceptor>(),
                sp.GetRequiredService<TenantStampingSaveChangesInterceptor>(),
                // Last: it only reads what is about to be saved, and clears the plan-features cache once the save commits.
                sp.GetRequiredService<FeatureAccessInvalidationInterceptor>());
        });

        services.AddScoped<IApplicationDbContext>(sp => sp.GetRequiredService<ApplicationDbContext>());

        // Which vector store answers retrieval is decided once, at startup, by probing the server -
        // see SqlServerVectorCapability for why a probe rather than a version comparison, and why a
        // logged fallback rather than EC-22's hard failure. Singleton because the answer cannot
        // change without a server upgrade and a restart; the stores themselves are scoped, since
        // they hold the request's DbContext.
        services.AddSingleton<IVectorStoreCapability>(sp => new SqlServerVectorCapability(
            configuration.GetConnectionString("DefaultConnection")!,
            sp.GetRequiredService<ILogger<SqlServerVectorCapability>>()));

        // PDF needs a library the Application layer does not carry, so it registers its own extractor
        // into the same IDocumentFormatExtractor set DocumentTextExtractor composes.
        services.AddSingleton<WhatsAppSalesAutomation.Application.KnowledgeBase.Ingestion.IDocumentFormatExtractor, PdfDocumentExtractor>();
        services.AddScoped<WhatsAppSalesAutomation.Application.KnowledgeBase.Ingestion.IKnowledgeIngestionQueue, HangfireKnowledgeIngestionQueue>();
        services.AddScoped<KnowledgeIndexingJob>();

        // Product-knowledge sources: private files in the tenant's AWS folder, page-level reading, the SSRF-guarded website crawler, the background job.
        services.Configure<WhatsAppSalesAutomation.Infrastructure.ProductKnowledge.ProductKnowledgeSettings>(configuration.GetSection("ProductKnowledge"));
        services.Configure<WhatsAppSalesAutomation.Infrastructure.ProductKnowledge.ProductSourceSwitches>(configuration.GetSection("Integrations:ProductSources"));
        services.AddScoped<WhatsAppSalesAutomation.Application.ProductKnowledge.IProductKnowledgeServing, WhatsAppSalesAutomation.Infrastructure.ProductKnowledge.ProductKnowledgeServing>();
        services.AddScoped<WhatsAppSalesAutomation.Application.ProductKnowledge.ISourceLimitsProvider, WhatsAppSalesAutomation.Infrastructure.ProductKnowledge.SourceLimitsProvider>();
        services.AddScoped<WhatsAppSalesAutomation.Application.ProductKnowledge.ITenantDocumentStore, WhatsAppSalesAutomation.Infrastructure.ProductKnowledge.S3TenantDocumentStore>();
        services.AddSingleton<WhatsAppSalesAutomation.Application.ProductKnowledge.IPagedDocumentReader, WhatsAppSalesAutomation.Infrastructure.ProductKnowledge.PagedDocumentReader>();
        services.AddSingleton<WhatsAppSalesAutomation.Infrastructure.ProductKnowledge.IHostAddressResolver, WhatsAppSalesAutomation.Infrastructure.ProductKnowledge.DnsHostAddressResolver>();
        services.AddHttpClient<WhatsAppSalesAutomation.Application.ProductKnowledge.IWebsiteCrawler, WhatsAppSalesAutomation.Infrastructure.ProductKnowledge.WebsiteCrawler>()
            .ConfigurePrimaryHttpMessageHandler(WhatsAppSalesAutomation.Infrastructure.ProductKnowledge.NetworkGuard.CreateHandler);
        services.AddScoped<WhatsAppSalesAutomation.Application.ProductKnowledge.IKnowledgeSourceQueue, HangfireKnowledgeSourceQueue>();
        services.AddScoped<KnowledgeSourceProcessingJob>();
        services.AddScoped<WhatsAppSalesAutomation.Application.ProductKnowledge.IKnowledgeDraftQueue, HangfireKnowledgeDraftQueue>();
        services.AddScoped<KnowledgeDraftJob>();

        // Keyword leg: Full-Text where the server has it and the index exists, BM25 in the application
        // otherwise. Probed once, logged loudly - same shape and reasoning as the vector store above.
        services.AddSingleton<IKeywordSearchCapability>(sp => new SqlServerFullTextCapability(
            configuration.GetConnectionString("DefaultConnection")!,
            sp.GetRequiredService<ILogger<SqlServerFullTextCapability>>()));
        services.AddScoped<WhatsAppSalesAutomation.Application.KnowledgeBase.Retrieval.IKeywordSearchStore>(sp =>
            sp.GetRequiredService<IKeywordSearchCapability>().SupportsFullText
                ? new SqlServerFullTextKeywordStore(sp.GetRequiredService<ApplicationDbContext>())
                : new Bm25KeywordStore(sp.GetRequiredService<ApplicationDbContext>()));

        services.AddMemoryCache();
        services.AddSingleton<WhatsAppSalesAutomation.Application.KnowledgeBase.Retrieval.IRetrievalCache, MemoryRetrievalCache>();

        // Typed client, so the reranker gets an HttpClient with the platform's standard handler chain.
        services.AddHttpClient<WhatsAppSalesAutomation.Application.KnowledgeBase.Retrieval.IReranker, CohereReranker>();

        services.AddScoped<IVectorStore>(sp => sp.GetRequiredService<IVectorStoreCapability>().SupportsNativeVectors
            ? new SqlServerVectorStore(sp.GetRequiredService<ApplicationDbContext>())
            : new JsonColumnVectorStore(sp.GetRequiredService<ApplicationDbContext>()));

        services.AddIdentityCore<ApplicationUser>(options =>
            {
                options.Password.RequiredLength = 8;
                options.Password.RequireNonAlphanumeric = true;
                options.Password.RequireUppercase = true;
                options.Password.RequireDigit = true;
                options.User.RequireUniqueEmail = true;

                // Five wrong passwords lock the account for fifteen minutes. Per-IP rate limiting alone does nothing
                // against guessing spread across many addresses; this counts per account. A password reset lifts it.
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            })
            .AddRoles<ApplicationRole>()
            .AddEntityFrameworkStores<ApplicationDbContext>()
            .AddDefaultTokenProviders();

        services.Configure<JwtSettings>(configuration.GetSection("Jwt"));
        var jwtSettings = configuration.GetSection("Jwt").Get<JwtSettings>() ?? new JwtSettings();

        services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwtSettings.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwtSettings.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSettings.Secret)),
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30)
                };

                // Browsers' native WebSocket API cannot attach an Authorization header, so SignalR's
                // documented pattern is a "access_token" query string parameter instead - only honoured
                // for the hub's own path, so this does not weaken bearer-header auth on every other route.
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        var accessToken = context.Request.Query["access_token"];
                        if (!string.IsNullOrEmpty(accessToken) && context.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                            context.Token = accessToken;

                        return Task.CompletedTask;
                    }
                };
            });

        services.AddAuthorization();
        services.AddHttpContextAccessor();
        services.AddSignalR();

        services.AddScoped<ICurrentUserService, CurrentUserService>();
        services.AddScoped<IJwtTokenService, JwtTokenService>();
        services.AddScoped<ICustomerImportService, CustomerImportService>();

        services.Configure<LocalMediaStorageSettings>(configuration.GetSection("MediaStorage"));
        services.Configure<S3MediaStorageSettings>(configuration.GetSection("MediaStorage:S3"));
        services.AddScoped<LocalFileMediaStorageService>();
        services.AddScoped<S3MediaStorageService>();
        services.AddScoped<IMediaStorageService, RoutingMediaStorageService>();
        services.AddScoped<WhatsAppSalesAutomation.Application.Platform.IAwsConnectionTester, S3ConnectionTester>();

        services.Configure<LocalLogFileReaderSettings>(configuration.GetSection("LogViewer"));
        services.AddScoped<ILogFileReaderService, LocalLogFileReaderService>();

        services.AddScoped<IAppSettingsStore, AppSettingsStore>();
        services.AddScoped<WhatsAppSalesAutomation.Application.Settings.ISecretHealthService, SecretHealthService>();

        services.AddScoped<IWhatsAppWebhookParser, WhatsAppWebhookParser>();
        services.AddScoped<IWebhookSignatureValidator, WebhookSignatureValidator>();
        services.AddScoped<INotificationService, SignalRNotificationService>();
        services.AddScoped<INotificationBroadcaster, SignalRNotificationBroadcaster>();
        services.AddScoped<WhatsAppSalesAutomation.Application.Platform.IPlatformConversationBroadcaster, SignalRPlatformConversationBroadcaster>();

        AddWhatsAppClient(services, configuration);
        AddAiClients(services, configuration);
        AddHangfire(services, configuration);
        AddBilling(services);

        return services;
    }

    /// <summary>Payments are simulated for now - see IBillingService's own doc comment (Stripe pulled
    /// out for this platform's India-first launch, Razorpay not wired in yet) - so this is just the
    /// plain service registration every other Application-layer service gets, no external client/
    /// config binding needed the way Stripe's own singleton used to require.</summary>
    private static void AddBilling(IServiceCollection services)
    {
        services.AddScoped<IBillingService, BillingService>();
    }

    /// <summary>
    /// Provider *type* selection (Meta vs "Simulated" - no credentials needed) can no longer be one
    /// DI-time choice now that each tenant brings their own WhatsApp Business Account (or none at all)
    /// independently - <see cref="WhatsAppServiceFactory"/> is the DI-registered
    /// <see cref="IWhatsAppService"/> and picks per call, per tenant; both concrete clients are
    /// registered as plain concrete types (not interface-bound) so it can hold and delegate to either.
    /// </summary>
    private static void AddWhatsAppClient(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<WhatsAppSettings>(configuration.GetSection("WhatsApp"));

        // Per-tenant token refresh (WhatsAppTokenRefreshJob). RemoveAllLoggers is a security requirement,
        // not noise reduction: Meta's exchange takes client_secret and the access token as query
        // parameters, and IHttpClientFactory's default loggers write each request URL at Information -
        // a level this app's Serilog config keeps - so every tenant's secrets would otherwise land in the
        // log files the LogViewer screen serves.
        services.AddHttpClient<ITenantWhatsAppTokenRefreshService, TenantWhatsAppTokenRefreshService>()
            .RemoveAllLoggers();

        // "Verify connection" - the token goes in a header, but the loggers come off for the same reason as above.
        services.AddHttpClient<ITenantWhatsAppConnectionVerifier, TenantWhatsAppConnectionVerifier>()
            .RemoveAllLoggers();

        // Display name (read + request change): token in a header, loggers off.
        services.AddHttpClient<ITenantWhatsAppDisplayName, TenantWhatsAppDisplayName>().RemoveAllLoggers();

        // "Connect with Meta" (Embedded Signup): exchanges the one-time code, which takes the App Secret in the query - loggers off.
        services.AddHttpClient<WhatsAppSalesAutomation.Application.MetaOnboarding.IMetaEmbeddedSignupService, MetaEmbeddedSignupService>()
            .RemoveAllLoggers();

        services.AddHttpClient<MetaWhatsAppCloudApiClient>();
        services.AddHttpClient<IMediaUrlFetcher, WhatsAppSalesAutomation.Infrastructure.Storage.HttpMediaUrlFetcher>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.AddScoped<SimulatedWhatsAppClient>();

        // QR bridge (self-hosted Evolution API). RemoveAllLoggers: every request carries the bridge key and every reply can hold a QR or token.
        services.Configure<WhatsAppProviderOptions>(configuration.GetSection("WhatsAppProvider"));
        services.Configure<WhatsAppBridgeOptions>(configuration.GetSection("WhatsAppBridge"));
        services.AddHttpClient<WhatsAppSalesAutomation.Application.WhatsAppBridge.IWhatsAppBridgeClient, EvolutionApiClient>().RemoveAllLoggers();
        services.AddScoped<WhatsAppSalesAutomation.Application.WhatsAppBridge.IWhatsAppChannelStore, WhatsAppChannelStore>();
        services.AddScoped<IWhatsAppService, WhatsAppServiceFactory>();
        services.AddScoped<ITemplateSendPolicy, TemplateSendPolicy>();

        // Facebook / Instagram ad spend for the Revenue report. RemoveAllLoggers is a security requirement, as above: the code
        // exchange carries the App Secret and tokens in the query string.
        services.Configure<WhatsAppSalesAutomation.Infrastructure.SocialAds.MetaAdsOptions>(configuration.GetSection("MetaAds"));
        services.AddHttpClient<WhatsAppSalesAutomation.Application.SocialAds.IMetaAdsClient, WhatsAppSalesAutomation.Infrastructure.SocialAds.MetaAdsClient>()
            .RemoveAllLoggers();
        services.AddSingleton<WhatsAppSalesAutomation.Application.Common.Interfaces.ISecretProtector, WhatsAppSalesAutomation.Infrastructure.SocialAds.SecretProtector>();
        services.AddScoped<WhatsAppSalesAutomation.Infrastructure.BackgroundJobs.SocialAdSyncJob>();

        services.AddScoped<ITenantDataPurger, TenantDataPurger>();
        services.AddScoped<ITenantWhatsAppConfigProvider, TenantWhatsAppConfigProvider>();
        services.AddScoped<ITenantConfigOverrideProvider, TenantConfigOverrideProvider>();
        services.AddScoped<ITenantTimeZoneProvider, TenantTimeZoneProvider>();
    }

    /// <summary>
    /// Every concrete chat/embedding client is registered as a plain concrete type, and AiServiceFactory/
    /// TenantEmbeddingService/TenantEmbeddingProviderCatalog are the DI-registered IAiService/
    /// IEmbeddingService/IEmbeddingProviderCatalog. All of them take their provider, model and key from the one
    /// platform-wide AiProviders configuration (IPlatformAiConfigProvider) - there is no per-tenant AI config, so the
    /// operator can change provider or model for every tenant at once. Chat and embedding providers stay two
    /// independent knobs (Anthropic has no embeddings endpoint).
    /// </summary>
    private static void AddAiClients(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AiProviderSettings>(configuration.GetSection("AiProviders"));

        services.AddScoped<IPlatformAiConfigProvider, PlatformAiConfigProvider>();
        services.AddScoped<IActiveAiProviderAccessor, ActiveAiProviderAccessor>();

        // Every existing AI feature's calls are recorded in the AI call log (AiCallRecording.cs): the registered interface is a thin recording
        // wrapper around the unchanged client, so a provider's capability for each use can be verified by real calls.
        services.AddScoped<AiCallRecorder>();

        // One-shot text for helper features (keyword suggestions). Loggers removed: it carries the tenant's API key.
        services.AddHttpClient<AiTextGenerator>().RemoveAllLoggers();
        services.AddScoped<IAiTextGenerator, RecordingAiTextGenerator>();

        // The Verify button on the AI Providers screen: lists each provider's models with the saved key. Loggers removed - it carries keys.
        services.AddHttpClient<IAiProviderVerifier, AiProviderVerifier>().RemoveAllLoggers();
        services.AddHttpClient<IProviderModelLister, ProviderModelLister>().RemoveAllLoggers();

        services.AddHttpClient<AnthropicAiClient>();
        services.AddHttpClient<OpenAiAiClient>();
        services.AddHttpClient<GoogleAiClient>();
        services.AddScoped<SimulatedAiClient>();
        services.AddScoped<AiServiceFactory>();
        services.AddScoped<IAiService, RecordingAiService>();

        // Lead discovery (LeadDiscoveryJob) runs on the platform's own Anthropic key, not a tenant's - see
        // LeadDiscoveryAgentSettings. Provider is a startup-time choice, not a per-tenant one like the chat
        // clients above: "Simulated" invents businesses so the pipeline can be exercised without spending
        // anything, and every tenant's run uses whichever is configured.
        var leadDiscoverySection = configuration.GetSection("LeadDiscovery:Agent");
        services.Configure<LeadDiscoveryAgentSettings>(leadDiscoverySection);
        var leadDiscoverySettings = leadDiscoverySection.Get<LeadDiscoveryAgentSettings>() ?? new LeadDiscoveryAgentSettings();

        if (string.Equals(leadDiscoverySettings.Provider, "Simulated", StringComparison.OrdinalIgnoreCase))
        {
            services.AddScoped<ILeadDiscoveryAgent, SimulatedLeadDiscoveryAgent>();
        }
        else
        {
            // Any other Provider value follows the engine chosen for "Discovery lead" on the Integrations page
            // (simulator, ChatGPT or Claude), read per run - see RoutedLeadDiscoveryAgent.
            //
            // One request can run many web searches and fetches server-side before it responds, far beyond
            // HttpClient's 100-second default timeout.
            services.AddHttpClient<AnthropicLeadDiscoveryAgent>(
                client => client.Timeout = TimeSpan.FromMinutes(leadDiscoverySettings.RequestTimeoutMinutes));

            // ChatGPT: hosted web search plus our own page reader. The reader's handler refuses non-public
            // addresses, because the model chooses the URLs it fetches.
            services.AddHttpClient<LeadDiscoveryPageFetcher>(client =>
                {
                    client.Timeout = TimeSpan.FromSeconds(25);
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; LeadDiscoveryBot/1.0)");
                })
                .ConfigurePrimaryHttpMessageHandler(LeadDiscoveryPageFetcher.CreateHandler);
            services.AddHttpClient<OpenAiLeadDiscoveryAgent>(
                client => client.Timeout = TimeSpan.FromMinutes(leadDiscoverySettings.RequestTimeoutMinutes));

            // Gemini: Google Search grounding for the research, then the same page reader as ChatGPT.
            services.AddHttpClient<GeminiLeadDiscoveryAgent>(
                client => client.Timeout = TimeSpan.FromMinutes(leadDiscoverySettings.RequestTimeoutMinutes));

            services.AddScoped<SimulatedLeadDiscoveryAgent>();
            services.AddScoped<ILeadDiscoveryAgent, RoutedLeadDiscoveryAgent>();
        }

        // The DND check and the consent SMS go to the simulator or to a third-party API, as the platform admin chose on the Integrations
        // page (absent settings mean the simulator). Read per request, so a save is live without a restart.
        services.Configure<WhatsAppSalesAutomation.Infrastructure.Integrations.ConsentSmsIntegrationOptions>(configuration.GetSection("Integrations:ConsentSms"));
        services.Configure<WhatsAppSalesAutomation.Infrastructure.Integrations.DndCheckIntegrationOptions>(configuration.GetSection("Integrations:DndCheck"));
        services.Configure<WhatsAppSalesAutomation.Infrastructure.Integrations.AiFeatureOptions>(configuration.GetSection("Integrations:Ai"));
        services.AddScoped<WhatsAppSalesAutomation.Application.Platform.IAiFeatureRouting, WhatsAppSalesAutomation.Infrastructure.Integrations.AiFeatureRouting>();

        // Product-knowledge AI tasks: one resolver (provider choice, on/off, capability, fallback, execution log), the detailed provider client, and the policy/price settings.
        services.AddScoped<WhatsAppSalesAutomation.Application.Ai.Tasks.IAiTaskPolicyProvider, WhatsAppSalesAutomation.Infrastructure.Integrations.AiTaskPolicyProvider>();
        services.AddSingleton<WhatsAppSalesAutomation.Application.Ai.Tasks.IAiExecutionLog, WhatsAppSalesAutomation.Infrastructure.Ai.AiExecutionLog>();
        services.AddHttpClient<WhatsAppSalesAutomation.Application.Ai.Tasks.IAiCompletionClient, WhatsAppSalesAutomation.Infrastructure.Ai.AiCompletionClient>().RemoveAllLoggers();
        services.AddHttpClient();
        services.AddScoped<WhatsAppSalesAutomation.Infrastructure.Verification.SimulatedPhoneVerificationProvider>();
        services.AddSingleton<WhatsAppSalesAutomation.Application.Consent.ISimulatedSmsOutbox, WhatsAppSalesAutomation.Infrastructure.Sms.SimulatedSmsOutbox>();
        services.AddScoped<WhatsAppSalesAutomation.Infrastructure.Sms.SimulatedConsentSmsSender>();
        services.AddScoped<IPhoneVerificationProvider, WhatsAppSalesAutomation.Infrastructure.Integrations.RoutingPhoneVerificationProvider>();
        services.AddScoped<IConsentSmsSender, WhatsAppSalesAutomation.Infrastructure.Integrations.RoutingConsentSmsSender>();
        services.AddScoped<WhatsAppSalesAutomation.Application.Platform.IIntegrationTester, WhatsAppSalesAutomation.Infrastructure.Integrations.IntegrationTester>();

        services.AddHttpClient<OpenAiEmbeddingClient>();
        services.AddHttpClient<GoogleEmbeddingClient>();
        services.AddScoped<SimulatedEmbeddingClient>();
        // The single "active" embedding provider (query-time retrieval) and the full catalog (used by
        // ReembedAsync to embed with every available provider at once) are two different DI
        // registrations against the same concrete clients - see IEmbeddingProviderCatalog's own doc
        // comment for why KnowledgeBaseService needs both.
        services.AddScoped<TenantEmbeddingService>();
        services.AddScoped<IEmbeddingService, RecordingEmbeddingService>();

        // The platform's own embedder, for platform-authored (GLOBAL) knowledge - see the type's doc.
        services.AddScoped<PlatformEmbeddingService>();
        services.AddScoped<IPlatformEmbeddingService, RecordingPlatformEmbeddingService>();
        services.AddScoped<IEmbeddingProviderCatalog, TenantEmbeddingProviderCatalog>();
    }

    private static void AddHangfire(IServiceCollection services, IConfiguration configuration)
    {
        services.AddHangfire(config => config
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UseSqlServerStorage(
                configuration.GetConnectionString("DefaultConnection"),
                new SqlServerStorageOptions
                {
                    // Own tables (Hangfire.*) in the same database - one connection string to manage,
                    // consistent with this project's single-database approach so far.
                    PrepareSchemaIfNecessary = true,
                    SchemaName = "Hangfire"
                }));

        // A dedicated worker process/queue is future work; embedding the server in the API process
        // is the simplest option for the traffic Phase 3 is designed for.
        services.AddHangfireServer();

        // The bridge between TenantJobTypes' string keys and these job classes - see
        // ITenantJobScheduler's own doc comment for why the Application layer cannot hold that mapping.
        // Singleton because every Hangfire service it wraps is one, and it keeps no per-request state.
        services.AddSingleton<ITenantJobScheduler, HangfireTenantJobScheduler>();

        // Singleton for the same reason: it creates its own per-run DI scope rather than depending on
        // one, which is exactly what lets it set the tenant before anything tenant-aware is resolved.
        services.AddSingleton<TenantJobRunner>();

        services.AddScoped<CampaignInitialSenderJob>();
        services.AddScoped<FollowUpSchedulerJob>();
        services.AddScoped<MessageStatusRetryJob>();
        services.AddScoped<CampaignCompletionJob>();
        services.AddScoped<InboundWebhookProcessingJob>();
        services.AddScoped<WhatsAppTokenRefreshJob>();
        services.AddScoped<WhatsAppBridgeHealthJob>();
        services.AddScoped<WhatsAppSessionAlertJob>();
        services.AddScoped<MessageTemplateSyncJob>();
        services.AddScoped<LeadDiscoveryJob>();
        services.AddScoped<LeadFollowUpJob>();
        services.AddScoped<WhatsAppSalesAutomation.Application.LeadDiscovery.ILeadDiscoveryRetryScheduler, HangfireLeadDiscoveryRetryScheduler>();
        // Scoped, though it keeps no state: every call opens its own scope, so the lease heartbeat can use it
        // from a background thread while the execution's own DbContext is busy.
        services.AddScoped<WhatsAppSalesAutomation.Application.LeadDiscovery.Execution.ILeadDiscoveryLockStore,
            WhatsAppSalesAutomation.Infrastructure.LeadDiscovery.SqlLeadDiscoveryLockStore>();
        services.AddScoped<TenantJobReconciliationJob>();
        services.AddScoped<SendIssueScanJob>();
        services.AddScoped<SubscriptionMaintenanceJob>();
        services.AddScoped<RazorpayWebhookProcessingJob>();
        services.AddScoped<AutoPayMaintenanceJob>();
        services.AddScoped<WalletRechargeReconciliationJob>();
        services.AddScoped<WhatsAppSalesAutomation.Application.Razorpay.IRazorpayWebhookQueue, HangfireRazorpayWebhookQueue>();
        services.AddScoped<QuotaAlertJob>();
        services.AddScoped<LeadDiscoverySlotJob>();
        services.AddScoped<ConsentReminderJob>();
        services.AddScoped<DataRetentionJob>();
        services.AddScoped<DatabaseSizeMonitorJob>();
        services.AddScoped<SecretHealthJob>();
        services.AddScoped<AiModelRefreshJob>();
        services.AddScoped<WhatsAppSalesAutomation.Infrastructure.Maintenance.DatabaseSizeMonitorService>();
        services.Configure<WhatsAppSalesAutomation.Infrastructure.Maintenance.DatabaseSizeMonitorOptions>(configuration.GetSection("DatabaseSizeMonitor"));
        services.AddScoped<WhatsAppSalesAutomation.Application.Common.Interfaces.IDataRetentionService, WhatsAppSalesAutomation.Infrastructure.Maintenance.DataRetentionService>();

        services.Configure<WhatsAppSalesAutomation.Infrastructure.Notifications.SmtpOptions>(configuration.GetSection("Email:Smtp"));
        services.AddScoped<WhatsAppSalesAutomation.Application.Notifications.IEmailSender, WhatsAppSalesAutomation.Infrastructure.Notifications.SmtpEmailSender>();
        services.AddScoped<WhatsAppSalesAutomation.Application.Bookings.IBookingMessenger, WhatsAppSalesAutomation.Application.Bookings.BookingMessenger>();
        services.Configure<WhatsAppSalesAutomation.Infrastructure.Notifications.Msg91Options>(configuration.GetSection("Sms:Msg91"));
        services.AddHttpClient<WhatsAppSalesAutomation.Application.Notifications.ISmsOtpSender, WhatsAppSalesAutomation.Infrastructure.Notifications.Msg91SmsSender>();
        services.AddHttpClient<WhatsAppSalesAutomation.Application.Platform.IDeliveryTester, WhatsAppSalesAutomation.Infrastructure.Notifications.DeliveryTester>();
        services.Configure<WhatsAppSalesAutomation.Infrastructure.WhatsApp.PlatformWhatsAppOptions>(configuration.GetSection("PlatformWhatsApp"));
        services.AddScoped<WhatsAppSalesAutomation.Infrastructure.Notifications.PlatformWhatsAppSender>();
        services.AddScoped<WhatsAppSalesAutomation.Application.Notifications.IPlatformWhatsAppSender>(sp => sp.GetRequiredService<WhatsAppSalesAutomation.Infrastructure.Notifications.PlatformWhatsAppSender>());
        // The Verify button on the Platform WhatsApp page: asks Meta about the saved number without sending anything. Loggers removed - it carries the token.
        services.AddHttpClient<WhatsAppSalesAutomation.Application.Platform.IMetaSetupChecklistService, WhatsAppSalesAutomation.Infrastructure.WhatsApp.MetaSetupChecklistService>().RemoveAllLoggers();
        services.AddScoped<WhatsAppSalesAutomation.Application.Platform.IWebhookActivityRecorder, WhatsAppSalesAutomation.Infrastructure.WhatsApp.WebhookActivityRecorder>();
        services.AddHttpClient<WhatsAppSalesAutomation.Application.Platform.IPlatformWhatsAppVerifier, WhatsAppSalesAutomation.Infrastructure.Notifications.PlatformWhatsAppVerifier>().RemoveAllLoggers();
        services.AddHttpClient<IPlatformWhatsAppDisplayName, WhatsAppSalesAutomation.Infrastructure.Notifications.PlatformWhatsAppDisplayName>().RemoveAllLoggers();
        services.AddScoped<WhatsAppSalesAutomation.Application.Notifications.IPlatformWhatsAppTemplateAdmin>(sp => sp.GetRequiredService<WhatsAppSalesAutomation.Infrastructure.Notifications.PlatformWhatsAppSender>());
        services.AddScoped<PlatformTemplateSyncJob>();
        // Razorpay: orders, payments, capture and refunds go through Razorpay's MCP server (RazorpayMcpGateway, Razorpay:Transport = Mcp by default);
        // plans, subscriptions and invoices - which the MCP server has no tools for - and Razorpay:Transport = Rest use the REST API (RazorpayGateway).
        services.AddHttpClient<WhatsAppSalesAutomation.Infrastructure.Payments.RazorpayGateway>(client =>
            client.BaseAddress = new Uri(WhatsAppSalesAutomation.Infrastructure.Payments.RazorpayGateway.DefaultBaseUrl));
        services.AddHttpClient<WhatsAppSalesAutomation.Infrastructure.Payments.RazorpayMcpClient>();
        services.AddScoped<WhatsAppSalesAutomation.Application.Razorpay.IRazorpayGateway, WhatsAppSalesAutomation.Infrastructure.Payments.RazorpayMcpGateway>();
    }
}
