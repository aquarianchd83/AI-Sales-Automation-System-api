using System.Reflection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using WhatsAppSalesAutomation.Application.Common.Interfaces;
using WhatsAppSalesAutomation.Domain.Common;
using WhatsAppSalesAutomation.Domain.Entities.Ai;
using WhatsAppSalesAutomation.Domain.Entities.Billing;
using WhatsAppSalesAutomation.Domain.Entities.Campaigns;
using WhatsAppSalesAutomation.Domain.Entities.ContentStudio;
using WhatsAppSalesAutomation.Domain.Entities.Conversations;
using WhatsAppSalesAutomation.Domain.Entities.Customers;
using WhatsAppSalesAutomation.Domain.Entities.Packages;
using WhatsAppSalesAutomation.Domain.Entities.SocialAds;
using WhatsAppSalesAutomation.Domain.Entities.Identity;
using WhatsAppSalesAutomation.Domain.Entities.Audit;
using WhatsAppSalesAutomation.Domain.Entities.KnowledgeBase;
using WhatsAppSalesAutomation.Domain.Entities.LeadDiscovery;
using WhatsAppSalesAutomation.Domain.Entities.Leads;
using WhatsAppSalesAutomation.Domain.Entities.Media;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;
using WhatsAppSalesAutomation.Domain.Entities.Platform;
using WhatsAppSalesAutomation.Domain.Entities.Tenancy;
using WhatsAppSalesAutomation.Domain.Entities.Webhooks;
using WhatsAppSalesAutomation.Infrastructure.Settings;
using WhatsAppSalesAutomation.Infrastructure.Tenancy;
using WhatsAppSalesAutomation.Infrastructure.WhatsApp;

namespace WhatsAppSalesAutomation.Infrastructure.Persistence;

public class ApplicationDbContext : IdentityDbContext<ApplicationUser, ApplicationRole, Guid>, IApplicationDbContext
{
    private readonly ITenantContext _tenantContext;
    private readonly ICurrentUserService _currentUserService;

    public ApplicationDbContext(
        DbContextOptions<ApplicationDbContext> options,
        ITenantContext tenantContext,
        ICurrentUserService currentUserService) : base(options)
    {
        _tenantContext = tenantContext;
        _currentUserService = currentUserService;
    }

    public DbSet<Tenant> Tenants => Set<Tenant>();

    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<CustomerTag> CustomerTags => Set<CustomerTag>();

    public DbSet<SalesPackage> SalesPackages => Set<SalesPackage>();

    public DbSet<PackageSale> PackageSales => Set<PackageSale>();

    public DbSet<TenantOnboardingStep> TenantOnboardingSteps => Set<TenantOnboardingStep>();

    public DbSet<SocialAdConnection> SocialAdConnections => Set<SocialAdConnection>();

    public DbSet<SocialAdSpend> SocialAdSpends => Set<SocialAdSpend>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<MediaAsset> MediaAssets => Set<MediaAsset>();

    public DbSet<MessageTemplate> MessageTemplates => Set<MessageTemplate>();

    public DbSet<Campaign> Campaigns => Set<Campaign>();

    public DbSet<CampaignStep> CampaignSteps => Set<CampaignStep>();

    public DbSet<CampaignStepMedia> CampaignStepMedia => Set<CampaignStepMedia>();

    public DbSet<CampaignCustomer> CampaignCustomers => Set<CampaignCustomer>();

    public DbSet<Message> Messages => Set<Message>();

    public DbSet<Conversation> Conversations => Set<Conversation>();

    public DbSet<HumanHandoff> HumanHandoffs => Set<HumanHandoff>();

    public DbSet<WebhookEvent> WebhookEvents => Set<WebhookEvent>();

    public DbSet<AiInteraction> AiInteractions => Set<AiInteraction>();

    public DbSet<AiTransaction> AiTransactions => Set<AiTransaction>();

    public DbSet<AiInteractionSource> AiInteractionSources => Set<AiInteractionSource>();
    public DbSet<AiInteractionValidationFailure> AiInteractionValidationFailures => Set<AiInteractionValidationFailure>();

    public DbSet<KnowledgeBaseArticle> KnowledgeBaseArticles => Set<KnowledgeBaseArticle>();

    public DbSet<KnowledgeBaseChunk> KnowledgeBaseChunks => Set<KnowledgeBaseChunk>();

    public DbSet<KnowledgeBaseChunkEmbedding> KnowledgeBaseChunkEmbeddings => Set<KnowledgeBaseChunkEmbedding>();

    public DbSet<KnowledgeBaseArticleModelPublication> KnowledgeBaseArticleModelPublications => Set<KnowledgeBaseArticleModelPublication>();

    public DbSet<KnowledgeBaseArticleVersion> KnowledgeBaseArticleVersions => Set<KnowledgeBaseArticleVersion>();

    public DbSet<KnowledgeIngestionJob> KnowledgeIngestionJobs => Set<KnowledgeIngestionJob>();

    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    public DbSet<Lead> Leads => Set<Lead>();

    public DbSet<LeadActivity> LeadActivities => Set<LeadActivity>();

    public DbSet<LeadFollowUp> LeadFollowUps => Set<LeadFollowUp>();

    public DbSet<QualificationField> QualificationFields => Set<QualificationField>();

    public DbSet<LeadQualificationValue> LeadQualificationValues => Set<LeadQualificationValue>();

    public DbSet<LeadScoringRule> LeadScoringRules => Set<LeadScoringRule>();

    public DbSet<LeadScoreContribution> LeadScoreContributions => Set<LeadScoreContribution>();

    public DbSet<LeadDiscoveryProfile> LeadDiscoveryProfiles => Set<LeadDiscoveryProfile>();

    public DbSet<DiscoveredLead> DiscoveredLeads => Set<DiscoveredLead>();

    public DbSet<CustomerHistoryEvent> CustomerHistoryEvents => Set<CustomerHistoryEvent>();

    public DbSet<ConsentInvitation> ConsentInvitations => Set<ConsentInvitation>();
    public DbSet<TenantConsentPage> TenantConsentPages => Set<TenantConsentPage>();
    public DbSet<ConsentPageVersion> ConsentPageVersions => Set<ConsentPageVersion>();

    public DbSet<LeadDiscoveryRun> LeadDiscoveryRuns => Set<LeadDiscoveryRun>();

    public DbSet<AutoCampaignEnrollment> AutoCampaignEnrollments => Set<AutoCampaignEnrollment>();

    public DbSet<LeadDiscoveryExecution> LeadDiscoveryExecutions => Set<LeadDiscoveryExecution>();

    public DbSet<LeadDiscoveryScheduleSlot> LeadDiscoveryScheduleSlots => Set<LeadDiscoveryScheduleSlot>();

    public DbSet<LeadDiscoveryExecutionCustomer> LeadDiscoveryExecutionCustomers => Set<LeadDiscoveryExecutionCustomer>();
    public DbSet<LeadDiscoveryCachedLead> LeadDiscoveryCachedLeads => Set<LeadDiscoveryCachedLead>();

    public DbSet<LeadDiscoveryExecutionTemplate> LeadDiscoveryExecutionTemplates => Set<LeadDiscoveryExecutionTemplate>();

    public DbSet<LeadDiscoveryLockTransition> LeadDiscoveryLockTransitions => Set<LeadDiscoveryLockTransition>();

    public DbSet<LeadDiscoveryGeneratedCampaign> LeadDiscoveryGeneratedCampaigns => Set<LeadDiscoveryGeneratedCampaign>();

    // Deliberately not on IApplicationDbContext and not ITenantOwned - reached only through
    // SqlLeadDiscoveryLockStore, which matches on the full lock key and token itself.
    public DbSet<LeadDiscoveryLock> LeadDiscoveryLocks => Set<LeadDiscoveryLock>();

    public DbSet<Plan> Plans => Set<Plan>();

    public DbSet<Subscription> Subscriptions => Set<Subscription>();

    public DbSet<Payment> Payments => Set<Payment>();

    public DbSet<PlanFeature> PlanFeatures => Set<PlanFeature>();
    public DbSet<PlanFeatureTrial> PlanFeatureTrials => Set<PlanFeatureTrial>();
    public DbSet<TenantFeatureTrialUsage> TenantFeatureTrialUsages => Set<TenantFeatureTrialUsage>();

    public DbSet<TenantFeatureCap> TenantFeatureCaps => Set<TenantFeatureCap>();

    public DbSet<NextStepBooking> NextStepBookings => Set<NextStepBooking>();

    public DbSet<CreditPack> CreditPacks => Set<CreditPack>();

    public DbSet<PlanPrice> PlanPrices => Set<PlanPrice>();

    public DbSet<CreditPackPrice> CreditPackPrices => Set<CreditPackPrice>();

    public DbSet<QuotaGrant> QuotaGrants => Set<QuotaGrant>();

    public DbSet<QuotaLedgerEntry> QuotaLedgerEntries => Set<QuotaLedgerEntry>();

    public DbSet<QuotaWallet> QuotaWallets => Set<QuotaWallet>();

    public DbSet<CreditScenarioSetting> CreditScenarioSettings => Set<CreditScenarioSetting>();

    public DbSet<PlatformCreditWallet> PlatformCreditWallets => Set<PlatformCreditWallet>();

    public DbSet<PlatformCreditEntry> PlatformCreditEntries => Set<PlatformCreditEntry>();

    public DbSet<PlatformWalletTopUp> PlatformWalletTopUps => Set<PlatformWalletTopUp>();

    public DbSet<CreditUsage> CreditUsages => Set<CreditUsage>();

    public DbSet<RefundRequest> RefundRequests => Set<RefundRequest>();

    public DbSet<TenantNotification> TenantNotifications => Set<TenantNotification>();

    public void ResetChangeTracker() => ChangeTracker.Clear();

    public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
        Database.BeginTransactionAsync(cancellationToken);

    public DbSet<PlatformAuditLogEntry> PlatformAuditLogEntries => Set<PlatformAuditLogEntry>();

    public DbSet<ErrorLogEntry> ErrorLogEntries => Set<ErrorLogEntry>();

    public DbSet<SendIssue> SendIssues => Set<SendIssue>();

    public DbSet<AiExecution> AiExecutions => Set<AiExecution>();

    public DbSet<Domain.Entities.ProductKnowledge.KnowledgeSource> KnowledgeSources => Set<Domain.Entities.ProductKnowledge.KnowledgeSource>();

    public DbSet<Domain.Entities.ProductKnowledge.KnowledgeSourcePage> KnowledgeSourcePages => Set<Domain.Entities.ProductKnowledge.KnowledgeSourcePage>();

    public DbSet<Domain.Entities.ProductKnowledge.SourcePassage> SourcePassages => Set<Domain.Entities.ProductKnowledge.SourcePassage>();

    public DbSet<Domain.Entities.ProductKnowledge.SourcePassageEmbedding> SourcePassageEmbeddings => Set<Domain.Entities.ProductKnowledge.SourcePassageEmbedding>();

    public DbSet<Domain.Entities.ProductKnowledge.KnowledgeQuestion> KnowledgeQuestions => Set<Domain.Entities.ProductKnowledge.KnowledgeQuestion>();

    public DbSet<Domain.Entities.ProductKnowledge.KnowledgeAnswer> KnowledgeAnswers => Set<Domain.Entities.ProductKnowledge.KnowledgeAnswer>();

    public DbSet<Domain.Entities.ProductKnowledge.AnswerEvidence> AnswerEvidences => Set<Domain.Entities.ProductKnowledge.AnswerEvidence>();

    public DbSet<Domain.Entities.ProductKnowledge.KnowledgeConflict> KnowledgeConflicts => Set<Domain.Entities.ProductKnowledge.KnowledgeConflict>();

    public DbSet<Domain.Entities.ProductKnowledge.FeatureBenefit> FeatureBenefits => Set<Domain.Entities.ProductKnowledge.FeatureBenefit>();

    public DbSet<Domain.Entities.ProductKnowledge.KnowledgeDraftRun> KnowledgeDraftRuns => Set<Domain.Entities.ProductKnowledge.KnowledgeDraftRun>();

    public DbSet<Domain.Entities.ProductKnowledge.KnowledgeAnswerRevision> KnowledgeAnswerRevisions => Set<Domain.Entities.ProductKnowledge.KnowledgeAnswerRevision>();

    public DbSet<Domain.Entities.ProductKnowledge.KnowledgeVersion> KnowledgeVersions => Set<Domain.Entities.ProductKnowledge.KnowledgeVersion>();

    public DbSet<Domain.Entities.ProductKnowledge.KnowledgeItem> KnowledgeItems => Set<Domain.Entities.ProductKnowledge.KnowledgeItem>();

    public DbSet<Announcement> Announcements => Set<Announcement>();
    public DbSet<AiProviderModel> AiProviderModels => Set<AiProviderModel>();

    public DbSet<PlatformMessageTemplate> PlatformMessageTemplates => Set<PlatformMessageTemplate>();

    public DbSet<PlatformMediaAsset> PlatformMediaAssets => Set<PlatformMediaAsset>();

    public DbSet<WhatsAppSalesAutomation.Domain.Entities.Payments.RazorpayOrder> RazorpayOrders => Set<WhatsAppSalesAutomation.Domain.Entities.Payments.RazorpayOrder>();

    public DbSet<WhatsAppSalesAutomation.Domain.Entities.Payments.PaymentTransaction> PaymentTransactions => Set<WhatsAppSalesAutomation.Domain.Entities.Payments.PaymentTransaction>();

    public DbSet<WhatsAppSalesAutomation.Domain.Entities.Payments.RazorpayWebhookEvent> RazorpayWebhookEvents => Set<WhatsAppSalesAutomation.Domain.Entities.Payments.RazorpayWebhookEvent>();

    public DbSet<WhatsAppSalesAutomation.Domain.Entities.Payments.RazorpayPlan> RazorpayPlans => Set<WhatsAppSalesAutomation.Domain.Entities.Payments.RazorpayPlan>();

    public DbSet<WhatsAppSalesAutomation.Domain.Entities.Payments.RazorpaySubscription> RazorpaySubscriptions => Set<WhatsAppSalesAutomation.Domain.Entities.Payments.RazorpaySubscription>();

    public DbSet<PlatformNotification> PlatformNotifications => Set<PlatformNotification>();

    public DbSet<PlatformTicket> PlatformTickets => Set<PlatformTicket>();
    public DbSet<ProviderAlert> ProviderAlerts => Set<ProviderAlert>();

    public DbSet<PlatformConversation> PlatformConversations => Set<PlatformConversation>();

    public DbSet<PlatformConversationMessage> PlatformConversationMessages => Set<PlatformConversationMessage>();

    public DbSet<DatabaseCleanupLog> DatabaseCleanupLogs => Set<DatabaseCleanupLog>();

    public DbSet<TenantJobSchedule> TenantJobSchedules => Set<TenantJobSchedule>();

    public DbSet<StudioActivity> StudioActivities => Set<StudioActivity>();

    public DbSet<TenantStudioSettings> TenantStudioSettings => Set<TenantStudioSettings>();

    public DbSet<QuestionnaireTemplate> QuestionnaireTemplates => Set<QuestionnaireTemplate>();

    public DbSet<QuestionnaireTemplateVersion> QuestionnaireTemplateVersions => Set<QuestionnaireTemplateVersion>();

    public DbSet<QuestionnaireResponse> QuestionnaireResponses => Set<QuestionnaireResponse>();

    public DbSet<BusinessFact> BusinessFacts => Set<BusinessFact>();

    public DbSet<BusinessFactRevision> BusinessFactRevisions => Set<BusinessFactRevision>();

    public DbSet<QuestionnaireAnswerRevision> QuestionnaireAnswerRevisions => Set<QuestionnaireAnswerRevision>();

    public DbSet<StoryCharacter> StoryCharacters => Set<StoryCharacter>();

    public DbSet<StoryCharacterReference> StoryCharacterReferences => Set<StoryCharacterReference>();

    public DbSet<StoryProject> StoryProjects => Set<StoryProject>();

    public DbSet<StoryVideoRequest> StoryVideoRequests => Set<StoryVideoRequest>();

    public DbSet<StoryProjectCharacter> StoryProjectCharacters => Set<StoryProjectCharacter>();

    public DbSet<StoryScriptVersion> StoryScriptVersions => Set<StoryScriptVersion>();

    public DbSet<StoryScene> StoryScenes => Set<StoryScene>();

    public DbSet<StoryDialogueLine> StoryDialogueLines => Set<StoryDialogueLine>();

    public DbSet<StoryMediaAsset> StoryMediaAssets => Set<StoryMediaAsset>();

    public DbSet<StoryGenerationJob> StoryGenerationJobs => Set<StoryGenerationJob>();

    public DbSet<StoryRender> StoryRenders => Set<StoryRender>();

    public DbSet<StoryPublication> StoryPublications => Set<StoryPublication>();

    public DbSet<KnowledgeGapDecision> KnowledgeGapDecisions => Set<KnowledgeGapDecision>();

    public DbSet<Flowchart> Flowcharts => Set<Flowchart>();

    public DbSet<FaqEntry> FaqEntries => Set<FaqEntry>();

    public DbSet<SimulatorDummyRecord> SimulatorDummyRecords => Set<SimulatorDummyRecord>();

    // Deliberately not on IApplicationDbContext - see WhatsAppAccessTokenState's own doc comment for
    // why this is Infrastructure-internal state, not something Application services should reach.
    public DbSet<WhatsAppAccessTokenState> WhatsAppAccessTokenStates => Set<WhatsAppAccessTokenState>();

    // Deliberately not on IApplicationDbContext - reached only through IAppSettingsStore/
    // ISettingsService, same reasoning as WhatsAppAccessTokenStates above.
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();

    // Deliberately not on IApplicationDbContext - reached only through ITenantWhatsAppConfigProvider, same reasoning as AppSettings/WhatsAppAccessTokenStates above. It is
    // still ITenantOwned (see its own doc comment), so the reflective filter pass below picks it up like any
    // other tenant-owned entity despite not appearing on the interface.
    public DbSet<TenantWhatsAppConfig> TenantWhatsAppConfigs => Set<TenantWhatsAppConfig>();

    // Deliberately not on IApplicationDbContext - reached only through IWhatsAppChannelStore; ITenantOwned, so the reflective filter pass covers it.
    public DbSet<TenantWhatsAppChannel> TenantWhatsAppChannels => Set<TenantWhatsAppChannel>();

    // Deliberately not on IApplicationDbContext - reached only through ITenantConfigOverrideProvider,
    // same reasoning as TenantWhatsAppConfigs above.
    public DbSet<TenantAppSettingOverride> TenantAppSettingOverrides => Set<TenantAppSettingOverride>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);

        // Every DateTime column is UTC: read it back as Kind Utc so it serialises with a trailing Z. See UtcDateTimeConverter.
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<UtcDateTimeConverter>();
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.ApplyConfigurationsFromAssembly(typeof(ApplicationDbContext).Assembly);

        // The wall-clock columns (tenant-local digits or calendar dates, not instants - Campaign.ScheduledStartAt is no longer one of them) opt out of the UTC convention above.
        builder.Entity<AutoCampaignEnrollment>().Property(e => e.ExecutionDateLocal).HasConversion<WallClockDateTimeConverter>();
        builder.Entity<LeadDiscoveryExecution>().Property(e => e.ProcessingDate).HasConversion<WallClockDateTimeConverter>();
        builder.Entity<LeadDiscoveryLockTransition>().Property(e => e.ProcessingDate).HasConversion<WallClockDateTimeConverter>();
        builder.Entity<LeadDiscoveryGeneratedCampaign>().Property(e => e.ProcessingDate).HasConversion<WallClockDateTimeConverter>();

        // Rename Identity's default AspNet* tables to match the design doc's naming.
        builder.Entity<ApplicationUser>(user =>
        {
            user.ToTable("Users");

            // Bounded rather than nvarchar(max): a timezone is an IANA id and a country is a two-letter code
            // (see TimeZoneCatalog / RegionalPricingCatalog, which validate both on the way in).
            user.Property(u => u.Timezone).HasMaxLength(100);
            user.Property(u => u.CountryCode).HasMaxLength(2);
        });
        builder.Entity<ApplicationRole>().ToTable("Roles");
        builder.Entity<IdentityUserRole<Guid>>().ToTable("UserRoles");
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("UserClaims");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("UserLogins");
        builder.Entity<IdentityRoleClaim<Guid>>().ToTable("RoleClaims");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("UserTokens");

        ApplyTenantQueryFilters(builder);
    }

    /// <summary>
    /// Applies a combined tenant + (where applicable) soft-delete global query filter to every entity
    /// in the model that implements <see cref="ITenantOwned"/>, plus the <see cref="ApplicationUser"/>
    /// special case (nullable TenantId, not ITenantOwned - see its own doc comment for why). EF Core
    /// allows only one <c>HasQueryFilter</c> call per entity, and the set of tenant-owned entities is
    /// only known at runtime by reflecting over the model, so this can't be written as a plain
    /// per-entity <c>HasQueryFilter</c> call the way <c>CustomerConfiguration</c> used to before
    /// tenancy existed - see <see cref="ITenantOwned"/>'s own doc comment.
    ///
    /// A <c>PlatformSuperAdmin</c> request has <c>_tenantContext.TenantId == null</c>; comparing that
    /// against a non-nullable <c>TenantId</c> column always evaluates to false, so such a request sees
    /// zero rows through this filter by design (platform-wide listings are separate, explicit,
    /// <c>IgnoreQueryFilters()</c> endpoints, not an implicit "see everything" here).
    ///
    /// The <see cref="ApplicationUser"/> filter additionally short-circuits to "no restriction" when
    /// <see cref="ICurrentUserService.UserId"/> is null, i.e. there is no authenticated principal at
    /// all - <c>AuthService</c>'s login, signup (duplicate-email check) and refresh-token flows all
    /// look a user up by email/id through <c>UserManager</c> before any tenant is known (that is the
    /// entire point of login), so without this carve-out every one of those lookups would silently
    /// find nothing and login would fail for every tenant user. This does not weaken isolation:
    /// nothing anonymous ever *lists* users, it only ever matches one by an already-unique
    /// email/id, which is the normal shape of a login/signup flow.
    /// </summary>
    private void ApplyTenantQueryFilters(ModelBuilder builder)
    {
        var setOwnedFilterMethod = typeof(ApplicationDbContext)
            .GetMethod(nameof(SetTenantOwnedFilter), BindingFlags.NonPublic | BindingFlags.Instance)!;
        var setScopedOrGlobalFilterMethod = typeof(ApplicationDbContext)
            .GetMethod(nameof(SetTenantScopedOrGlobalFilter), BindingFlags.NonPublic | BindingFlags.Instance)!;

        foreach (var entityType in builder.Model.GetEntityTypes())
        {
            var clrType = entityType.ClrType;
            var isOwned = typeof(ITenantOwned).IsAssignableFrom(clrType);
            var isScopedOrGlobal = typeof(ITenantScopedOrGlobal).IsAssignableFrom(clrType);

            // EF Core keeps only the LAST HasQueryFilter registered for an entity and discards the
            // earlier one without a word. An entity implementing both interfaces would therefore get
            // exactly one of the two filters, chosen by the iteration order of this loop - and if the
            // ITenantOwned one lost, every GLOBAL row would become invisible; if it won, a tenant
            // would never see platform knowledge. Both are silent. Fail the model build instead.
            if (isOwned && isScopedOrGlobal)
            {
                throw new InvalidOperationException(
                    $"{clrType.Name} implements both {nameof(ITenantOwned)} and {nameof(ITenantScopedOrGlobal)}. " +
                    "An entity must pick one: EF Core allows a single query filter per entity and silently " +
                    "keeps the last one registered, so the other interface's isolation rule would not be " +
                    $"enforced. Remove {nameof(ITenantOwned)} if the entity can be platform-owned (TenantId NULL).");
            }

            if (isOwned)
                setOwnedFilterMethod.MakeGenericMethod(clrType).Invoke(this, new object[] { builder });
            else if (isScopedOrGlobal)
                setScopedOrGlobalFilterMethod.MakeGenericMethod(clrType).Invoke(this, new object[] { builder });
        }

        builder.Entity<ApplicationUser>().HasQueryFilter(u =>
            _currentUserService.UserId == null || u.TenantId == _tenantContext.TenantId);
    }

    private void SetTenantOwnedFilter<TEntity>(ModelBuilder builder) where TEntity : class, ITenantOwned
    {
        if (typeof(ISoftDelete).IsAssignableFrom(typeof(TEntity)))
        {
            builder.Entity<TEntity>().HasQueryFilter(e =>
                e.TenantId == _tenantContext.TenantId && !EF.Property<bool>(e, nameof(ISoftDelete.IsDeleted)));
        }
        else
        {
            builder.Entity<TEntity>().HasQueryFilter(e => e.TenantId == _tenantContext.TenantId);
        }
    }

    /// <summary>
    /// The <see cref="ITenantScopedOrGlobal"/> filter: a row is visible when it belongs to the current
    /// tenant OR to the platform (TenantId NULL). The plain equality used for
    /// <see cref="ITenantOwned"/> cannot express this, because <c>NULL = @tenantId</c> is never true -
    /// which is the entire reason the second interface exists.
    ///
    /// Note what this means for a PlatformSuperAdmin, whose <c>TenantId</c> is null: the second branch
    /// collapses to <c>e.TenantId == null</c>, so they see GLOBAL rows and no tenant's private ones.
    /// That is the correct default - a SuperAdmin editing platform knowledge should not be shown one
    /// tenant's private articles mixed in - and platform-wide listings remain separate, explicit,
    /// audited <c>IgnoreQueryFilters()</c> endpoints exactly as for tenant-owned data.
    /// </summary>
    private void SetTenantScopedOrGlobalFilter<TEntity>(ModelBuilder builder)
        where TEntity : class, ITenantScopedOrGlobal
    {
        if (typeof(ISoftDelete).IsAssignableFrom(typeof(TEntity)))
        {
            builder.Entity<TEntity>().HasQueryFilter(e =>
                (e.TenantId == null || e.TenantId == _tenantContext.TenantId)
                && !EF.Property<bool>(e, nameof(ISoftDelete.IsDeleted)));
        }
        else
        {
            builder.Entity<TEntity>().HasQueryFilter(e =>
                e.TenantId == null || e.TenantId == _tenantContext.TenantId);
        }
    }
}
