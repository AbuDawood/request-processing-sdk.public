using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Constrains the identities and retained evidence in EventSubscriptions.</summary>
internal sealed class EventSubscriptionConfiguration : IEntityTypeConfiguration<EventSubscription>
{
    /// <summary>Applies the catalog keys and validation for EventSubscriptions.</summary>
    /// <param name="builder">Mapping owned by the catalog context.</param>
    public void Configure(EntityTypeBuilder<EventSubscription> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.Source).HasMaxLength(256).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.SubscriptionId).HasMaxLength(128).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Scope).HasMaxLength(128).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Tenant).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.GroupId).HasMaxLength(80).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Destination).HasMaxLength(128).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Digest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.HasKey(x => new { x.Source, x.SubscriptionId, x.Generation });
        builder.HasIndex(x => new { x.ScopeId, x.Tenant, x.GroupId, x.PlacementGeneration });
        builder.HasIndex(x => x.Destination);
        builder.ToTable("EventSubscriptions", table => table.HasCheckConstraint("CK_EventSubscription_Pin",
            "[PlacementGeneration] > 0 AND [Generation] > 0 AND DATALENGTH([Digest]) = 64 AND DATEPART(TZOFFSET, [AtUtc]) = 0"));
    }
}
