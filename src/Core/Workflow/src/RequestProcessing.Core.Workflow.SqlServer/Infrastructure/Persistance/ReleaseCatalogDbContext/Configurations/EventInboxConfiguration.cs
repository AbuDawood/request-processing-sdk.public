using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Constrains the identities and retained evidence in EventInboxes.</summary>
internal sealed class EventInboxConfiguration : IEntityTypeConfiguration<EventInbox>
{
    /// <summary>Applies the catalog keys and validation for EventInboxes.</summary>
    /// <param name="builder">Mapping owned by the catalog context.</param>
    public void Configure(EntityTypeBuilder<EventInbox> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.Source).HasMaxLength(256).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Scope).HasMaxLength(128).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.SubscriptionId).HasMaxLength(128).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.SubscriptionDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.EventId).HasMaxLength(128).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Subject).HasMaxLength(256).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Stage).HasMaxLength(16).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Reason).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.State).HasMaxLength(128).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Digest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Sequence).ValueGeneratedNever();
        builder.HasKey(x => new { x.Source, x.SubscriptionId, x.EventId, x.Sequence });
        builder.HasIndex(x => new { x.Source, x.SubscriptionId, x.Subject, x.Revision })
            .IsUnique().HasFilter("[Stage] = 'applied'");
        builder.ToTable("EventInboxes", table =>
        {
            table.HasCheckConstraint("CK_EventInbox_Identity",
                "[Generation] > 0 AND [Revision] > 0 AND [Attempt] >= 0 AND DATEPART(TZOFFSET, [AtUtc]) = 0 AND " +
                "DATALENGTH([Digest]) = 64 AND DATALENGTH([SubscriptionDigest]) = 64");
            table.HasCheckConstraint("CK_EventInbox_Receipt",
                "([Stage] = 'received' AND [Sequence] = 1 AND [Attempt] = 0 AND [Body] IS NOT NULL AND " +
                "DATALENGTH([Body]) BETWEEN 1 AND 65536) OR ([Sequence] > 1 AND [Body] IS NULL AND " +
                "[Stage] IN ('conflict','contradiction','applied','obsolete','failed','quarantined','redriven'))");
            table.HasCheckConstraint("CK_EventInbox_Outcome",
                "(([Stage] = 'applied' AND [State] IS NOT NULL) OR ([Stage] <> 'applied' AND [State] IS NULL)) AND " +
                "(([Stage] = 'redriven' AND [Reason] IS NOT NULL) OR ([Stage] <> 'redriven' AND [Reason] IS NULL))");
        });
    }
}
