using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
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

namespace WhatsAppSalesAutomation.Application.Common.Interfaces;

/// <summary>
/// The Application layer's view of the database. Services depend on this instead of a
/// generic repository/unit-of-work pair - EF Core's DbContext already <i>is</i> both,
/// so wrapping it further would just be ceremony. Identity's own Users/Roles DbSets are
/// reached through <see cref="Microsoft.AspNetCore.Identity.UserManager{TUser}"/> /
/// <see cref="Microsoft.AspNetCore.Identity.RoleManager{TRole}"/> instead of here.
/// </summary>
public interface IApplicationDbContext
{
    DbSet<Tenant> Tenants { get; }

    DbSet<Customer> Customers { get; }

    DbSet<CustomerTag> CustomerTags { get; }

    DbSet<SalesPackage> SalesPackages { get; }

    DbSet<PackageSale> PackageSales { get; }

    DbSet<TenantOnboardingStep> TenantOnboardingSteps { get; }

    DbSet<SocialAdConnection> SocialAdConnections { get; }

    DbSet<SocialAdSpend> SocialAdSpends { get; }

    DbSet<RefreshToken> RefreshTokens { get; }

    DbSet<MediaAsset> MediaAssets { get; }

    DbSet<MessageTemplate> MessageTemplates { get; }

    DbSet<Campaign> Campaigns { get; }

    DbSet<CampaignStep> CampaignSteps { get; }

    DbSet<CampaignStepMedia> CampaignStepMedia { get; }

    DbSet<CampaignCustomer> CampaignCustomers { get; }

    DbSet<Message> Messages { get; }

    DbSet<Conversation> Conversations { get; }

    DbSet<HumanHandoff> HumanHandoffs { get; }

    DbSet<WebhookEvent> WebhookEvents { get; }

    DbSet<AiInteraction> AiInteractions { get; }

    DbSet<AiTransaction> AiTransactions { get; }

    DbSet<AiInteractionSource> AiInteractionSources { get; }

    DbSet<AiInteractionValidationFailure> AiInteractionValidationFailures { get; }

    DbSet<KnowledgeBaseArticle> KnowledgeBaseArticles { get; }

    DbSet<KnowledgeBaseChunk> KnowledgeBaseChunks { get; }

    DbSet<KnowledgeBaseChunkEmbedding> KnowledgeBaseChunkEmbeddings { get; }

    DbSet<KnowledgeBaseArticleModelPublication> KnowledgeBaseArticleModelPublications { get; }

    /// <summary>Append-only publish snapshots - see KnowledgeBaseArticleVersion's doc comment.</summary>
    DbSet<KnowledgeBaseArticleVersion> KnowledgeBaseArticleVersions { get; }

    DbSet<KnowledgeIngestionJob> KnowledgeIngestionJobs { get; }

    /// <summary>The tenant's append-only audit trail. Written only by AuditTrailSaveChangesInterceptor;
    /// exposed here so it can be read.</summary>
    DbSet<AuditLog> AuditLogs { get; }

    /// <summary>Tenant users, for resolving display names in reports and the audit log. The interface's
    /// usual rule is to reach Identity through UserManager; that is right for creating and changing
    /// users, but a read-only name lookup through a UserManager is only ceremony, and would make these
    /// services untestable without standing up Identity.</summary>
    DbSet<ApplicationUser> Users { get; }

    /// <summary>Identity roles and the user-role join, read-only, so a page of users gets its roles in one query
    /// (<see cref="Users.UserRoleLookup"/>) instead of one <c>UserManager.GetRolesAsync</c> round trip per user.
    /// Assigning roles still goes through UserManager.</summary>
    DbSet<ApplicationRole> Roles { get; }

    DbSet<IdentityUserRole<Guid>> UserRoles { get; }

    DbSet<Lead> Leads { get; }

    DbSet<LeadActivity> LeadActivities { get; }

    DbSet<LeadFollowUp> LeadFollowUps { get; }

    DbSet<QualificationField> QualificationFields { get; }

    DbSet<LeadQualificationValue> LeadQualificationValues { get; }

    DbSet<LeadScoringRule> LeadScoringRules { get; }

    DbSet<LeadScoreContribution> LeadScoreContributions { get; }

    DbSet<LeadDiscoveryProfile> LeadDiscoveryProfiles { get; }

    DbSet<DiscoveredLead> DiscoveredLeads { get; }

    DbSet<CustomerHistoryEvent> CustomerHistoryEvents { get; }

    DbSet<ConsentInvitation> ConsentInvitations { get; }

    DbSet<TenantConsentPage> TenantConsentPages { get; }

    DbSet<ConsentPageVersion> ConsentPageVersions { get; }

    DbSet<LeadDiscoveryRun> LeadDiscoveryRuns { get; }

    DbSet<AutoCampaignEnrollment> AutoCampaignEnrollments { get; }

    DbSet<LeadDiscoveryExecution> LeadDiscoveryExecutions { get; }

    DbSet<LeadDiscoveryScheduleSlot> LeadDiscoveryScheduleSlots { get; }

    DbSet<LeadDiscoveryExecutionCustomer> LeadDiscoveryExecutionCustomers { get; }

    DbSet<LeadDiscoveryCachedLead> LeadDiscoveryCachedLeads { get; }

    DbSet<LeadDiscoveryExecutionTemplate> LeadDiscoveryExecutionTemplates { get; }

    DbSet<LeadDiscoveryLockTransition> LeadDiscoveryLockTransitions { get; }

    DbSet<LeadDiscoveryGeneratedCampaign> LeadDiscoveryGeneratedCampaigns { get; }

    DbSet<Plan> Plans { get; }

    DbSet<Subscription> Subscriptions { get; }

    DbSet<Payment> Payments { get; }

    DbSet<PlanFeature> PlanFeatures { get; }
    DbSet<PlanFeatureTrial> PlanFeatureTrials { get; }
    DbSet<TenantFeatureTrialUsage> TenantFeatureTrialUsages { get; }

    DbSet<TenantFeatureCap> TenantFeatureCaps { get; }

    DbSet<NextStepBooking> NextStepBookings { get; }

    DbSet<CreditPack> CreditPacks { get; }

    DbSet<PlanPrice> PlanPrices { get; }

    DbSet<CreditPackPrice> CreditPackPrices { get; }

    DbSet<QuotaGrant> QuotaGrants { get; }

    DbSet<QuotaLedgerEntry> QuotaLedgerEntries { get; }

    DbSet<QuotaWallet> QuotaWallets { get; }

    DbSet<CreditScenarioSetting> CreditScenarioSettings { get; }

    DbSet<PlatformCreditWallet> PlatformCreditWallets { get; }

    DbSet<PlatformCreditEntry> PlatformCreditEntries { get; }

    DbSet<PlatformWalletTopUp> PlatformWalletTopUps { get; }

    DbSet<CreditUsage> CreditUsages { get; }

    DbSet<RefundRequest> RefundRequests { get; }

    DbSet<TenantNotification> TenantNotifications { get; }

    DbSet<PlatformAuditLogEntry> PlatformAuditLogEntries { get; }

    DbSet<ErrorLogEntry> ErrorLogEntries { get; }

    DbSet<SendIssue> SendIssues { get; }

    DbSet<AiExecution> AiExecutions { get; }

    DbSet<Domain.Entities.ProductKnowledge.KnowledgeSource> KnowledgeSources { get; }

    DbSet<Domain.Entities.ProductKnowledge.KnowledgeSourcePage> KnowledgeSourcePages { get; }

    DbSet<Domain.Entities.ProductKnowledge.SourcePassage> SourcePassages { get; }

    DbSet<Domain.Entities.ProductKnowledge.SourcePassageEmbedding> SourcePassageEmbeddings { get; }

    DbSet<Domain.Entities.ProductKnowledge.KnowledgeQuestion> KnowledgeQuestions { get; }

    DbSet<Domain.Entities.ProductKnowledge.KnowledgeAnswer> KnowledgeAnswers { get; }

    DbSet<Domain.Entities.ProductKnowledge.AnswerEvidence> AnswerEvidences { get; }

    DbSet<Domain.Entities.ProductKnowledge.KnowledgeConflict> KnowledgeConflicts { get; }

    DbSet<Domain.Entities.ProductKnowledge.FeatureBenefit> FeatureBenefits { get; }

    DbSet<Domain.Entities.ProductKnowledge.KnowledgeDraftRun> KnowledgeDraftRuns { get; }

    DbSet<Domain.Entities.ProductKnowledge.KnowledgeAnswerRevision> KnowledgeAnswerRevisions { get; }

    DbSet<Domain.Entities.ProductKnowledge.KnowledgeVersion> KnowledgeVersions { get; }

    DbSet<Domain.Entities.ProductKnowledge.KnowledgeItem> KnowledgeItems { get; }

    DbSet<Announcement> Announcements { get; }
    DbSet<AiProviderModel> AiProviderModels { get; }

    DbSet<PlatformMessageTemplate> PlatformMessageTemplates { get; }

    DbSet<PlatformMediaAsset> PlatformMediaAssets { get; }

    DbSet<WhatsAppSalesAutomation.Domain.Entities.Payments.RazorpayOrder> RazorpayOrders { get; }

    DbSet<WhatsAppSalesAutomation.Domain.Entities.Payments.PaymentTransaction> PaymentTransactions { get; }

    DbSet<WhatsAppSalesAutomation.Domain.Entities.Payments.RazorpayWebhookEvent> RazorpayWebhookEvents { get; }

    DbSet<WhatsAppSalesAutomation.Domain.Entities.Payments.RazorpayPlan> RazorpayPlans { get; }

    DbSet<WhatsAppSalesAutomation.Domain.Entities.Payments.RazorpaySubscription> RazorpaySubscriptions { get; }

    DbSet<PlatformNotification> PlatformNotifications { get; }

    DbSet<PlatformTicket> PlatformTickets { get; }
    DbSet<ProviderAlert> ProviderAlerts { get; }

    DbSet<PlatformConversation> PlatformConversations { get; }

    DbSet<PlatformConversationMessage> PlatformConversationMessages { get; }

    DbSet<TenantJobSchedule> TenantJobSchedules { get; }

    DbSet<StudioActivity> StudioActivities { get; }

    DbSet<TenantStudioSettings> TenantStudioSettings { get; }

    DbSet<QuestionnaireTemplate> QuestionnaireTemplates { get; }

    DbSet<QuestionnaireTemplateVersion> QuestionnaireTemplateVersions { get; }

    DbSet<QuestionnaireResponse> QuestionnaireResponses { get; }

    DbSet<BusinessFact> BusinessFacts { get; }

    DbSet<BusinessFactRevision> BusinessFactRevisions { get; }

    DbSet<QuestionnaireAnswerRevision> QuestionnaireAnswerRevisions { get; }

    DbSet<StoryCharacter> StoryCharacters { get; }

    DbSet<StoryCharacterReference> StoryCharacterReferences { get; }

    DbSet<StoryProject> StoryProjects { get; }

    DbSet<StoryVideoRequest> StoryVideoRequests { get; }

    DbSet<StoryProjectCharacter> StoryProjectCharacters { get; }

    DbSet<StoryScriptVersion> StoryScriptVersions { get; }

    DbSet<StoryScene> StoryScenes { get; }

    DbSet<StoryDialogueLine> StoryDialogueLines { get; }

    DbSet<StoryMediaAsset> StoryMediaAssets { get; }

    DbSet<StoryGenerationJob> StoryGenerationJobs { get; }

    DbSet<StoryRender> StoryRenders { get; }

    DbSet<StoryPublication> StoryPublications { get; }

    DbSet<KnowledgeGapDecision> KnowledgeGapDecisions { get; }

    DbSet<Flowchart> Flowcharts { get; }

    DbSet<FaqEntry> FaqEntries { get; }

    DbSet<SimulatorDummyRecord> SimulatorDummyRecords { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>Starts an explicit database transaction, for work that must commit or roll back as one unit
    /// independently of what came before it - e.g. one discovered customer in a lead discovery execution.</summary>
    Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default);

    /// <summary>Drops every tracked entity - used to retry a quota operation after a concurrency
    /// conflict, when what was read is stale.</summary>
    void ResetChangeTracker();
}
