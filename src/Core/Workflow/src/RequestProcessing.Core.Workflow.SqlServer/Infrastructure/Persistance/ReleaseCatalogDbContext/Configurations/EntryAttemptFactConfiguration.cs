using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace RequestProcessing.Core.Workflow.SqlServer.Infrastructure.Persistance.ReleaseCatalogDbContext.Configurations;

/// <summary>Constrains the history of a single invocation budget within its original operation.</summary>
internal sealed class EntryAttemptFactConfiguration : IEntityTypeConfiguration<EntryAttemptFact>
{
    /// <summary>Enforces scoped ordering, unique reservations and bounded evidence.</summary>
    /// <param name="builder">Catalog mapping for immutable attempt facts.</param>
    public void Configure(EntityTypeBuilder<EntryAttemptFact> builder)
    {
        const string ordinal = "Latin1_General_100_BIN2";
        builder.Property(x => x.ScopeId).HasMaxLength(161).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.RunId).ValueGeneratedNever();
        builder.Property(x => x.Sequence).ValueGeneratedNever();
        builder.Property(x => x.Stage).HasMaxLength(16).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.Code).HasMaxLength(40).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.EvidenceDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.Property(x => x.FactDigest).HasMaxLength(64).IsUnicode(false).UseCollation(ordinal);
        builder.HasKey(x => new { x.ScopeId, x.RunId, x.Sequence });
        builder.HasOne<EntryWork>().WithMany().HasForeignKey(x => new { x.ScopeId, x.RunId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.ScopeId, x.RunId, x.Attempt }).IsUnique().HasFilter("[Stage] = 'reserved'");
        builder.HasIndex(x => new { x.ScopeId, x.RunId, x.AttemptId }).IsUnique().HasFilter("[Stage] = 'reserved'");
        builder.HasIndex(x => new { x.ScopeId, x.RunId }).IsUnique().HasFilter("[Stage] = 'resolved'");
        builder.ToTable("EntryAttemptFacts", table =>
        {
            table.HasCheckConstraint("CK_EntryAttemptFact_Identity",
                "[Sequence] > 0 AND [Epoch] > 0 AND [Attempt] > 0 AND [Probe] >= 0 AND " +
                "[AttemptId] <> '00000000-0000-0000-0000-000000000000' AND " +
                "DATEPART(TZOFFSET, [AtUtc]) = 0 AND DATALENGTH([Code]) > 0 AND DATALENGTH([FactDigest]) = 64");
            table.HasCheckConstraint("CK_EntryAttemptFact_Stage",
                "(([Stage] = 'reserved' AND [Probe] = 0 OR [Stage] = 'probe' AND [Probe] > 0 OR " +
                "[Stage] = 'decision') AND [EvidenceDigest] IS NULL) OR " +
                "([Stage] IN ('resolved','conflict') AND [EvidenceDigest] IS NOT NULL AND DATALENGTH([EvidenceDigest]) = 64)");
            table.HasCheckConstraint("CK_EntryAttemptFact_Schedule",
                "([Stage] = 'decision' AND [Code] = 'retry-scheduled' AND [DueUtc] IS NOT NULL AND " +
                "DATEPART(TZOFFSET, [DueUtc]) = 0 AND [DueUtc] >= [AtUtc]) OR " +
                "([Code] <> 'retry-scheduled' AND [DueUtc] IS NULL)");
        });
    }
}
