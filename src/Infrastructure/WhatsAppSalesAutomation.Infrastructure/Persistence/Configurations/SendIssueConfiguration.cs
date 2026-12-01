using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using WhatsAppSalesAutomation.Domain.Entities.Platform;

namespace WhatsAppSalesAutomation.Infrastructure.Persistence.Configurations;

public class SendIssueConfiguration : IEntityTypeConfiguration<SendIssue>
{
    public void Configure(EntityTypeBuilder<SendIssue> builder)
    {
        builder.ToTable("SendIssues");
        builder.HasKey(i => i.Id);
        builder.Property(i => i.DedupeKey).IsRequired().HasMaxLength(150);
        builder.Property(i => i.JobType).HasMaxLength(100);
        builder.Property(i => i.Code).IsRequired().HasMaxLength(50);
        builder.Property(i => i.Reason).IsRequired().HasMaxLength(1000);
        builder.Property(i => i.Fix).IsRequired().HasMaxLength(1000);
        builder.Property(i => i.Detail).HasMaxLength(1000);
        builder.Property(i => i.ErrorLoggedCode).HasMaxLength(50);

        builder.HasIndex(i => i.DedupeKey).IsUnique();
        builder.HasIndex(i => new { i.ResolvedAtUtc, i.LastSeenUtc });
        builder.HasIndex(i => i.TenantId);
    }
}
