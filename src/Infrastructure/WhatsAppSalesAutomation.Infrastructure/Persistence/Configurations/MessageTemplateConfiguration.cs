using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using WhatsAppSalesAutomation.Domain.Entities.Messaging;

namespace WhatsAppSalesAutomation.Infrastructure.Persistence.Configurations;

public class MessageTemplateConfiguration : IEntityTypeConfiguration<MessageTemplate>
{
    public void Configure(EntityTypeBuilder<MessageTemplate> builder)
    {
        builder.ToTable("MessageTemplates");
        builder.HasKey(t => t.Id);

        builder.Property(t => t.Name).IsRequired().HasMaxLength(200);
        builder.Property(t => t.Language).IsRequired().HasMaxLength(10);
        builder.Property(t => t.WhatsAppTemplateName).IsRequired().HasMaxLength(200);
        builder.Property(t => t.BodyText).IsRequired().HasMaxLength(2000);
        builder.Property(t => t.Category).HasConversion<string>().HasMaxLength(20);
        builder.Property(t => t.WhatsAppTemplateStatus).HasConversion<string>().HasMaxLength(20);
        builder.Property(t => t.MetaTemplateId).HasMaxLength(100);
        builder.Property(t => t.LastPushedBodyText).HasMaxLength(2000);
        builder.Property(t => t.WhatsAppBusinessAccountId).HasMaxLength(64);

        // Restrict, not cascade or set-null: deleting an image a template still shows is refused by
        // MediaService before it gets here, so this is only the last line of defence.
        builder.HasOne<WhatsAppSalesAutomation.Domain.Entities.Media.MediaAsset>()
            .WithMany()
            .HasForeignKey(t => t.HeaderMediaAssetId)
            .OnDelete(DeleteBehavior.Restrict);

        // Meta scopes template names by (name, language) within one WhatsApp Business account - the same template name commonly exists
        // once per language, e.g. "welcome_offer" in both en and hi. Every tenant has its own account, so two tenants may use the same
        // name: the index is per tenant.
        // A template that is on more than one WhatsApp account has one row per account, so the account is part of the key. Rows not tied to
        // any account yet keep the old rule on their own (a plain unique index would treat each NULL as different on some databases).
        builder.HasIndex(t => new { t.TenantId, t.WhatsAppTemplateName, t.Language })
            .IsUnique()
            .HasFilter("[WhatsAppBusinessAccountId] IS NULL");
        builder.HasIndex(t => new { t.TenantId, t.WhatsAppTemplateName, t.Language, t.WhatsAppBusinessAccountId })
            .IsUnique()
            .HasFilter("[WhatsAppBusinessAccountId] IS NOT NULL");
    }
}
