using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using WhatsAppSalesAutomation.Domain.Entities.Platform;

namespace WhatsAppSalesAutomation.Infrastructure.Persistence.Configurations;

public class ErrorLogEntryConfiguration : IEntityTypeConfiguration<ErrorLogEntry>
{
    public void Configure(EntityTypeBuilder<ErrorLogEntry> builder)
    {
        builder.ToTable("ErrorLogEntries");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.ErrorCode).IsRequired().HasMaxLength(20);
        builder.Property(e => e.Level).IsRequired().HasMaxLength(20);
        builder.Property(e => e.Module).HasMaxLength(300);
        builder.Property(e => e.Method).HasMaxLength(200);
        builder.Property(e => e.Message).IsRequired().HasMaxLength(2000);
        builder.Property(e => e.RequestMethod).HasMaxLength(10);
        builder.Property(e => e.RequestPath).HasMaxLength(500);

        builder.HasIndex(e => e.ErrorCode).IsUnique();
        builder.HasIndex(e => e.OccurredAtUtc);
        builder.HasIndex(e => e.TenantId);
        builder.HasIndex(e => e.ResolvedAtUtc);
    }
}
