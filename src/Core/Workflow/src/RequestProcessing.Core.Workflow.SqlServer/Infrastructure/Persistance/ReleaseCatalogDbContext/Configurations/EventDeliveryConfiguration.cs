using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Constrains the identities and retained evidence in EventDeliveries.</summary>
internal sealed class EventDeliveryConfiguration : IEntityTypeConfiguration<EventDelivery>
{
    /// <summary>Applies the catalog keys and validation for EventDeliveries.</summary>
    /// <param name="builder">Mapping owned by the catalog context.</param>
    public void Configure(EntityTypeBuilder<EventDelivery> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.Source).HasMaxLength(256).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.EventId).HasMaxLength(128).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.SubscriptionId).HasMaxLength(128).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.DeliveryId).ValueGeneratedNever();
        builder.HasKey(x => x.DeliveryId);
        builder.HasOne<EventPublication>().WithMany().HasForeignKey(x => new { x.Source, x.EventId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<EventSubscription>().WithMany().HasForeignKey(x => new { x.Source, x.SubscriptionId, x.Generation })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.Source, x.EventId, x.SubscriptionId }).IsUnique();
        builder.HasIndex(x => new { x.Source, x.SubscriptionId, x.Generation, x.StagedUtc });
        builder.ToTable("EventDeliveries", table => table.HasCheckConstraint("CK_EventDelivery_Handoff",
            "[DeliveryId] <> '00000000-0000-0000-0000-000000000000' AND " +
            "([StagedUtc] IS NULL OR DATEPART(TZOFFSET, [StagedUtc]) = 0)"));
    }
}
