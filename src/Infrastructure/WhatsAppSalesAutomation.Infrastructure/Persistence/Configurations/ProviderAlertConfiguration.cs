using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using WhatsAppSalesAutomation.Domain.Entities.Platform;

namespace WhatsAppSalesAutomation.Infrastructure.Persistence.Configurations;

public class ProviderAlertConfiguration : IEntityTypeConfiguration<ProviderAlert>
{
    public void Configure(EntityTypeBuilder<ProviderAlert> builder)
    {
        builder.ToTable("ProviderAlerts");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Provider).IsRequired().HasMaxLength(40);
        builder.Property(a => a.Kind).IsRequired().HasMaxLength(40);
        builder.Property(a => a.Title).IsRequired().HasMaxLength(200);
        builder.Property(a => a.Detail).IsRequired().HasMaxLength(1000);
        builder.Property(a => a.ProviderMessage).HasMaxLength(500);
        builder.Property(a => a.DeliveryNote).HasMaxLength(500);

        builder.HasIndex(a => new { a.Provider, a.Kind, a.TenantId, a.ResolvedAtUtc });
        builder.HasIndex(a => new { a.ResolvedAtUtc, a.LastSeenUtc });
    }
}
